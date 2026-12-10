using System.Text;

namespace Cnr.Services.Online.Config;

/// <summary>
/// Just enough of a Unity SerializedFile (metadata format 19..22; the game's bundles use 22) to pull out its
/// TextAssets. Header (big-endian): metadata size, file size, version, data offset, endianness byte, then in v22 the
/// 64-bit sizes and data offset. Metadata: Unity version, platform, type-tree flag, the type list (type trees are
/// skipped, not interpreted), then the object table (path id, 64-bit byte start in v22, byte size, type index).
/// A TextAsset (class 49) object is <c>m_Name</c> (int32 length + UTF-8, aligned to 4) then <c>m_Script</c>
/// (int32 length + bytes). Malformed input throws <see cref="InvalidDataException"/>.
/// </summary>
internal static class SerializedFile
{
    public const int ClassTextAsset = 49;
    private const int ClassMonoBehaviour = 114;

    /// <summary>Every TextAsset of the file as (m_Name, m_Script), in object-table order.</summary>
    public static List<(string Name, byte[] Script)> TextAssets(byte[] data)
    {
        var r = new ByteReader(data, bigEndian: true);
        long metadataSize = r.U32();
        long fileSize = r.U32();
        var version = r.U32();
        long dataOffset = r.U32();
        if (version < 19 || version > 22) throw new InvalidDataException($"unsupported SerializedFile version {version}");
        var big = r.U8() != 0;
        r.Skip(3);
        if (version >= 22)
        {
            metadataSize = r.U32();
            fileSize = r.I64();
            dataOffset = r.I64();
            r.I64();
        }
        if (fileSize > data.Length || dataOffset < 0 || dataOffset > fileSize) throw new InvalidDataException("SerializedFile header out of range");
        r.BigEndian = big;
        r.CString();                                       // Unity version
        r.I32();                                           // target platform
        var typeTree = r.Bool();
        var typeCount = r.Count(100_000, "type");
        var classIds = new int[typeCount];
        for (var i = 0; i < typeCount; i++) classIds[i] = SkipType(r, version, typeTree);

        var objectCount = r.Count(10_000_000, "object");
        var objects = new List<(long Start, uint Size, int ClassId)>(objectCount);
        for (var i = 0; i < objectCount; i++)
        {
            r.Align(4);
            r.I64();                                       // path id
            var start = version >= 22 ? r.I64() : r.U32();
            var size = r.U32();
            var ti = r.I32();
            if (ti < 0 || ti >= typeCount) throw new InvalidDataException($"object {i} has bad type index {ti}");
            if (start < 0 || dataOffset + start + size > fileSize) throw new InvalidDataException($"object {i} out of range");
            objects.Add((start, size, classIds[ti]));
        }

        var result = new List<(string, byte[])>();
        foreach (var (start, size, classId) in objects)
        {
            if (classId != ClassTextAsset) continue;
            var o = new ByteReader(data, (int)(dataOffset + start), (int)size, big);
            var nameLen = o.Count(1 << 20, "name length");
            var name = Encoding.UTF8.GetString(o.Span(nameLen));
            o.Align(4);
            var scriptLen = o.Count(64 << 20, "script length");
            result.Add((name, o.Bytes(scriptLen)));
        }
        return result;
    }

    /// <summary>Skips one type entry and returns its class id.</summary>
    private static int SkipType(ByteReader r, uint version, bool typeTree)
    {
        var classId = r.I32();
        r.Bool();                                          // is stripped
        r.I16();                                           // script type index
        if (classId == ClassMonoBehaviour) r.Skip(16);     // script id
        r.Skip(16);                                        // old type hash
        if (!typeTree) return classId;
        var nodes = r.Count(1_000_000, "type tree node");
        var strings = r.Count(64 << 20, "type tree string buffer");
        r.Skip(nodes * (version >= 19 ? 32 : 24));
        r.Skip(strings);
        if (version >= 21)
        {
            var deps = r.Count(100_000, "type dependency");
            r.Skip(deps * 4);
        }
        return classId;
    }
}
