using System.Buffers.Binary;

namespace Cnr.NavGen.Unity;

/// <summary>Positions and per-sub-mesh triangles of a Unity Mesh object (uncompressed vertex data; positions must be
/// float32 x3, triangle topology). Anything else is refused rather than guessed.</summary>
public sealed class UnityMesh
{
    public required string Name { get; init; }
    /// <summary>Per sub-mesh: 9 floats (three xyz positions) per triangle, mesh space.</summary>
    public required IReadOnlyList<float[]> SubMeshes { get; init; }

    private static int FormatSize(int format) => format switch
    {
        0 => 4,           // Float
        1 => 2,           // Float16
        2 or 3 => 1,      // UNorm8 / SNorm8
        4 or 5 => 2,      // UNorm16 / SNorm16
        6 or 7 => 1,      // UInt8 / SInt8
        8 or 9 => 2,      // UInt16 / SInt16
        10 or 11 => 4,    // UInt32 / SInt32
        _ => throw new NotSupportedException($"vertex format {format}"),
    };

    public static UnityMesh Read(SerializedFile sf, SerializedObject obj)
    {
        var m = sf.ReadObject(obj);
        var name = m.Str("m_Name");
        var vd = m.Obj("m_VertexData");
        var vcount = (int)vd.I("m_VertexCount");
        var channels = vd.Objs("m_Channels").Select(c => (Stream: (int)c.I("stream"), Offset: (int)c.I("offset"),
            Format: (int)c.I("format"), Dim: (int)c.I("dimension") & 0xF)).ToList();
        byte[] data = vd.Bytes("m_DataSize");
        if (data.Length == 0 && m.Has("m_StreamData"))
        {
            var sd = m.Obj("m_StreamData");
            var path = sd.Str("path");
            var off = sd.I("offset");
            var size = sd.I("size");
            var res = path.Length > 0 ? sf.Bundle?.Resource(path) : null;
            if (res is null || off < 0 || size < 0 || off + size > res.Length) throw new InvalidDataException($"mesh {name}: stream data unavailable");
            data = res.AsSpan((int)off, (int)size).ToArray();
        }
        if (channels.Count == 0 || channels[0].Dim != 3 || channels[0].Format != 0) throw new NotSupportedException($"mesh {name}: positions are not float3");
        // streams are laid out one after another, each starting on a 16-byte boundary
        var streams = channels.Max(c => c.Stream) + 1;
        var streamOffset = new int[streams];
        var stride = new int[streams];
        var o = 0;
        for (var s = 0; s < streams; s++)
        {
            stride[s] = channels.Where(c => c.Stream == s && c.Dim > 0).Sum(c => c.Dim * FormatSize(c.Format));
            streamOffset[s] = o;
            o += vcount * stride[s];
            o = (o + 15) & ~15;
        }
        var pos = channels[0];
        var positions = new float[vcount * 3];
        for (var i = 0; i < vcount; i++)
        {
            var at = streamOffset[pos.Stream] + i * stride[pos.Stream] + pos.Offset;
            if (at + 12 > data.Length) throw new InvalidDataException($"mesh {name}: vertex data too short");
            for (var a = 0; a < 3; a++) positions[3 * i + a] = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(at + 4 * a));
        }
        var u32 = m.I("m_IndexFormat") == 1;
        var ib = m.Bytes("m_IndexBuffer");
        var subs = new List<float[]>();
        foreach (var sm in m.Objs("m_SubMeshes"))
        {
            if (sm.I("topology") != 0) throw new NotSupportedException($"mesh {name}: non-triangle topology");
            var first = (int)sm.I("firstByte");
            var count = (int)sm.I("indexCount");
            var baseVertex = (int)sm.I("baseVertex");
            var isz = u32 ? 4 : 2;
            if (count % 3 != 0 || first < 0 || first + (long)count * isz > ib.Length) throw new InvalidDataException($"mesh {name}: bad index range");
            var tris = new float[count * 3];
            for (var k = 0; k < count; k++)
            {
                var idx = (u32 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(ib.AsSpan(first + 4 * k)) : BinaryPrimitives.ReadUInt16LittleEndian(ib.AsSpan(first + 2 * k))) + baseVertex;
                if (idx < 0 || idx >= vcount) throw new InvalidDataException($"mesh {name}: index out of range");
                tris[3 * k] = positions[3 * idx]; tris[3 * k + 1] = positions[3 * idx + 1]; tris[3 * k + 2] = positions[3 * idx + 2];
            }
            subs.Add(tris);
        }
        return new UnityMesh { Name = name, SubMeshes = subs };
    }
}
