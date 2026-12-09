using System.Security.Cryptography;
using System.Text;
using Cnr.NavGen.Nav;

namespace Cnr.NavGen.Unity;

/// <summary>An asset of the generated bundle, addressed by its m_Container key.</summary>
public abstract record NavBundleAsset(string Key);

public sealed record NavMeshBundleAsset(string Key, string Name, IReadOnlyList<byte[]> Tiles, SourceBounds Bounds) : NavBundleAsset(Key);

/// <summary>A prefab: a root GameObject (Transform only, at local 0) with child GameObjects (Transform only).</summary>
public sealed record PrefabBundleAsset(string Key, string RootName, IReadOnlyList<(string Name, (float X, float Y, float Z) Local)> Children) : NavBundleAsset(Key);

/// <summary>What the writer takes from the player's guide bundle: the raw type entries of GameObject, Transform,
/// NavMeshData and AssetBundle, and one object of each as a field template (design §5.1). The type trees must have
/// the fields the writer sets, or it refuses.</summary>
public sealed class NavBundleTemplate
{
    /// <summary>Classes the generated bundle uses, in the order their type entries are written.</summary>
    public static readonly int[] Classes =
        [SerializedFile.ClassTransform, SerializedFile.ClassGameObject, SerializedFile.ClassNavMeshData, SerializedFile.ClassAssetBundle];

    /// <summary>Dotted fields (see <see cref="TypeTreeNode.Fields"/>) every template type must have.</summary>
    public static readonly IReadOnlyDictionary<int, string[]> RequiredFields = new Dictionary<int, string[]>
    {
        [SerializedFile.ClassGameObject] =
        [
            "Base.m_Component:vector", "Base.m_Component.Array.data.component:PPtr<Component>", "Base.m_Layer:unsigned int",
            "Base.m_Name:string", "Base.m_Tag:UInt16", "Base.m_IsActive:bool",
        ],
        [SerializedFile.ClassTransform] =
        [
            "Base.m_GameObject:PPtr<GameObject>", "Base.m_LocalRotation:Quaternionf", "Base.m_LocalPosition:Vector3f",
            "Base.m_LocalScale:Vector3f", "Base.m_Children:vector", "Base.m_Father:PPtr<Transform>",
        ],
        [SerializedFile.ClassNavMeshData] =
        [
            "Base.m_Name:string", "Base.m_NavMeshTiles:vector", "Base.m_NavMeshTiles.Array.data.m_MeshData:vector",
            "Base.m_NavMeshTiles.Array.data.m_Hash:Hash128", "Base.m_NavMeshBuildSettings:NavMeshBuildSettings",
            "Base.m_Heightmaps:vector", "Base.m_HeightMeshes:vector", "Base.m_OffMeshLinks:vector", "Base.m_SourceBounds:AABB",
            "Base.m_SourceBounds.m_Center:Vector3f", "Base.m_SourceBounds.m_Extent:Vector3f", "Base.m_Rotation:Quaternionf",
            "Base.m_Position:Vector3f", "Base.m_AgentTypeID:int",
        ],
        [SerializedFile.ClassAssetBundle] =
        [
            "Base.m_Name:string", "Base.m_PreloadTable:vector", "Base.m_Container:map", "Base.m_Container.Array.data.first:string",
            "Base.m_Container.Array.data.second:AssetInfo", "Base.m_Container.Array.data.second.preloadIndex:int",
            "Base.m_Container.Array.data.second.preloadSize:int", "Base.m_Container.Array.data.second.asset:PPtr<Object>",
            "Base.m_MainAsset:AssetInfo", "Base.m_AssetBundleName:string", "Base.m_Dependencies:vector",
            "Base.m_IsStreamedSceneAssetBundle:bool",
        ],
    };

    public required SerializedFile File { get; init; }
    public required uint FormatVersion { get; init; }
    public required string PlayerVersion { get; init; }
    public required string EngineVersion { get; init; }
    /// <summary>Template type index per class.</summary>
    public required IReadOnlyDictionary<int, int> TypeIndex { get; init; }
    public required UObject GameObject { get; init; }
    public required UObject Transform { get; init; }
    public required UObject NavMeshData { get; init; }
    public required UObject AssetBundle { get; init; }

    public static NavBundleTemplate From(byte[] guideBundle)
    {
        var fs = UnityFs.Read(guideBundle);
        var sfs = fs.SerializedFiles().ToList();
        if (sfs.Count != 1) throw new InvalidDataException($"template bundle has {sfs.Count} SerializedFiles, expected 1");
        var sf = sfs[0];
        var typeIndex = new Dictionary<int, int>();
        foreach (var c in Classes)
        {
            var i = sf.Types.ToList().FindIndex(t => t.ClassId == c);
            if (i < 0) throw new InvalidDataException($"template bundle has no type {c}");
            var tree = sf.Types[i].Tree ?? throw new InvalidDataException($"template type {c} has no type tree");
            var fields = tree.Fields().ToHashSet(StringComparer.Ordinal);
            var missing = RequiredFields[c].Where(f => !fields.Contains(f)).ToList();
            if (missing.Count > 0)
                throw new InvalidDataException($"template type {c} ({tree.Type}) lacks {string.Join(", ", missing)}: another Unity version? refusing to write");
            typeIndex[c] = i;
        }
        UObject First(int c, Func<UObject, bool>? pick = null)
        {
            foreach (var o in sf.OfClass(c))
            {
                var v = sf.ReadObject(o);
                if (pick is null || pick(v)) return v;
            }
            throw new InvalidDataException($"template bundle has no usable object of class {c}");
        }
        return new NavBundleTemplate
        {
            File = sf, FormatVersion = fs.FormatVersion, PlayerVersion = fs.PlayerVersion, EngineVersion = fs.EngineVersion, TypeIndex = typeIndex,
            GameObject = First(SerializedFile.ClassGameObject, g => g.List("m_Component").Count >= 1),
            Transform = First(SerializedFile.ClassTransform),
            NavMeshData = First(SerializedFile.ClassNavMeshData, n => n.List("m_NavMeshTiles").Count >= 1),
            AssetBundle = First(SerializedFile.ClassAssetBundle),
        };
    }

    public TypeTreeNode Tree(int classId) => File.Types[TypeIndex[classId]].Tree!;
}

/// <summary>Builds the generated nav bundle (design §5.1): AssetBundle at path id 1, deterministic path ids
/// (first 8 bytes of md5(name)), m_Container sorted ordinally, m_PreloadTable = every object of each asset,
/// uncompressed UnityFS, CAB name = "CAB-" + md5(bundle name).</summary>
public static class NavBundle
{
    public const long AssetBundlePathId = 1;

    public static long PathId(string name)
    {
        var v = BitConverter.ToInt64(MD5.HashData(Encoding.UTF8.GetBytes(name)), 0);
        return v == 0 ? 2 : v;
    }

    public static string CabName(string bundleName) => "CAB-" + Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(bundleName))).ToLowerInvariant();

    /// <summary>Writes the bundle. <paramref name="bundleName"/> is the 32-hex name (m_Name = name + ".bundle").</summary>
    public static byte[] Build(NavBundleTemplate t, string bundleName, IReadOnlyList<NavBundleAsset> assets)
    {
        var keys = assets.Select(a => a.Key).ToList();
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count) throw new InvalidDataException("duplicate container key");
        var objects = new Dictionary<long, (int Class, UObject Value)>();
        void Add(long pid, int cls, UObject v)
        {
            if (pid == AssetBundlePathId && cls != SerializedFile.ClassAssetBundle) throw new InvalidDataException("path id 1 is reserved for the AssetBundle");
            if (!objects.TryAdd(pid, (cls, v))) throw new InvalidDataException($"path id collision {pid}");
        }
        var container = new List<(string Key, long Main, int PreloadIndex, int PreloadSize)>();
        var preload = new List<long>();
        foreach (var a in assets)
        {
            var members = new List<long>();
            long main;
            var basePath = bundleName + "/" + a.Key;
            switch (a)
            {
                case NavMeshBundleAsset n:
                    main = PathId(basePath);
                    Add(main, SerializedFile.ClassNavMeshData, NavMesh(t, n));
                    members.Add(main);
                    break;
                case PrefabBundleAsset p:
                    {
                        long rootGo = PathId(basePath + "/go"), rootTr = PathId(basePath + "/tr");
                        var kids = p.Children.Select((c, i) => (Go: PathId($"{basePath}/go/{i}"), Tr: PathId($"{basePath}/tr/{i}"), c.Name, c.Local)).ToList();
                        Add(rootGo, SerializedFile.ClassGameObject, GameObject(t, p.RootName, rootTr));
                        Add(rootTr, SerializedFile.ClassTransform, Transform(t, rootGo, (0f, 0f, 0f), 0, kids.Select(k => k.Tr)));
                        members.Add(rootGo); members.Add(rootTr);
                        foreach (var k in kids)
                        {
                            Add(k.Go, SerializedFile.ClassGameObject, GameObject(t, k.Name, k.Tr));
                            Add(k.Tr, SerializedFile.ClassTransform, Transform(t, k.Go, k.Local, rootTr, []));
                            members.Add(k.Go); members.Add(k.Tr);
                        }
                        main = rootGo;
                        break;
                    }
                default: throw new ArgumentException($"unknown asset kind {a.GetType().Name}");
            }
            container.Add((a.Key, main, preload.Count, members.Count));
            preload.AddRange(members);
        }
        Add(AssetBundlePathId, SerializedFile.ClassAssetBundle, AssetBundle(t, bundleName, container, preload));

        var typeOrder = NavBundleTemplate.Classes;
        var written = objects.Select(kv => new WrittenObject(kv.Key, Array.IndexOf(typeOrder, kv.Value.Class),
            TypeTreeWriter.WriteObject(t.Tree(kv.Value.Class), kv.Value.Value, t.File.BigEndianData))).ToList();
        var sf = BundleWriter.WriteSerializedFile(t.File, typeOrder.Select(c => t.TypeIndex[c]).ToList(), written);
        return BundleWriter.WriteUnityFs(t.FormatVersion, t.PlayerVersion, t.EngineVersion, CabName(bundleName), sf);
    }

    private static UObject Vector3(UObject template, double x, double y, double z)
    {
        var v = template.Clone();
        v.Set("x", (float)x); v.Set("y", (float)y); v.Set("z", (float)z);
        return v;
    }

    private static UObject GameObject(NavBundleTemplate t, string name, long transform)
    {
        var g = t.GameObject.Clone();
        var comp = ((UObject)g.List("m_Component")[0]!).Clone();
        comp.Set("component", UObject.PPtr(transform));
        g.Set("m_Component", new List<object?> { comp });
        g.Set("m_Layer", 0L);
        g.Set("m_Name", name);
        g.Set("m_Tag", 0L);
        g.Set("m_IsActive", true);
        return g;
    }

    private static UObject Transform(NavBundleTemplate t, long gameObject, (float X, float Y, float Z) local, long father, IEnumerable<long> children)
    {
        var tr = t.Transform.Clone();
        tr.Set("m_GameObject", UObject.PPtr(gameObject));
        var rot = tr.Obj("m_LocalRotation").Clone();
        rot.Set("x", 0f); rot.Set("y", 0f); rot.Set("z", 0f); rot.Set("w", 1f);
        tr.Set("m_LocalRotation", rot);
        tr.Set("m_LocalPosition", Vector3(tr.Obj("m_LocalPosition"), local.X, local.Y, local.Z));
        tr.Set("m_LocalScale", Vector3(tr.Obj("m_LocalScale"), 1, 1, 1));
        tr.Set("m_Children", children.Select(c => (object?)UObject.PPtr(c)).ToList());
        tr.Set("m_Father", UObject.PPtr(father));
        return tr;
    }

    private static UObject NavMesh(NavBundleTemplate t, NavMeshBundleAsset a)
    {
        var n = t.NavMeshData.Clone();
        n.Set("m_Name", a.Name);
        var tileTemplate = (UObject)n.List("m_NavMeshTiles")[0]!;
        var tiles = new List<object?>();
        foreach (var blob in a.Tiles)
        {
            var tile = tileTemplate.Clone();
            tile.Set("m_MeshData", blob.ToArray());
            var hash = tile.Obj("m_Hash");
            foreach (var f in hash.Fields.Select(f => f.Key).ToList()) hash.Set(f, 0L);
            tiles.Add(tile);
        }
        n.Set("m_NavMeshTiles", tiles);
        n.Set("m_Heightmaps", new List<object?>());
        n.Set("m_HeightMeshes", new List<object?>());
        n.Set("m_OffMeshLinks", new List<object?>());
        var sb = n.Obj("m_SourceBounds").Clone();
        var (cx, cy, cz, ex, ey, ez) = a.Bounds.CenterExtent;
        sb.Set("m_Center", Vector3(sb.Obj("m_Center"), cx, cy, cz));
        sb.Set("m_Extent", Vector3(sb.Obj("m_Extent"), ex, ey, ez));
        n.Set("m_SourceBounds", sb);
        return n;
    }

    private static UObject AssetInfo(UObject template, int index, int size, long pathId)
    {
        var a = template.Clone();
        a.Set("preloadIndex", (long)index);
        a.Set("preloadSize", (long)size);
        a.Set("asset", UObject.PPtr(pathId));
        return a;
    }

    private static UObject AssetBundle(NavBundleTemplate t, string bundleName, List<(string Key, long Main, int PreloadIndex, int PreloadSize)> container, List<long> preload)
    {
        var ab = t.AssetBundle.Clone();
        var name = bundleName + ".bundle";
        ab.Set("m_Name", name);
        ab.Set("m_AssetBundleName", name);
        ab.Set("m_PreloadTable", preload.Select(p => (object?)UObject.PPtr(p)).ToList());
        var infoTemplate = ab.Obj("m_MainAsset");
        var pairs = new List<object?>();
        foreach (var c in container.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var pair = new UObject();
            pair.Add("first", c.Key);
            pair.Add("second", AssetInfo(infoTemplate, c.PreloadIndex, c.PreloadSize, c.Main));
            pairs.Add(pair);
        }
        ab.Set("m_Container", pairs);
        ab.Set("m_MainAsset", AssetInfo(infoTemplate, 0, 0, 0));
        ab.Set("m_Dependencies", new List<object?>());
        ab.Set("m_IsStreamedSceneAssetBundle", false);
        if (ab.Has("m_SceneHashes")) ab.Set("m_SceneHashes", new List<object?>());
        return ab;
    }
}
