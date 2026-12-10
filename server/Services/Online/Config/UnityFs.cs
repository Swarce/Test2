namespace Cnr.Services.Online.Config;

/// <summary>One file inside a UnityFS bundle (a SerializedFile "CAB-..." or its resource data).</summary>
internal sealed record BundleNode(string Path, uint Flags, byte[] Data)
{
    /// <summary>Node flag 4: the node is a SerializedFile.</summary>
    public bool IsSerializedFile => (Flags & 4) != 0;
}

/// <summary>
/// Reader for UnityFS asset bundles (format 6..8; the game's config bundle is format 8, Unity 2022.3). Header
/// (big-endian): signature "UnityFS\0", format, player version, engine version, total size, compressed and
/// uncompressed blocks-info sizes, flags. Flags: low 6 bits = blocks-info compression, 0x40 = blocks info and
/// directory combined, 0x80 = blocks info at the end of the file, 0x200 = 16-byte padding after the blocks info.
/// Format 7+ aligns the header to 16 bytes. Blocks are uncompressed (0) or LZ4/LZ4HC (2/3); LZMA (1) is refused with a
/// <see cref="NotSupportedException"/> (the caller logs it), because the game's config bundle does not use it.
/// </summary>
internal static class UnityFs
{
    public const uint CompressionMask = 0x3F;
    public const uint FlagBlocksAndDirectoryCombined = 0x40;
    public const uint FlagBlocksInfoAtEnd = 0x80;
    public const uint FlagBlockInfoNeedPaddingAtStart = 0x200;

    public static bool IsUnityFs(ReadOnlySpan<byte> data) => data.StartsWith("UnityFS\0"u8);

    public static IReadOnlyList<BundleNode> Read(byte[] file)
    {
        if (!IsUnityFs(file)) throw new InvalidDataException("not a UnityFS bundle");
        var r = new ByteReader(file, bigEndian: true);
        r.CString();
        var format = r.U32();
        r.CString();                                   // player version ("5.x.x")
        r.CString();                                   // engine version
        if (format < 6 || format > 8) throw new InvalidDataException($"unsupported UnityFS format {format}");
        var size = r.I64();
        if (size != file.Length) throw new InvalidDataException($"bundle size field {size} != file size {file.Length}");
        var compressedInfo = (int)r.U32();
        var uncompressedInfo = (int)r.U32();
        var flags = r.U32();
        if (compressedInfo < 0 || uncompressedInfo < 0) throw new InvalidDataException("bad blocks info size");
        if ((flags & FlagBlocksAndDirectoryCombined) == 0) throw new InvalidDataException("bundle without a combined blocks info and directory");
        if (format >= 7) r.Align(16);
        byte[] infoRaw;
        if ((flags & FlagBlocksInfoAtEnd) != 0)
        {
            if (compressedInfo > file.Length) throw new InvalidDataException("blocks info out of range");
            infoRaw = file.AsSpan(file.Length - compressedInfo, compressedInfo).ToArray();
        }
        else infoRaw = r.Bytes(compressedInfo);
        var info = Decompress(infoRaw, uncompressedInfo, flags & CompressionMask);
        if ((flags & FlagBlockInfoNeedPaddingAtStart) != 0) r.Align(16);

        var ir = new ByteReader(info, bigEndian: true);
        ir.Skip(16);                                   // uncompressed data hash
        var blockCount = ir.Count(1_000_000, "block");
        var blocks = new (int U, int C, ushort F)[blockCount];
        long total = 0;
        for (var i = 0; i < blockCount; i++)
        {
            blocks[i] = ((int)ir.U32(), (int)ir.U32(), ir.U16());
            if (blocks[i].U < 0 || blocks[i].C < 0) throw new InvalidDataException("bad block size");
            total += blocks[i].U;
        }
        if (total > 256L << 20) throw new InvalidDataException("bundle data too large");
        var nodeCount = ir.Count(100_000, "node");
        var nodeInfo = new (long Off, long Size, uint Flags, string Path)[nodeCount];
        for (var i = 0; i < nodeCount; i++) nodeInfo[i] = (ir.I64(), ir.I64(), ir.U32(), ir.CString());

        var data = new byte[total];
        var o = 0;
        foreach (var (u, c, f) in blocks)
        {
            Decompress(r.Span(c), u, f & CompressionMask).CopyTo(data.AsSpan(o));
            o += u;
        }
        var nodes = new List<BundleNode>(nodeCount);
        foreach (var (off, sz, nf, path) in nodeInfo)
        {
            if (off < 0 || sz < 0 || off + sz > data.Length) throw new InvalidDataException($"node {path} out of range");
            nodes.Add(new BundleNode(path, nf, data.AsSpan((int)off, (int)sz).ToArray()));
        }
        return nodes;
    }

    private static byte[] Decompress(ReadOnlySpan<byte> raw, int uncompressed, uint type) => type switch
    {
        0 => raw.Length == uncompressed ? raw.ToArray() : throw new InvalidDataException("stored block size mismatch"),
        1 => throw new NotSupportedException("LZMA-compressed bundle blocks are not supported"),
        2 or 3 => Lz4.Decode(raw, uncompressed),
        _ => throw new InvalidDataException($"unknown bundle compression type {type}"),
    };
}
