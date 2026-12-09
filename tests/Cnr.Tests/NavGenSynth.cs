using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Cnr.Tests;

/// <summary>Synthetic stand-ins for the navgen inputs (bundles, region files, descriptions). No game data.</summary>
public static class NavGenSynth
{
    // ---------------------------------------------------------------- LZ4

    /// <summary>A valid LZ4 block holding only literals (no matches).</summary>
    public static byte[] Lz4Literals(byte[] data)
    {
        var o = new MemoryStream();
        var n = data.Length;
        o.WriteByte((byte)(Math.Min(15, n) << 4));
        if (n >= 15)
        {
            var rest = n - 15;
            while (rest >= 255) { o.WriteByte(255); rest -= 255; }
            o.WriteByte((byte)rest);
        }
        o.Write(data);
        return o.ToArray();
    }

    // ---------------------------------------------------------------- type tree + SerializedFile writer

    public sealed record Node(int Level, string Type, string Name, int Meta = 0, int TypeFlags = 0, int Size = -1);

    /// <summary>A reduced NavMeshData-like type tree: m_Name, m_NavMeshTiles[{m_MeshData, m_Hash}],
    /// m_NavMeshBuildSettings{agentTypeID, agentRadius, debug(u8, aligned)}, m_SourceBounds AABB.</summary>
    public static List<Node> NavMeshTree()
    {
        var l = new List<Node>
        {
            new(0, "NavMeshData", "Base"),
            new(1, "string", "m_Name"), new(2, "Array", "Array", 0x4000, 1), new(3, "int", "size"), new(3, "char", "data"),
            new(1, "vector", "m_NavMeshTiles"), new(2, "Array", "Array", 0, 1), new(3, "int", "size"),
            new(3, "NavMeshTileData", "data"),
            new(4, "vector", "m_MeshData"), new(5, "Array", "Array", 0x4000, 1), new(6, "int", "size"), new(6, "UInt8", "data"),
            new(4, "Hash128", "m_Hash"),
        };
        for (var i = 0; i < 16; i++) l.Add(new(5, "UInt8", $"bytes[{i}]"));
        l.AddRange([
            new(1, "NavMeshBuildSettings", "m_NavMeshBuildSettings"), new(2, "int", "agentTypeID"), new(2, "float", "agentRadius"),
            new(2, "UInt8", "debugFlag", 0x4000),
            new(1, "AABB", "m_SourceBounds"), new(2, "Vector3f", "m_Center"), new(3, "float", "x"), new(3, "float", "y"), new(3, "float", "z"),
            new(2, "Vector3f", "m_Extent"), new(3, "float", "x"), new(3, "float", "y"), new(3, "float", "z"),
        ]);
        return l;
    }

    public static byte[] NavMeshObject(string name, IReadOnlyList<byte[]> tiles, float radius, (float, float, float, float, float, float) bounds)
    {
        var w = new LeWriter();
        w.Str(name);
        w.I32(tiles.Count);
        foreach (var t in tiles)
        {
            w.I32(t.Length); w.Raw(t); w.Align4();
            for (var i = 0; i < 16; i++) w.U8((byte)i);
        }
        w.I32(0); w.F32(radius); w.U8(7); w.Align4();
        w.F32(bounds.Item1); w.F32(bounds.Item2); w.F32(bounds.Item3); w.F32(bounds.Item4); w.F32(bounds.Item5); w.F32(bounds.Item6);
        return w.ToArray();
    }

    private static byte[] TreeBlob(List<Node> nodes)
    {
        var strings = new MemoryStream();
        var offsets = new Dictionary<string, uint>();
        uint Off(string s)
        {
            if (s == "AABB") return 0x80000000; // offset 0 of Unity's common string table
            if (offsets.TryGetValue(s, out var o)) return o;
            o = (uint)strings.Length;
            strings.Write(Encoding.UTF8.GetBytes(s));
            strings.WriteByte(0);
            offsets[s] = o;
            return o;
        }
        var w = new LeWriter();
        var body = new LeWriter();
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            body.U16(1); body.U8((byte)n.Level); body.U8((byte)n.TypeFlags);
            body.U32(Off(n.Type)); body.U32(Off(n.Name)); body.I32(n.Size); body.I32(i); body.I32(n.Meta); body.U64(0);
        }
        w.I32(nodes.Count);
        w.I32((int)strings.Length);
        w.Raw(body.ToArray());
        w.Raw(strings.ToArray());
        return w.ToArray();
    }

    /// <summary>A SerializedFile v22 with one type (with type tree) and the given objects.</summary>
    public static byte[] SerializedFile(int classId, List<Node> tree, IReadOnlyList<(long PathId, byte[] Data)> objects) =>
        SerializedFile([(classId, tree)], objects.Select(o => (o.PathId, 0, o.Data)).ToList());

    /// <summary>A SerializedFile v22 with several types (with type trees) and the given objects.</summary>
    public static byte[] SerializedFile(IReadOnlyList<(int ClassId, List<Node> Tree)> types, IReadOnlyList<(long PathId, int TypeIndex, byte[] Data)> objects)
    {
        var m = new LeWriter();
        m.CStr("2022.3.62f2c1"); m.I32(13); m.U8(1);
        m.I32(types.Count);
        foreach (var (classId, tree) in types)
        {
            m.I32(classId); m.U8(0); m.I16(-1);
            if (classId == 114) m.Raw(new byte[16]);
            m.Raw(new byte[16]);
            m.Raw(TreeBlob(tree));
            m.I32(0); // type dependencies
        }
        const int headerSize = 48;
        m.I32(objects.Count);
        var starts = new List<long>();
        long at = 0;
        foreach (var (_, _, data) in objects)
        {
            starts.Add(at);
            at = (at + data.Length + 7) & ~7L;
        }
        for (var i = 0; i < objects.Count; i++)
        {
            while ((headerSize + m.Length) % 4 != 0) m.U8(0);
            m.I64(objects[i].PathId); m.I64(starts[i]); m.U32((uint)objects[i].Data.Length); m.I32(objects[i].TypeIndex);
        }
        m.I32(0); // script types
        m.I32(0); // externals
        m.I32(0); // ref types
        m.CStr("");
        var meta = m.ToArray();
        var dataOffset = (headerSize + meta.Length + 15) & ~15;
        var fileSize = dataOffset + at;
        var f = new byte[fileSize];
        var s = f.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], 22);
        BinaryPrimitives.WriteUInt32BigEndian(s[20..], (uint)meta.Length);
        BinaryPrimitives.WriteInt64BigEndian(s[24..], fileSize);
        BinaryPrimitives.WriteInt64BigEndian(s[32..], dataOffset);
        meta.CopyTo(f, headerSize);
        for (var i = 0; i < objects.Count; i++) objects[i].Data.CopyTo(f, dataOffset + (int)starts[i]);
        return f;
    }

    // ---------------------------------------------------------------- a synthetic "guide bundle" template

    private static IEnumerable<Node> StrNode(int l, string name) =>
        [new(l, "string", name), new(l + 1, "Array", "Array", 0x4000, 1), new(l + 2, "int", "size"), new(l + 2, "char", "data")];

    private static IEnumerable<Node> PPtrNode(int l, string type, string name) =>
        [new(l, type, name), new(l + 1, "int", "m_FileID"), new(l + 1, "SInt64", "m_PathID")];

    private static IEnumerable<Node> V3Node(int l, string name) =>
        [new(l, "Vector3f", name), new(l + 1, "float", "x"), new(l + 1, "float", "y"), new(l + 1, "float", "z")];

    private static IEnumerable<Node> QuatNode(int l, string name) =>
        [new(l, "Quaternionf", name), new(l + 1, "float", "x"), new(l + 1, "float", "y"), new(l + 1, "float", "z"), new(l + 1, "float", "w")];

    private static IEnumerable<Node> VecNode(int l, string name, IEnumerable<Node> elem) =>
        new Node[] { new(l, "vector", name), new(l + 1, "Array", "Array", 0, 1), new(l + 2, "int", "size") }.Concat(elem);

    private static IEnumerable<Node> AssetInfoNode(int l, string name) =>
        new Node[] { new(l, "AssetInfo", name), new(l + 1, "int", "preloadIndex"), new(l + 1, "int", "preloadSize") }.Concat(PPtrNode(l + 1, "PPtr<Object>", "asset"));

    public static List<Node> GameObjectTree() =>
    [
        new(0, "GameObject", "Base"),
        .. VecNode(1, "m_Component", [new(3, "ComponentPair", "data"), .. PPtrNode(4, "PPtr<Component>", "component")]),
        new(1, "unsigned int", "m_Layer"), .. StrNode(1, "m_Name"), new(1, "UInt16", "m_Tag"), new(1, "bool", "m_IsActive", 0x4000),
    ];

    public static List<Node> TransformTree(bool withFather = true)
    {
        List<Node> l =
        [
            new(0, "Transform", "Base"), .. PPtrNode(1, "PPtr<GameObject>", "m_GameObject"), .. QuatNode(1, "m_LocalRotation"),
            .. V3Node(1, "m_LocalPosition"), .. V3Node(1, "m_LocalScale"), .. VecNode(1, "m_Children", PPtrNode(3, "PPtr<Transform>", "data")),
        ];
        if (withFather) l.AddRange(PPtrNode(1, "PPtr<Transform>", "m_Father"));
        return l;
    }

    /// <summary>A NavMeshData tree with every field the writer touches (reduced build settings and link types).</summary>
    public static List<Node> FullNavMeshTree()
    {
        var hash = new List<Node> { new(4, "Hash128", "m_Hash") };
        for (var i = 0; i < 16; i++) hash.Add(new(5, "UInt8", $"bytes[{i}]"));
        return
        [
            new(0, "NavMeshData", "Base"), .. StrNode(1, "m_Name"),
            .. VecNode(1, "m_NavMeshTiles", [new(3, "NavMeshTileData", "data"), new(4, "vector", "m_MeshData"), new(5, "Array", "Array", 0x4000, 1),
                new(6, "int", "size"), new(6, "UInt8", "data"), .. hash]),
            new(1, "NavMeshBuildSettings", "m_NavMeshBuildSettings"), new(2, "int", "agentTypeID"), new(2, "float", "agentRadius"),
            .. VecNode(1, "m_Heightmaps", [new(3, "HeightmapData", "data"), .. V3Node(4, "position")]),
            .. VecNode(1, "m_HeightMeshes", [new(3, "HeightMeshData", "data"), new(4, "int", "x")]),
            .. VecNode(1, "m_OffMeshLinks", [new(3, "AutoOffMeshLinkData", "data"), .. V3Node(4, "m_Start")]),
            new(1, "AABB", "m_SourceBounds"), .. V3Node(2, "m_Center"), .. V3Node(2, "m_Extent"),
            .. QuatNode(1, "m_Rotation"), .. V3Node(1, "m_Position"), new(1, "int", "m_AgentTypeID"),
        ];
    }

    public static List<Node> AssetBundleTree() =>
    [
        new(0, "AssetBundle", "Base"), .. StrNode(1, "m_Name"), .. VecNode(1, "m_PreloadTable", PPtrNode(3, "PPtr<Object>", "data")),
        new(1, "map", "m_Container"), new(2, "Array", "Array", 0, 1), new(3, "int", "size"), new(3, "pair", "data"), .. StrNode(4, "first"),
        .. AssetInfoNode(4, "second"),
        .. AssetInfoNode(1, "m_MainAsset"), new(1, "unsigned int", "m_RuntimeCompatibility"), .. StrNode(1, "m_AssetBundleName"),
        .. VecNode(1, "m_Dependencies", StrNode(3, "data")), new(1, "bool", "m_IsStreamedSceneAssetBundle", 0x4000),
        new(1, "int", "m_ExplicitDataLayout"), new(1, "int", "m_PathFlags"),
        new(1, "map", "m_SceneHashes"), new(2, "Array", "Array", 0, 1), new(3, "int", "size"), new(3, "pair", "data"), .. StrNode(4, "first"), .. StrNode(4, "second"),
    ];

    private static void PPtr(LeWriter w, long id) { w.I32(0); w.I64(id); }

    /// <summary>A template bundle shaped like the guide bundle: types Transform, GameObject, NavMeshData, AssetBundle (in a
    /// different order than the writer uses) plus one object of each, hand-serialised here independently of the writer.</summary>
    public static (byte[] Bundle, Dictionary<long, byte[]> Objects) TemplateBundle(bool transformHasFather = true)
    {
        var go = new LeWriter();
        go.I32(1); PPtr(go, 3); go.U32(0); go.Str("Tpl"); go.U16(0); go.U8(1); go.Align4();
        var tr = new LeWriter();
        PPtr(tr, 2); foreach (var f in new[] { -0f, -0f, -0f, 1f, 1, 2, 3, 1, 1, 1 }) tr.F32(f); tr.I32(0);
        if (transformHasFather) PPtr(tr, 0);
        var nav = new LeWriter();
        nav.Str("33"); nav.I32(1); nav.I32(3); nav.Raw([1, 2, 3]); nav.Align4(); for (var i = 0; i < 16; i++) nav.U8(0);
        nav.I32(0); nav.F32(0.5f);
        nav.I32(0); nav.I32(0); nav.I32(0);
        foreach (var f in new[] { 40f, 18, 43, 40, 17, 30, 0, 0, 0, 1, 0, 0, 0 }) nav.F32(f);
        nav.I32(0);
        var ab = new LeWriter();
        ab.Str("tpl.bundle"); ab.I32(1); PPtr(ab, 4); ab.I32(1); ab.Str("0"); ab.I32(0); ab.I32(1); PPtr(ab, 4);
        ab.I32(0); ab.I32(0); PPtr(ab, 0); ab.U32(1); ab.Str("tpl.bundle"); ab.I32(1); ab.Str("dep.bundle");
        ab.U8(0); ab.Align4(); ab.I32(1); ab.I32(0); ab.I32(0);
        var objects = new Dictionary<long, byte[]> { [1] = ab.ToArray(), [2] = go.ToArray(), [3] = tr.ToArray(), [4] = nav.ToArray() };
        var sf = SerializedFile(
            [(142, AssetBundleTree()), (1, GameObjectTree()), (4, TransformTree(transformHasFather)), (238, FullNavMeshTree()), (114, [new(0, "MonoBehaviour", "Base")])],
            [(1, 0, objects[1]), (2, 1, objects[2]), (3, 2, objects[3]), (4, 3, objects[4])]);
        return (Bundle("CAB-template", sf, true), objects);
    }

    // ---------------------------------------------------------------- Addressables catalog

    private static byte[] Ascii(string s) { var w = new LeWriter(); w.U8(0); var b = Encoding.ASCII.GetBytes(s); w.I32(b.Length); w.Raw(b); return w.ToArray(); }

    /// <summary>A small Addressables 1.22 JSON catalog: one bundle (guide.bundle) holding the map-33 navmesh key, an
    /// int key, and a dependency key, written in the stock layout (compact JSON, four base64 blobs).</summary>
    public static byte[] Catalog()
    {
        string[] keys = ["guide.bundle", "Gameplays/Guide/NavMesh/33.asset", "-424242"];
        var kd = new LeWriter();
        kd.I32(keys.Length + 1);
        var offs = new List<int>();
        foreach (var k in keys) { offs.Add(kd.Length); kd.Raw(Ascii(k)); }
        offs.Add(kd.Length); kd.U8(4); kd.I32(12345); // an int key
        // buckets: guide.bundle -> [0], 33.asset -> [1], dep -> [0], 12345 -> [1]
        var bd = new LeWriter();
        bd.I32(4);
        foreach (var (o, e) in new[] { (offs[0], 0), (offs[1], 1), (offs[2], 0), (offs[3], 1) }) { bd.I32(o); bd.I32(1); bd.I32(e); }
        var xd = new LeWriter();
        var asm = Encoding.ASCII.GetBytes("Unity.ResourceManager, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
        var cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
        var js = Encoding.Unicode.GetBytes("{\"m_Hash\":\"aa\",\"m_Crc\":0,\"m_Timeout\":0,\"m_ChunkedTransfer\":false,\"m_RedirectLimit\":-1," +
            "\"m_RetryCount\":0,\"m_BundleName\":\"bb\",\"m_AssetLoadMode\":0,\"m_BundleSize\":100,\"m_UseCrcForCachedBundles\":true," +
            "\"m_UseUWRForLocalBundles\":false,\"m_ClearOtherCachedVersionsWhenLoaded\":false}");
        xd.U8(7); xd.U8((byte)asm.Length); xd.Raw(asm); xd.U8((byte)cls.Length); xd.Raw(cls); xd.I32(js.Length); xd.Raw(js);
        var ed = new LeWriter();
        ed.I32(2);
        foreach (var v in new[] { 0, 0, -1, 0, 0, 0, 0 }) ed.I32(v);               // the bundle
        foreach (var v in new[] { 1, 1, 2, 777001, -1, 1, 1 }) ed.I32(v);       // the 33 navmesh
        var json = "{\"m_LocatorId\":\"AddressablesMainContentCatalog\",\"m_InternalIds\":[\"{UnityEngine.AddressableAssets.Addressables.RuntimePath}/Android/guide.bundle\",\"x1\"]," +
                   "\"m_ProviderIds\":[\"UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider\",\"UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider\"]," +
                   $"\"m_KeyDataString\":\"{Convert.ToBase64String(kd.ToArray())}\",\"m_BucketDataString\":\"{Convert.ToBase64String(bd.ToArray())}\"," +
                   $"\"m_EntryDataString\":\"{Convert.ToBase64String(ed.ToArray())}\",\"m_ExtraDataString\":\"{Convert.ToBase64String(xd.ToArray())}\"," +
                   "\"m_resourceTypes\":[{\"m_AssemblyName\":\"Unity.ResourceManager\",\"m_ClassName\":\"UnityEngine.ResourceManagement.ResourceProviders.IAssetBundleResource\"}," +
                   "{\"m_AssemblyName\":\"UnityEngine.AIModule\",\"m_ClassName\":\"UnityEngine.AI.NavMeshData\"},{\"m_AssemblyName\":\"UnityEngine.CoreModule\",\"m_ClassName\":\"UnityEngine.GameObject\"}]," +
                   "\"m_InternalIdPrefixes\":[]}";
        return Encoding.UTF8.GetBytes(json);
    }

    /// <summary>A UnityFS bundle (format 8) with one node; <paramref name="lz4"/> stores block info and data as LZ4.</summary>
    public static byte[] Bundle(string nodePath, byte[] node, bool lz4)
    {
        var info = new BeWriter();
        info.Raw(new byte[16]);
        info.I32(1);
        var block = lz4 ? Lz4Literals(node) : node;
        info.U32((uint)node.Length); info.U32((uint)block.Length); info.U16((ushort)(lz4 ? 2 : 0));
        info.I32(1);
        info.I64(0); info.I64(node.Length); info.U32(4); info.CStr(nodePath);
        var infoRaw = info.ToArray();
        var infoStored = lz4 ? Lz4Literals(infoRaw) : infoRaw;
        var h = new BeWriter();
        h.CStr("UnityFS"); h.U32(8); h.CStr("5.x.x"); h.CStr("2022.3.62f2c1");
        var sizePos = h.Length;
        h.I64(0);
        h.U32((uint)infoStored.Length); h.U32((uint)infoRaw.Length);
        h.U32((uint)((lz4 ? 3 : 0) | 0x40 | 0x200));
        while (h.Length % 16 != 0) h.U8(0);
        h.Raw(infoStored);
        while (h.Length % 16 != 0) h.U8(0);
        h.Raw(block);
        var b = h.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(sizePos), b.Length);
        return b;
    }

    // ---------------------------------------------------------------- NBT region

    public static byte[] Section(params (int X, int Y, int Z, ushort Id, byte Dir)[] cells)
    {
        var a = new byte[20736];
        foreach (var (x, y, z, id, dir) in cells)
        {
            var off = 4 * ((z + 1) + 18 * (x + 1) + 324 * y);
            a[off] = (byte)id; a[off + 1] = (byte)(id >> 8); a[off + 3] = dir;
        }
        return a;
    }

    /// <summary>gzip NBT: root compound "region" holding one ByteArray per section key.</summary>
    public static byte[] Region(IReadOnlyDictionary<string, byte[]> sections)
    {
        var w = new BeWriter();
        w.U8(10); w.NbtStr("region");
        w.U8(8); w.NbtStr("comment"); w.NbtStr("synthetic");
        foreach (var (k, v) in sections) { w.U8(7); w.NbtStr(k); w.I32(v.Length); w.Raw(v); }
        w.U8(0);
        var o = new MemoryStream();
        using (var gz = new GZipStream(o, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(w.ToArray());
        return o.ToArray();
    }

    // ---------------------------------------------------------------- description

    public static byte[] Description(string password, string json)
    {
        var salt = Enumerable.Range(0, 16).Select(i => (byte)(i * 7 + 3)).ToArray();
        var iv = Enumerable.Range(0, 16).Select(i => (byte)(i * 13 + 1)).ToArray();
        var key = Cnr.NavGen.Voxel.Description.DeriveKey(Encoding.UTF8.GetBytes(password), salt);
        using var aes = Aes.Create();
        aes.Key = key;
        var plain = new byte[] { 1, 2, 3, 4, (byte)'{', 6, 7, 8 }.Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        var ct = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
        return [.. iv, .. salt, .. ct];
    }

    // ---------------------------------------------------------------- writers

    public class LeWriter
    {
        protected readonly MemoryStream S = new();
        public int Length => (int)S.Length;
        public byte[] ToArray() => S.ToArray();
        public void Raw(byte[] b) => S.Write(b);
        public void U8(byte v) => S.WriteByte(v);
        public virtual void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); S.Write(b); }
        public virtual void I16(short v) => U16((ushort)v);
        public virtual void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); S.Write(b); }
        public void I32(int v) => U32((uint)v);
        public virtual void U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); S.Write(b); }
        public void I64(long v) => U64((ulong)v);
        public void F32(float v) => U32(BitConverter.SingleToUInt32Bits(v));
        public void CStr(string s) { S.Write(Encoding.UTF8.GetBytes(s)); S.WriteByte(0); }
        public void Str(string s) { var b = Encoding.UTF8.GetBytes(s); I32(b.Length); S.Write(b); Align4(); }
        public void Align4() { while (S.Length % 4 != 0) S.WriteByte(0); }
    }

    public sealed class BeWriter : LeWriter
    {
        public override void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); S.Write(b); }
        public override void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); S.Write(b); }
        public override void U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); S.Write(b); }
        public void NbtStr(string s) { var b = Encoding.UTF8.GetBytes(s); U16((ushort)b.Length); S.Write(b); }
    }
}
