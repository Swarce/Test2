using System.Buffers.Binary;

namespace Cnr.NavGen.Nav;

/// <summary>A polygon of a Unity tile (32 bytes): u16 verts[6], u16 neis[6], u32 flags, u8 vertCount, u8 area,
/// u8 type, u8 pad. neis: 0 = border, 1..n = internal neighbour index + 1, 0x8000|dir = portal (dir 0 = +x, 2 = +z,
/// 4 = −x, 6 = −z).</summary>
public sealed class VandPoly
{
    public ushort[] Verts { get; } = new ushort[Vand.MaxVertsPerPoly];
    public ushort[] Neis { get; } = new ushort[Vand.MaxVertsPerPoly];
    public uint Flags { get; set; }
    public byte VertCount { get; set; }
    public byte Area { get; set; }
    public byte Type { get; set; }
    public byte Pad { get; set; }
}

public readonly record struct VandDetailMesh(uint VertBase, uint TriBase, ushort VertCount, ushort TriCount);
public readonly record struct VandDetailTri(ushort V0, ushort V1, ushort V2, ushort EdgeFlags);

public sealed class VandBvNode
{
    public ushort[] BMin { get; } = new ushort[3];
    public ushort[] BMax { get; } = new ushort[3];
    public int I { get; set; }
}

/// <summary>One Unity NavMesh tile ("VAND" v16, libunity 2022.3 addTile; design §3). Little-endian, sections packed.</summary>
public sealed class VandTile
{
    public int Version { get; set; } = Vand.Version;
    public int X { get; set; }
    public int Y { get; set; }
    public int Layer { get; set; }
    public float[] BMin { get; set; } = new float[3];
    public float[] BMax { get; set; } = new float[3];
    public float BvQuantFactor { get; set; } = 6f;
    /// <summary>vertCount × (x, y, z), world space, not quantized.</summary>
    public float[] Verts { get; set; } = [];
    public List<VandPoly> Polys { get; set; } = [];
    public List<VandDetailMesh> DetailMeshes { get; set; } = [];
    public float[] DetailVerts { get; set; } = [];
    public List<VandDetailTri> DetailTris { get; set; } = [];
    public List<VandBvNode> BvTree { get; set; } = [];

    public int VertCount => Verts.Length / 3;

    public (double X, double Y, double Z) Vert(int i) => (Verts[3 * i], Verts[3 * i + 1], Verts[3 * i + 2]);
}

/// <summary>Codec for the "VAND" tile blob.</summary>
public static class Vand
{
    public const uint Magic = 0x444E4156; // "VAND"
    public const int Version = 16;
    public const int HeaderSize = 0x48;
    public const int PolySize = 32;
    public const int DetailMeshSize = 12;
    public const int DetailTriSize = 8;
    public const int BvNodeSize = 16;
    public const int MaxVertsPerPoly = 6;
    public const ushort ExtLink = 0x8000;

    /// <summary>The size libunity's addTile requires, exactly.</summary>
    public static long Size(long verts, long polys, long detailMeshes, long detailVerts, long detailTris, long bvNodes) =>
        HeaderSize + 12 * verts + PolySize * polys + DetailMeshSize * detailMeshes + 12 * detailVerts + DetailTriSize * detailTris + BvNodeSize * bvNodes;

    /// <summary>Decodes a tile and applies addTile's own checks (magic, version 16, exact size).</summary>
    public static VandTile Decode(ReadOnlySpan<byte> blob)
    {
        var arr = blob.ToArray();
        return Decode(arr);
    }

    public static VandTile Decode(byte[] arr)
    {
        var b = arr.AsSpan();
        if (b.Length < HeaderSize) throw new InvalidDataException("tile shorter than its header");
        if (BinaryPrimitives.ReadUInt32LittleEndian(b) != Magic) throw new InvalidDataException("bad magic");
        int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(arr.AsSpan(o));
        float F(int o) => BinaryPrimitives.ReadSingleLittleEndian(arr.AsSpan(o));
        var t = new VandTile { Version = I(4), X = I(8), Y = I(12), Layer = I(16) };
        if (t.Version != Version) throw new InvalidDataException($"bad version {t.Version}");
        int polyCount = I(0x14), vertCount = I(0x18), dmCount = I(0x1C), dvCount = I(0x20), dtCount = I(0x24), bvCount = I(0x28);
        if (polyCount < 0 || vertCount < 0 || dmCount < 0 || dvCount < 0 || dtCount < 0 || bvCount < 0) throw new InvalidDataException("negative count");
        var size = Size(vertCount, polyCount, dmCount, dvCount, dtCount, bvCount);
        if (size != b.Length) throw new InvalidDataException($"size mismatch {size} != {b.Length}");
        t.BMin = [F(0x2C), F(0x30), F(0x34)];
        t.BMax = [F(0x38), F(0x3C), F(0x40)];
        t.BvQuantFactor = F(0x44);
        var o = HeaderSize;
        t.Verts = new float[vertCount * 3];
        for (var i = 0; i < t.Verts.Length; i++, o += 4) t.Verts[i] = F(o);
        for (var i = 0; i < polyCount; i++, o += PolySize)
        {
            var p = new VandPoly();
            for (var j = 0; j < MaxVertsPerPoly; j++)
            {
                p.Verts[j] = BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 2 * j)..]);
                p.Neis[j] = BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 12 + 2 * j)..]);
            }
            p.Flags = BinaryPrimitives.ReadUInt32LittleEndian(b[(o + 0x18)..]);
            p.VertCount = b[o + 0x1C]; p.Area = b[o + 0x1D]; p.Type = b[o + 0x1E]; p.Pad = b[o + 0x1F];
            t.Polys.Add(p);
        }
        for (var i = 0; i < dmCount; i++, o += DetailMeshSize)
            t.DetailMeshes.Add(new VandDetailMesh(BinaryPrimitives.ReadUInt32LittleEndian(b[o..]), BinaryPrimitives.ReadUInt32LittleEndian(b[(o + 4)..]),
                BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 8)..]), BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 10)..])));
        t.DetailVerts = new float[dvCount * 3];
        for (var i = 0; i < t.DetailVerts.Length; i++, o += 4) t.DetailVerts[i] = F(o);
        for (var i = 0; i < dtCount; i++, o += DetailTriSize)
            t.DetailTris.Add(new VandDetailTri(BinaryPrimitives.ReadUInt16LittleEndian(b[o..]), BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 2)..]),
                BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 4)..]), BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 6)..])));
        for (var i = 0; i < bvCount; i++, o += BvNodeSize)
        {
            var n = new VandBvNode();
            for (var a = 0; a < 3; a++)
            {
                n.BMin[a] = BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 2 * a)..]);
                n.BMax[a] = BinaryPrimitives.ReadUInt16LittleEndian(b[(o + 6 + 2 * a)..]);
            }
            n.I = I(o + 12);
            t.BvTree.Add(n);
        }
        return t;
    }

    public static byte[] Encode(VandTile t)
    {
        if (t.Verts.Length % 3 != 0 || t.DetailVerts.Length % 3 != 0) throw new ArgumentException("vertex arrays must hold xyz triples");
        var size = Size(t.VertCount, t.Polys.Count, t.DetailMeshes.Count, t.DetailVerts.Length / 3, t.DetailTris.Count, t.BvTree.Count);
        var b = new byte[size];
        var s = b.AsSpan();
        void I(int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o), v);
        void F(int o, float v) => BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), v);
        BinaryPrimitives.WriteUInt32LittleEndian(s, Magic);
        I(4, t.Version); I(8, t.X); I(12, t.Y); I(16, t.Layer);
        I(0x14, t.Polys.Count); I(0x18, t.VertCount); I(0x1C, t.DetailMeshes.Count); I(0x20, t.DetailVerts.Length / 3);
        I(0x24, t.DetailTris.Count); I(0x28, t.BvTree.Count);
        for (var a = 0; a < 3; a++) { F(0x2C + 4 * a, t.BMin[a]); F(0x38 + 4 * a, t.BMax[a]); }
        F(0x44, t.BvQuantFactor);
        var o = HeaderSize;
        foreach (var v in t.Verts) { F(o, v); o += 4; }
        foreach (var p in t.Polys)
        {
            for (var j = 0; j < MaxVertsPerPoly; j++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 2 * j)..], p.Verts[j]);
                BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 12 + 2 * j)..], p.Neis[j]);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 0x18)..], p.Flags);
            b[o + 0x1C] = p.VertCount; b[o + 0x1D] = p.Area; b[o + 0x1E] = p.Type; b[o + 0x1F] = p.Pad;
            o += PolySize;
        }
        foreach (var d in t.DetailMeshes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], d.VertBase);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 4)..], d.TriBase);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 8)..], d.VertCount);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 10)..], d.TriCount);
            o += DetailMeshSize;
        }
        foreach (var v in t.DetailVerts) { F(o, v); o += 4; }
        foreach (var d in t.DetailTris)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], d.V0);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 2)..], d.V1);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 4)..], d.V2);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 6)..], d.EdgeFlags);
            o += DetailTriSize;
        }
        foreach (var n in t.BvTree)
        {
            for (var a = 0; a < 3; a++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 2 * a)..], n.BMin[a]);
                BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 6 + 2 * a)..], n.BMax[a]);
            }
            I(o + 12, n.I);
            o += BvNodeSize;
        }
        if (o != b.Length) throw new InvalidOperationException("tile size bookkeeping error");
        return b;
    }
}
