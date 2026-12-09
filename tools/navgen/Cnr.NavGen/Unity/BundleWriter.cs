namespace Cnr.NavGen.Unity;

/// <summary>An object to write: its path id, the index of its type in the written type list, and its serialised data.</summary>
public sealed record WrittenObject(long PathId, int TypeIndex, byte[] Data);

/// <summary>Writers for an uncompressed UnityFS bundle holding one SerializedFile (metadata version 22). Type entries
/// are copied raw from a template file of the same Unity version (the player's own guide bundle), so no type tree is
/// ever hand-written; there are no script types, no externals and no reference types.</summary>
public static class BundleWriter
{
    public const uint SerializedFileVersion = 22;
    public const int SerializedFileHeaderSize = 48;
    public const uint NodeFlagSerializedFile = 4;
    /// <summary>Block flag of an uncompressed ("streamed") storage block, as written for uncompressed bundles.</summary>
    public const ushort BlockFlagsUncompressed = 0x40;

    /// <summary>SerializedFile v22: header, metadata (unity version, platform, type tree flag, the template's raw type
    /// entries, the object table sorted by signed path id), then the object data, each start 8-byte aligned. The file
    /// ends at the end of the last object.</summary>
    public static byte[] WriteSerializedFile(SerializedFile template, IReadOnlyList<int> templateTypeIndices, IReadOnlyList<WrittenObject> objects)
    {
        if (template.Version != SerializedFileVersion) throw new InvalidDataException($"template SerializedFile version {template.Version}, expected {SerializedFileVersion}");
        if (!template.EnableTypeTree) throw new InvalidDataException("template has no type trees");
        foreach (var ti in templateTypeIndices)
        {
            var t = template.Types[ti];
            if (t.ScriptTypeIndex != -1 || t.ScriptId is not null || t.Dependencies.Length != 0 || t.Tree is null)
                throw new InvalidDataException($"template type {t.ClassId} is not a plain engine type with a type tree");
        }
        var ordered = objects.OrderBy(o => o.PathId).ToList();
        for (var i = 1; i < ordered.Count; i++)
            if (ordered[i].PathId == ordered[i - 1].PathId) throw new InvalidDataException($"duplicate path id {ordered[i].PathId}");
        if (ordered.Any(o => o.TypeIndex < 0 || o.TypeIndex >= templateTypeIndices.Count)) throw new InvalidDataException("object type index out of range");

        // object data layout (relative to the data offset)
        var starts = new long[ordered.Count];
        long pos = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            pos = (pos + 7) & ~7L;
            starts[i] = pos;
            pos += ordered[i].Data.Length;
        }
        var dataSize = pos;

        var m = new EndianWriter(template.BigEndianData);
        m.CString(template.UnityVersion);
        m.I32(template.TargetPlatform);
        m.Bool(true);
        m.I32(templateTypeIndices.Count);
        foreach (var ti in templateTypeIndices)
        {
            var t = template.Types[ti];
            m.Bytes(template.Data.AsSpan(t.RawStart, t.RawEnd - t.RawStart));
        }
        m.I32(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            m.Align(4); // the header is 48 bytes, so this is also 4-aligned within the file
            m.I64(ordered[i].PathId);
            m.I64(starts[i]);
            m.U32(checked((uint)ordered[i].Data.Length));
            m.I32(ordered[i].TypeIndex);
        }
        m.I32(0); // script types
        m.I32(0); // externals
        m.I32(0); // reference types (v20+)
        m.CString(""); // user information
        var meta = m.ToArray();
        long dataOffset = (SerializedFileHeaderSize + meta.Length + 15) & ~15L;
        var fileSize = dataOffset + dataSize;

        var h = new EndianWriter(bigEndian: true);
        h.U32(0); h.U32(0); h.U32(SerializedFileVersion); h.U32(0);
        h.U8(template.BigEndianData ? (byte)1 : (byte)0); h.U8(0); h.U8(0); h.U8(0);
        h.U32((uint)meta.Length);
        h.I64(fileSize);
        h.I64(dataOffset);
        h.I64(0);
        var file = new byte[fileSize];
        h.ToArray().CopyTo(file, 0);
        meta.CopyTo(file, SerializedFileHeaderSize);
        for (var i = 0; i < ordered.Count; i++) ordered[i].Data.CopyTo(file, dataOffset + starts[i]);
        return file;
    }

    /// <summary>UnityFS with one uncompressed block and one node (flags 0x40: block info right after the header,
    /// directory combined, no compression).</summary>
    public static byte[] WriteUnityFs(uint formatVersion, string playerVersion, string engineVersion, string nodePath, byte[] node)
    {
        if (formatVersion < 6 || formatVersion > 8) throw new InvalidDataException($"unsupported UnityFS format {formatVersion}");
        var info = new EndianWriter(bigEndian: true);
        info.Bytes(new byte[16]); // uncompressed data hash (unused)
        info.I32(1);
        info.U32(checked((uint)node.Length));
        info.U32(checked((uint)node.Length));
        info.U16(BlockFlagsUncompressed);
        info.I32(1);
        info.I64(0);
        info.I64(node.Length);
        info.U32(NodeFlagSerializedFile);
        info.CString(nodePath);
        var infoBytes = info.ToArray();

        var w = new EndianWriter(bigEndian: true);
        w.CString("UnityFS");
        w.U32(formatVersion);
        w.CString(playerVersion);
        w.CString(engineVersion);
        var sizePos = w.Length;
        w.I64(0); // patched below
        w.U32((uint)infoBytes.Length);
        w.U32((uint)infoBytes.Length);
        w.U32(UnityFs.FlagBlocksAndDirectoryCombined);
        if (formatVersion >= 7) w.Align(16);
        w.Bytes(infoBytes);
        w.Bytes(node);
        var file = w.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(sizePos), file.Length);
        return file;
    }
}
