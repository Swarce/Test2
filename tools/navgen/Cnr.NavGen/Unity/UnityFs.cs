namespace Cnr.NavGen.Unity;

/// <summary>One file inside a UnityFS bundle (a SerializedFile "CAB-…" or its .resS/.resource data).</summary>
public sealed record BundleNode(string Path, uint Flags, byte[] Data)
{
    /// <summary>Node flag 4: the node is a SerializedFile.</summary>
    public bool IsSerializedFile => (Flags & 4) != 0;
}

/// <summary>Reader for UnityFS asset bundles (format 6..8, Unity 2019+). Supports uncompressed, LZ4 and LZ4HC blocks;
/// LZMA is refused (the game's bundles do not use it).</summary>
public sealed class UnityFs
{
    public const uint FlagCompressionMask = 0x3F;
    public const uint FlagBlocksAndDirectoryCombined = 0x40;
    public const uint FlagBlocksInfoAtEnd = 0x80;
    public const uint FlagBlockInfoNeedPaddingAtStart = 0x200;

    public required uint FormatVersion { get; init; }
    public required string PlayerVersion { get; init; }
    public required string EngineVersion { get; init; }
    public required uint Flags { get; init; }
    public required IReadOnlyList<BundleNode> Nodes { get; init; }

    public static bool IsUnityFs(ReadOnlySpan<byte> data) => data.StartsWith("UnityFS\0"u8);

    public static UnityFs Read(byte[] file)
    {
        if (!IsUnityFs(file)) throw new InvalidDataException("not a UnityFS bundle");
        var r = new EndianReader(file, bigEndian: true);
        r.CString();
        var format = r.U32();
        var player = r.CString();
        var engine = r.CString();
        if (format < 6 || format > 8) throw new InvalidDataException($"unsupported UnityFS format {format}");
        var size = r.I64();
        if (size != file.Length) throw new InvalidDataException($"bundle size field {size} != file size {file.Length}");
        var compressedInfo = (int)r.U32();
        var uncompressedInfo = (int)r.U32();
        var flags = r.U32();
        if (format >= 7) r.Align(16);
        byte[] infoRaw;
        if ((flags & FlagBlocksInfoAtEnd) != 0)
        {
            if (compressedInfo > file.Length) throw new InvalidDataException("block info out of range");
            infoRaw = file.AsSpan(file.Length - compressedInfo, compressedInfo).ToArray();
        }
        else infoRaw = r.Bytes(compressedInfo);
        var info = Decompress(infoRaw, uncompressedInfo, flags & FlagCompressionMask);
        if ((flags & FlagBlockInfoNeedPaddingAtStart) != 0) r.Align(16);

        var ir = new EndianReader(info, bigEndian: true);
        ir.Skip(16); // uncompressed data hash
        var blockCount = ir.I32();
        if (blockCount < 0 || blockCount > 1_000_000) throw new InvalidDataException("bad block count");
        var blocks = new (int U, int C, ushort F)[blockCount];
        long total = 0;
        for (var i = 0; i < blockCount; i++)
        {
            blocks[i] = ((int)ir.U32(), (int)ir.U32(), ir.U16());
            total += blocks[i].U;
        }
        if (total > int.MaxValue) throw new InvalidDataException("bundle data too large");
        var nodeCount = ir.I32();
        if (nodeCount < 0 || nodeCount > 100_000) throw new InvalidDataException("bad node count");
        var nodeInfo = new (long Off, long Size, uint Flags, string Path)[nodeCount];
        for (var i = 0; i < nodeCount; i++) nodeInfo[i] = (ir.I64(), ir.I64(), ir.U32(), ir.CString());

        var data = new byte[total];
        var o = 0;
        foreach (var (u, c, f) in blocks)
        {
            var raw = r.Bytes(c);
            Decompress(raw, u, f & FlagCompressionMask).CopyTo(data, o);
            o += u;
        }
        var nodes = new List<BundleNode>();
        foreach (var (off, sz, nf, path) in nodeInfo)
        {
            if (off < 0 || sz < 0 || off + sz > data.Length) throw new InvalidDataException($"node {path} out of range");
            nodes.Add(new BundleNode(path, nf, data.AsSpan((int)off, (int)sz).ToArray()));
        }
        return new UnityFs { FormatVersion = format, PlayerVersion = player, EngineVersion = engine, Flags = flags, Nodes = nodes };
    }

    private static byte[] Decompress(byte[] raw, int uncompressed, uint type) => type switch
    {
        0 => raw.Length == uncompressed ? raw : throw new InvalidDataException("stored block size mismatch"),
        2 or 3 => Lz4Block.Decode(raw, uncompressed),
        _ => throw new NotSupportedException($"bundle compression type {type} is not supported"),
    };

    /// <summary>The bundle's SerializedFiles, parsed.</summary>
    public IEnumerable<SerializedFile> SerializedFiles() =>
        Nodes.Where(n => n.IsSerializedFile).Select(n => SerializedFile.Read(n.Data, n.Path, this));

    /// <summary>Data of a node by its file name (for m_StreamData paths such as "archive:/CAB-x/CAB-x.resS").</summary>
    public byte[]? Resource(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return Nodes.FirstOrDefault(n => n.Path == name)?.Data;
    }
}
