using System.Globalization;
using System.Text.Json;
using Cnr.NavGen.Nav;
using Cnr.NavGen.Unity;

namespace Cnr.NavGen;

/// <summary>Re-read checks of the generated bundle and the patched catalog (design §5.3 "refuses rather than guesses",
/// §9.1.8). Each check appends a message to the error list; nothing throws for a content problem.</summary>
public static class NavAssetCheck
{
    /// <summary>Checks the bundle; returns its container (key → class id) for the catalog check.</summary>
    public static Dictionary<string, int> Bundle(byte[] bundle, string fileName, IReadOnlyCollection<int> delivered, List<string> errors)
    {
        var container = new Dictionary<string, int>(StringComparer.Ordinal);
        UnityFs fs;
        SerializedFile sf;
        try
        {
            fs = UnityFs.Read(bundle);
            if (fs.Flags != UnityFs.FlagBlocksAndDirectoryCombined) errors.Add($"bundle flags 0x{fs.Flags:x}, expected 0x40 (uncompressed)");
            if (fs.Nodes.Count != 1 || !fs.Nodes[0].IsSerializedFile) { errors.Add("bundle must hold exactly one SerializedFile"); return container; }
            sf = SerializedFile.Read(fs.Nodes[0].Data, fs.Nodes[0].Path, fs);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            errors.Add("bundle does not parse: " + e.Message);
            return container;
        }
        var hash = fileName.StartsWith(NavAssetBuilder.BundlePrefix, StringComparison.Ordinal) && fileName.EndsWith(".bundle", StringComparison.Ordinal)
            ? fileName[NavAssetBuilder.BundlePrefix.Length..^".bundle".Length] : null;
        if (hash is null) errors.Add($"unexpected bundle file name {fileName}");
        else if (fs.Nodes[0].Path != NavBundle.CabName(hash)) errors.Add($"CAB name {fs.Nodes[0].Path} != {NavBundle.CabName(hash)}");
        if (!sf.Types.Select(t => t.ClassId).SequenceEqual(NavBundleTemplate.Classes)) errors.Add("type list is not [Transform, GameObject, NavMeshData, AssetBundle]");
        if (sf.Externals.Count != 0 || sf.ScriptTypes.Count != 0 || sf.RefTypes.Count != 0) errors.Add("bundle has externals, script types or reference types");
        if (!sf.EnableTypeTree) errors.Add("bundle has no type trees");
        var objs = sf.Objects;
        for (var i = 1; i < objs.Count; i++)
            if (objs[i].PathId <= objs[i - 1].PathId) { errors.Add("object table not sorted by signed path id / not unique"); break; }
        if (objs.Any(o => o.ByteStart % 8 != 0)) errors.Add("object data not 8-byte aligned");
        var end = objs.Count == 0 ? 0 : objs.Max(o => o.ByteStart + o.ByteSize);
        if (sf.FileSize != sf.DataOffset + end || sf.FileSize != sf.Data.Length) errors.Add("SerializedFile size is not the end of the object data");
        var values = new Dictionary<long, (int Class, UObject Value)>();
        foreach (var o in objs)
        {
            try { values[o.PathId] = (o.ClassId, sf.ReadObject(o)); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException) { errors.Add($"object {o.PathId} does not re-read: {e.Message}"); }
        }
        if (!values.TryGetValue(NavBundle.AssetBundlePathId, out var abv) || abv.Class != SerializedFile.ClassAssetBundle)
        {
            errors.Add("no AssetBundle at path id 1");
            return container;
        }
        var ab = abv.Value;
        if (hash is not null && (ab.Str("m_Name") != hash + ".bundle" || ab.Str("m_AssetBundleName") != hash + ".bundle")) errors.Add("AssetBundle name mismatch");
        if (ab.List("m_Dependencies").Count != 0) errors.Add("AssetBundle has dependencies");
        var preload = ab.Objs("m_PreloadTable").Select(p => p.I("m_PathID")).ToList();
        if (preload.Any(p => !values.ContainsKey(p))) errors.Add("preload table names a missing object");
        var keys = new List<string>();
        foreach (var pair in ab.Objs("m_Container"))
        {
            var key = pair.Str("first");
            keys.Add(key);
            var info = pair.Obj("second");
            long idx = info.I("preloadIndex"), size = info.I("preloadSize"), pid = info.Obj("asset").I("m_PathID");
            if (idx < 0 || size < 1 || idx + size > preload.Count) { errors.Add($"{key}: preload range out of the table"); continue; }
            if (!values.TryGetValue(pid, out var v)) { errors.Add($"{key}: asset object missing"); continue; }
            container[key] = v.Class;
            if (preload[(int)idx] != pid) errors.Add($"{key}: preload range does not start with the asset");
            CheckAsset(key, pid, v, values, preload.GetRange((int)idx, (int)size), errors);
        }
        if (!keys.SequenceEqual(keys.Order(StringComparer.Ordinal)) || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
            errors.Add("m_Container keys are not unique and ordinally sorted");
        var want = delivered.SelectMany(id => NavAssetBuilder.Keys(id).Select(k => k.Key)).ToHashSet(StringComparer.Ordinal);
        if (!want.SetEquals(keys)) errors.Add($"container keys differ from the delivered maps ({keys.Count} vs {want.Count})");
        return container;
    }

    private static void CheckAsset(string key, long pid, (int Class, UObject Value) v, Dictionary<long, (int Class, UObject Value)> values, List<long> members,
        List<string> errors)
    {
        if (key.Length < 3 || key[0] != 'n' || !int.TryParse(key[1..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            errors.Add($"unexpected container key {key}");
            return;
        }
        var kind = key[^1];
        var s = id.ToString(CultureInfo.InvariantCulture);
        if (kind == 'm')
        {
            if (v.Class != SerializedFile.ClassNavMeshData) { errors.Add($"{key}: not a NavMeshData"); return; }
            var n = NavMeshDataAsset.From(pid, v.Value);
            if (n.Name != s) errors.Add($"{key}: m_Name {n.Name}");
            if (n.Tiles.Count == 0) errors.Add($"{key}: no tiles");
            if (n.TileHashes.Any(h => h.Any(b => b != 0))) errors.Add($"{key}: non-zero tile hash");
            if (n.SourceBounds is null) errors.Add($"{key}: source bounds are not whole cells");
            foreach (var f in new[] { "m_Heightmaps", "m_HeightMeshes", "m_OffMeshLinks" })
                if (v.Value[f] is List<object?> { Count: > 0 } or byte[] { Length: > 0 }) errors.Add($"{key}: {f} not empty");
            try
            {
                var tiles = n.Tiles.Select(b => Vand.Decode(b)).ToList();
                foreach (var t in tiles) errors.AddRange(VandValidate.Validate(t).Take(3).Select(e => $"{key}: {e}"));
                errors.AddRange(VandValidate.ValidateSet(tiles).Take(3).Select(e => $"{key}: {e}"));
            }
            catch (InvalidDataException e) { errors.Add($"{key}: tile does not decode: {e.Message}"); }
            if (members.Count != 1) errors.Add($"{key}: preload size {members.Count}");
            return;
        }
        if (v.Class != SerializedFile.ClassGameObject) { errors.Add($"{key}: not a GameObject"); return; }
        var rootName = kind switch { 'p' => "NavPoints", 'b' => $"BlueNavInstruction_{s}", 'r' => $"RedNavInstruction_{s}", _ => null };
        if (rootName is null) { errors.Add($"unexpected container key {key}"); return; }
        var go = v.Value;
        if (go.Str("m_Name") != rootName) errors.Add($"{key}: root name {go.Str("m_Name")}");
        var comps = go.Objs("m_Component").ToList();
        if (comps.Count != 1) { errors.Add($"{key}: root has {comps.Count} components"); return; }
        var trId = comps[0].Obj("component").I("m_PathID");
        if (!values.TryGetValue(trId, out var tr) || tr.Class != SerializedFile.ClassTransform) { errors.Add($"{key}: root transform missing"); return; }
        if (tr.Value.Obj("m_Father").I("m_PathID") != 0 || tr.Value.Obj("m_GameObject").I("m_PathID") != pid) errors.Add($"{key}: root transform links");
        var kids = tr.Value.Objs("m_Children").Select(c => c.I("m_PathID")).ToList();
        if (kind == 'p' && (kids.Count < 1 || kids.Count > 192)) errors.Add($"{key}: {kids.Count} NavPoints (1..192 expected)");
        if (kind != 'p' && kids.Count != 0) errors.Add($"{key}: instruction prefab has children");
        var expectMembers = new HashSet<long> { pid, trId };
        foreach (var k in kids)
        {
            if (!values.TryGetValue(k, out var kt) || kt.Class != SerializedFile.ClassTransform) { errors.Add($"{key}: child transform missing"); continue; }
            var kgo = kt.Value.Obj("m_GameObject").I("m_PathID");
            if (kt.Value.Obj("m_Father").I("m_PathID") != trId) errors.Add($"{key}: child father link");
            if (kt.Value.Objs("m_Children").Any()) errors.Add($"{key}: NavPoint has children");
            if (!values.TryGetValue(kgo, out var kg) || kg.Class != SerializedFile.ClassGameObject) { errors.Add($"{key}: child GameObject missing"); continue; }
            var kc = kg.Value.Objs("m_Component").Select(c => c.Obj("component").I("m_PathID")).ToList();
            if (kc.Count != 1 || kc[0] != k) errors.Add($"{key}: child GameObject components");
            if (!kg.Value.Str("m_Name").StartsWith("NavPoint", StringComparison.Ordinal)) errors.Add($"{key}: child name {kg.Value.Str("m_Name")}");
            expectMembers.Add(k); expectMembers.Add(kgo);
        }
        if (!expectMembers.SetEquals(members) || members.Count != expectMembers.Count) errors.Add($"{key}: preload table is not exactly the prefab's objects");
    }

    /// <summary>Checks the patched catalog against the stock one: old data unchanged (except the deliberately re-pointed
    /// keys of delivered stock maps), keys unique, the new bundle location and dependency key, and every new asset
    /// resolving to a container key of the right class.</summary>
    public static void Catalog(byte[] patched, byte[] stock, string fileName, long bundleSize, IReadOnlyCollection<int> delivered,
        IReadOnlyDictionary<string, int> container, List<string> errors)
    {
        ContentCatalog a, b;
        try
        {
            a = ContentCatalog.Parse(stock);
            b = ContentCatalog.Parse(patched);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or FormatException)
        {
            errors.Add("catalog does not decode: " + e.Message);
            return;
        }
        var addresses = delivered.SelectMany(NavAssetBuilder.Keys).ToDictionary(k => k.Address, k => k, StringComparer.Ordinal);
        var stockKeys = a.KeyIndex();
        var repointed = addresses.Keys.Where(k => stockKeys.ContainsKey("s:" + k)).Select(k => stockKeys["s:" + k]).ToHashSet();
        if (!b.InternalIds.Take(a.InternalIds.Count).SequenceEqual(a.InternalIds)) errors.Add("old internal ids changed");
        if (!b.ProviderIds.SequenceEqual(a.ProviderIds) || !b.ResourceTypes.SequenceEqual(a.ResourceTypes)) errors.Add("providers or resource types changed");
        if (b.Entries.Count < a.Entries.Count || !b.Entries.Take(a.Entries.Count).SequenceEqual(a.Entries)) errors.Add("old entries changed");
        if (!b.KeyData.Skip(4).Take(a.KeyData.Count - 4).SequenceEqual(a.KeyData.Skip(4))) errors.Add("old key data changed");
        if (!b.ExtraData.Take(a.ExtraData.Count).SequenceEqual(a.ExtraData)) errors.Add("old extra data changed");
        if (b.Buckets.Count < a.Buckets.Count) { errors.Add("buckets lost"); return; }
        for (var i = 0; i < a.Buckets.Count; i++)
        {
            if (b.Buckets[i].KeyOffset != a.Buckets[i].KeyOffset) { errors.Add($"bucket {i} key moved"); break; }
            if (!repointed.Contains(i) && !b.Buckets[i].Entries.SequenceEqual(a.Buckets[i].Entries)) { errors.Add($"bucket {i} ({a.Key(i)}) changed"); break; }
        }
        var dups = b.DuplicateKeys();
        if (dups.Count > 0) errors.Add($"duplicate catalog keys: {string.Join(", ", dups.Take(3))}");
        var newEntries = b.Entries.Count - a.Entries.Count;
        if (newEntries != 1 + 4 * delivered.Count) errors.Add($"{newEntries} new entries, expected {1 + 4 * delivered.Count}");
        if (newEntries < 1) return;

        var keys = b.KeyIndex();
        var be = a.Entries.Count;
        var bundleEntry = b.Entries[be];
        if (b.InternalIds[bundleEntry.InternalId] != ContentCatalog.RuntimePathPrefix + fileName) errors.Add("bundle internal id");
        if (b.ProviderIds[bundleEntry.Provider] != ContentCatalog.AssetBundleProvider) errors.Add("bundle provider");
        if (!keys.TryGetValue("s:" + fileName, out var fk) || bundleEntry.PrimaryKey != fk || !b.Buckets[fk].Entries.SequenceEqual([be])) errors.Add("bundle key");
        try
        {
            var x = b.Extra(bundleEntry.ExtraData) ?? throw new InvalidDataException("no request options");
            using var opts = JsonDocument.Parse(x.Json);
            var hash = fileName[NavAssetBuilder.BundlePrefix.Length..^".bundle".Length];
            if (opts.RootElement.GetProperty("m_BundleSize").GetInt64() != bundleSize) errors.Add("m_BundleSize != bundle size");
            if (opts.RootElement.GetProperty("m_Crc").GetInt64() != 0) errors.Add("m_Crc != 0");
            if (opts.RootElement.GetProperty("m_Hash").GetString() != hash || opts.RootElement.GetProperty("m_BundleName").GetString() != hash) errors.Add("m_Hash/m_BundleName");
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add("request options: " + e.Message); }
        var stockHashes = a.Entries.Select(e => e.DependencyHash).ToHashSet();
        for (var i = be + 1; i < b.Entries.Count; i++)
        {
            var e = b.Entries[i];
            if (b.ProviderIds[e.Provider] != ContentCatalog.BundledAssetProvider) { errors.Add($"entry {i}: provider"); continue; }
            if (stockHashes.Contains(e.DependencyHash)) errors.Add($"entry {i}: dependency hash {e.DependencyHash} is used by a stock entry");
            if (e.DependencyKey < 0 || !b.Buckets[e.DependencyKey].Entries.SequenceEqual([be]) || b.Key(e.DependencyKey) is not string dk
                || dk != e.DependencyHash.ToString(CultureInfo.InvariantCulture)) errors.Add($"entry {i}: dependency key");
            var iid = b.InternalIds[e.InternalId];
            if (b.Key(e.PrimaryKey) is not string addr || !addresses.TryGetValue(addr, out var want)) { errors.Add($"entry {i}: unexpected address"); continue; }
            if (iid != want.Key || !container.TryGetValue(iid, out var cls)) errors.Add($"entry {i}: internal id {iid} is not the bundle's {want.Key}");
            else if (cls != (want.Type == NavAssetBuilder.NavMeshType ? SerializedFile.ClassNavMeshData : SerializedFile.ClassGameObject)) errors.Add($"entry {i}: class");
            if (b.ResourceTypes[e.ResourceType] != want.Type) errors.Add($"entry {i}: resource type");
        }
        foreach (var (addr, _) in addresses)
            if (!keys.TryGetValue("s:" + addr, out var k) || b.Buckets[k].Entries.Count != 1 || b.Buckets[k].Entries[0] <= be) errors.Add($"{addr} does not resolve to a new entry");
    }
}
