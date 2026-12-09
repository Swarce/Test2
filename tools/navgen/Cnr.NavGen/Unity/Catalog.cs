using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cnr.NavGen.Unity;

/// <summary>One catalog entry (ContentCatalogData m_EntryDataString row).</summary>
public readonly record struct CatalogEntry(int InternalId, int Provider, int DependencyKey, int DependencyHash, int ExtraData, int PrimaryKey, int ResourceType);

/// <summary>An asset to append: its address (primary key), its internal id inside the bundle (the m_Container key) and
/// its resource type class name.</summary>
public sealed record CatalogAsset(string Address, string InternalId, string ResourceType);

public sealed record CatalogAppendResult(int BundleEntry, int DependencyKeyBucket, int DependencyHash, IReadOnlyList<(string Address, bool Replaced)> Assets);

/// <summary>Addressables 1.22 JSON catalog (ContentCatalogData; design §5.2). The four base64 blobs are decoded into
/// keys, buckets, entries and extra data; writing splices only those four string values and the tail of
/// m_InternalIds into the original bytes, so everything else stays byte-identical (a no-op round trip is exact).
/// <para>Blobs: m_KeyDataString = i32 count + objects (type byte + payload: 0 ascii i32-len, 1 UTF-16 i32-len, 2 u16,
/// 3 u32, 4 i32, 5 Hash128 u8-len, 6 type u8-len, 7 JsonObject); m_BucketDataString = i32 count + {i32 key offset,
/// i32 n, i32[n] entries}; m_EntryDataString = i32 count + 7 × i32 per entry; m_ExtraDataString = objects.</para>
/// <para>A key must never appear twice (ResourceLocationMap.Add is a Dictionary.Add, 0x6C060CC): appending refuses an
/// existing key unless it is explicitly re-pointed.</para></summary>
public sealed class ContentCatalog
{
    public const string RuntimePathPrefix = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/Android/";
    public const string AssetBundleProvider = "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider";
    public const string BundledAssetProvider = "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
    public const string BundleResourceType = "UnityEngine.ResourceManagement.ResourceProviders.IAssetBundleResource";
    public const string RequestOptionsClass = "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions";

    private static readonly string[] Blobs = ["m_KeyDataString", "m_BucketDataString", "m_EntryDataString", "m_ExtraDataString"];

    /// <summary>AssetBundleRequestOptions fields, in the order the stock catalog writes them.</summary>
    private static readonly string[] OptionFields =
    [
        "m_Hash", "m_Crc", "m_Timeout", "m_ChunkedTransfer", "m_RedirectLimit", "m_RetryCount", "m_BundleName", "m_AssetLoadMode",
        "m_BundleSize", "m_UseCrcForCachedBundles", "m_UseUWRForLocalBundles", "m_ClearOtherCachedVersionsWhenLoaded",
    ];

    private readonly byte[] _raw;
    private readonly Dictionary<string, (int Start, int End)> _blobRanges = [];
    private int _internalIdsEnd; // position of the closing ']' of m_InternalIds
    private readonly int _originalInternalIds;

    public List<string> InternalIds { get; } = [];
    public List<string> ProviderIds { get; } = [];
    public List<string> ResourceTypes { get; } = [];
    public List<(int KeyOffset, List<int> Entries)> Buckets { get; } = [];
    public List<CatalogEntry> Entries { get; } = [];
    private readonly List<byte> _keyData;
    private readonly List<byte> _extraData;

    public IReadOnlyList<byte> KeyData => _keyData;
    public IReadOnlyList<byte> ExtraData => _extraData;

    private ContentCatalog(byte[] raw, List<byte> keyData, List<byte> extraData, int originalInternalIds)
    {
        _raw = raw;
        _keyData = keyData;
        _extraData = extraData;
        _originalInternalIds = originalInternalIds;
    }

    public static ContentCatalog Parse(byte[] json)
    {
        string? kd = null, bd = null, ed = null, xd = null;
        var ranges = new Dictionary<string, (int, int)>();
        var iids = new List<string>();
        var providers = new List<string>();
        var types = new List<string>();
        var iidEnd = -1;
        var r = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("catalog is not a JSON object");
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            if (r.TokenType != JsonTokenType.PropertyName) throw new InvalidDataException("unexpected token in catalog");
            var name = r.GetString()!;
            if (!r.Read()) throw new InvalidDataException("truncated catalog");
            switch (name)
            {
                case "m_KeyDataString" or "m_BucketDataString" or "m_EntryDataString" or "m_ExtraDataString":
                    {
                        if (r.TokenType != JsonTokenType.String) throw new InvalidDataException($"{name} is not a string");
                        var start = (int)r.TokenStartIndex;
                        var s = r.GetString()!;
                        ranges[name] = (start, (int)r.BytesConsumed);
                        if (name == "m_KeyDataString") kd = s;
                        else if (name == "m_BucketDataString") bd = s;
                        else if (name == "m_EntryDataString") ed = s;
                        else xd = s;
                        break;
                    }
                case "m_InternalIds":
                    if (r.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("m_InternalIds is not an array");
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        if (r.TokenType != JsonTokenType.String) throw new InvalidDataException("m_InternalIds holds a non-string");
                        iids.Add(r.GetString()!);
                    }
                    iidEnd = (int)r.TokenStartIndex;
                    break;
                case "m_ProviderIds":
                    if (r.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("m_ProviderIds is not an array");
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray) providers.Add(r.GetString() ?? "");
                    break;
                case "m_resourceTypes":
                    {
                        using var doc = JsonDocument.ParseValue(ref r);
                        foreach (var t in doc.RootElement.EnumerateArray())
                            types.Add(t.TryGetProperty("m_ClassName", out var cn) ? cn.GetString() ?? "" : "");
                        break;
                    }
                default:
                    r.Skip();
                    break;
            }
        }
        if (kd is null || bd is null || ed is null || xd is null || iidEnd < 0) throw new InvalidDataException("catalog lacks a ContentCatalogData field");
        var c = new ContentCatalog(json, [.. Convert.FromBase64String(kd)], [.. Convert.FromBase64String(xd)], iids.Count);
        foreach (var (k, v) in ranges) c._blobRanges[k] = v;
        c._internalIdsEnd = iidEnd;
        c.InternalIds.AddRange(iids);
        c.ProviderIds.AddRange(providers);
        c.ResourceTypes.AddRange(types);

        var b = Convert.FromBase64String(bd);
        var n = I32(b, 0);
        var o = 4;
        for (var i = 0; i < n; i++)
        {
            var off = I32(b, o); var cnt = I32(b, o + 4); o += 8;
            if (cnt < 0 || o + 4L * cnt > b.Length) throw new InvalidDataException("bad bucket");
            var list = new List<int>(cnt);
            for (var k = 0; k < cnt; k++, o += 4) list.Add(I32(b, o));
            c.Buckets.Add((off, list));
        }
        if (o != b.Length) throw new InvalidDataException("trailing bucket data");
        var e = Convert.FromBase64String(ed);
        n = I32(e, 0);
        if (4 + 28L * n != e.Length) throw new InvalidDataException("bad entry data size");
        for (var i = 0; i < n; i++)
        {
            var p = 4 + 28 * i;
            c.Entries.Add(new CatalogEntry(I32(e, p), I32(e, p + 4), I32(e, p + 8), I32(e, p + 12), I32(e, p + 16), I32(e, p + 20), I32(e, p + 24)));
        }
        if (c.Buckets.Count != I32([.. c._keyData], 0)) throw new InvalidDataException("key count differs from bucket count");
        return c;
    }

    private static int I32(byte[] b, int o) => o + 4 <= b.Length ? BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o)) : throw new InvalidDataException("catalog blob truncated");

    /// <summary>Decodes a serialized object (key or extra data) at <paramref name="offset"/>: string (ascii/UTF-16,
    /// also Hash128/type names), int (u16/u32/i32), or (assembly, class, json) for a JsonObject.</summary>
    public static object ReadObject(IReadOnlyList<byte> d, int offset, out int next)
    {
        int I(int o) => d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24;
        string Bytes(int o, int len, Encoding enc)
        {
            if (len < 0 || o + len > d.Count) throw new InvalidDataException("catalog object out of range");
            var a = new byte[len];
            for (var i = 0; i < len; i++) a[i] = d[o + i];
            return enc.GetString(a);
        }
        if (offset < 0 || offset >= d.Count) throw new InvalidDataException("catalog object offset out of range");
        var t = d[offset];
        var p = offset + 1;
        switch (t)
        {
            case 0: { var l = I(p); next = p + 4 + l; return Bytes(p + 4, l, Encoding.ASCII); }
            case 1: { var l = I(p); next = p + 4 + l; return Bytes(p + 4, l, Encoding.Unicode); }
            case 2: next = p + 2; return d[p] | d[p + 1] << 8;
            case 3: case 4: next = p + 4; return I(p);
            case 5: case 6: { var l = d[p]; next = p + 1 + l; return Bytes(p + 1, l, Encoding.ASCII); }
            case 7:
                {
                    var la = d[p]; var asm = Bytes(p + 1, la, Encoding.ASCII); p += 1 + la;
                    var lc = d[p]; var cls = Bytes(p + 1, lc, Encoding.ASCII); p += 1 + lc;
                    var lj = I(p); var js = Bytes(p + 4, lj, Encoding.Unicode);
                    next = p + 4 + lj;
                    return (asm, cls, js);
                }
            default: throw new InvalidDataException($"unknown catalog object type {t}");
        }
    }

    public object Key(int bucket) => ReadObject(_keyData, Buckets[bucket].KeyOffset, out _);

    public (string Assembly, string Class, string Json)? Extra(int offset) =>
        offset < 0 ? null : ReadObject(_extraData, offset, out _) is (string a, string c, string j) ? (a, c, j) : throw new InvalidDataException("extra data is not a JsonObject");

    /// <summary>Key identity as the locator's dictionary sees it: strings and integers are different keys.</summary>
    public static string KeyId(object key) => key switch
    {
        string s => "s:" + s,
        int i => "i:" + i.ToString(CultureInfo.InvariantCulture),
        _ => "o:" + key,
    };

    public Dictionary<string, int> KeyIndex()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < Buckets.Count; i++) d.TryAdd(KeyId(Key(i)), i);
        return d;
    }

    /// <summary>Keys that occur more than once (must be none: Addressables init would throw).</summary>
    public List<string> DuplicateKeys()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dup = new List<string>();
        for (var i = 0; i < Buckets.Count; i++)
            if (!seen.Add(KeyId(Key(i)))) dup.Add(KeyId(Key(i)));
        return dup;
    }

    private int AddKey(string key)
    {
        var b = Encoding.ASCII.GetBytes(key);
        if (Encoding.ASCII.GetString(b) != key) throw new ArgumentException($"key {key} is not ASCII");
        var off = _keyData.Count;
        _keyData.Add(0);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, b.Length);
        _keyData.AddRange(len.ToArray());
        _keyData.AddRange(b);
        Buckets.Add((off, []));
        return Buckets.Count - 1;
    }

    private int AddInternalId(string id)
    {
        if (id.Any(ch => ch is '"' or '\\' || ch < 0x20 || ch > 0x7e)) throw new ArgumentException($"internal id {id} needs JSON escaping");
        InternalIds.Add(id);
        return InternalIds.Count - 1;
    }

    private int Index(List<string> list, string name, string what)
    {
        var i = list.IndexOf(name);
        return i >= 0 ? i : throw new InvalidDataException($"catalog has no {what} {name}");
    }

    /// <summary>The request options JSON of an existing bundle location, used as the template for the new one.</summary>
    private (string Assembly, string Class, JsonElement Options) OptionsTemplate()
    {
        foreach (var e in Entries)
        {
            if (e.ExtraData < 0 || ProviderIds[e.Provider] != AssetBundleProvider) continue;
            var x = Extra(e.ExtraData)!.Value;
            if (x.Class != RequestOptionsClass) continue;
            using var doc = JsonDocument.Parse(x.Json);
            var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
            if (!names.SequenceEqual(OptionFields))
                throw new InvalidDataException($"AssetBundleRequestOptions fields differ from the expected set: {string.Join(",", names)}");
            return (x.Assembly, x.Class, doc.RootElement.Clone());
        }
        throw new InvalidDataException("catalog has no AssetBundleRequestOptions to copy");
    }

    /// <summary>The request options of a bundle: m_Hash = m_BundleName = <paramref name="bundleHash"/>, m_Crc 0,
    /// m_BundleSize = file size, the other fields copied from <paramref name="template"/>.</summary>
    public static string RequestOptionsJson(JsonElement template, string bundleHash, long bundleSize)
    {
        static string B(JsonElement e) => e.ValueKind switch { JsonValueKind.True => "true", JsonValueKind.False => "false", _ => throw new InvalidDataException("expected a bool") };
        static string N(JsonElement e) => e.GetInt64().ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append("{\"m_Hash\":\"").Append(bundleHash).Append('"');
        sb.Append(",\"m_Crc\":0");
        sb.Append(",\"m_Timeout\":").Append(N(template.GetProperty("m_Timeout")));
        sb.Append(",\"m_ChunkedTransfer\":").Append(B(template.GetProperty("m_ChunkedTransfer")));
        sb.Append(",\"m_RedirectLimit\":").Append(N(template.GetProperty("m_RedirectLimit")));
        sb.Append(",\"m_RetryCount\":").Append(N(template.GetProperty("m_RetryCount")));
        sb.Append(",\"m_BundleName\":\"").Append(bundleHash).Append('"');
        sb.Append(",\"m_AssetLoadMode\":").Append(N(template.GetProperty("m_AssetLoadMode")));
        sb.Append(",\"m_BundleSize\":").Append(bundleSize.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"m_UseCrcForCachedBundles\":").Append(B(template.GetProperty("m_UseCrcForCachedBundles")));
        sb.Append(",\"m_UseUWRForLocalBundles\":").Append(B(template.GetProperty("m_UseUWRForLocalBundles")));
        sb.Append(",\"m_ClearOtherCachedVersionsWhenLoaded\":").Append(B(template.GetProperty("m_ClearOtherCachedVersionsWhenLoaded")));
        return sb.Append('}').ToString();
    }

    /// <summary>A dependency key / hash for a bundle file name: an int32 from md5(name), moved on until neither the
    /// key (as ascii or int) nor the hash is in use.</summary>
    private int PickDependencyHash(string fileName, Dictionary<string, int> keys)
    {
        var used = Entries.Select(e => e.DependencyHash).ToHashSet();
        var seed = MD5.HashData(Encoding.UTF8.GetBytes(fileName));
        for (var i = 0; i < 1000; i++)
        {
            var v = BinaryPrimitives.ReadInt32LittleEndian(seed);
            if (v != 0 && v != -1 && !used.Contains(v) && !keys.ContainsKey("s:" + v.ToString(CultureInfo.InvariantCulture))
                && !keys.ContainsKey("i:" + v.ToString(CultureInfo.InvariantCulture))) return v;
            seed = MD5.HashData(seed);
        }
        throw new InvalidDataException("no free dependency hash");
    }

    /// <summary>Appends one bundle location and its assets (design §5.2). An asset whose address already exists is
    /// re-pointed to the new entry only when it is in <paramref name="repoint"/>; any other existing key is refused.</summary>
    public CatalogAppendResult AppendBundle(string fileName, string bundleHash, long bundleSize, IReadOnlyList<CatalogAsset> assets,
        IReadOnlySet<string>? repoint = null)
    {
        var keys = KeyIndex();
        if (keys.ContainsKey("s:" + fileName)) throw new InvalidDataException($"bundle {fileName} is already in the catalog");
        foreach (var a in assets)
            if (keys.ContainsKey("s:" + a.Address) && repoint?.Contains(a.Address) != true)
                throw new InvalidDataException($"address {a.Address} is already in the catalog");
        if (assets.Select(a => a.Address).Distinct(StringComparer.Ordinal).Count() != assets.Count) throw new ArgumentException("duplicate address");
        var (asm, cls, opts) = OptionsTemplate();
        var depHash = PickDependencyHash(fileName, keys);

        var json = RequestOptionsJson(opts, bundleHash, bundleSize);
        var xoff = _extraData.Count;
        var ab = Encoding.ASCII.GetBytes(asm);
        var cb = Encoding.ASCII.GetBytes(cls);
        var jb = Encoding.Unicode.GetBytes(json);
        if (ab.Length > 255 || cb.Length > 255) throw new InvalidDataException("type name too long");
        _extraData.Add(7);
        _extraData.Add((byte)ab.Length); _extraData.AddRange(ab);
        _extraData.Add((byte)cb.Length); _extraData.AddRange(cb);
        var lj = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lj, jb.Length);
        _extraData.AddRange(lj); _extraData.AddRange(jb);

        var fileKey = AddKey(fileName);
        var bundleEntry = Entries.Count;
        Entries.Add(new CatalogEntry(AddInternalId(RuntimePathPrefix + fileName), Index(ProviderIds, AssetBundleProvider, "provider"), -1, 0, xoff,
            fileKey, Index(ResourceTypes, BundleResourceType, "resource type")));
        Buckets[fileKey].Entries.Add(bundleEntry);
        var depKey = AddKey(depHash.ToString(CultureInfo.InvariantCulture));
        Buckets[depKey].Entries.Add(bundleEntry);
        var bundled = Index(ProviderIds, BundledAssetProvider, "provider");
        var report = new List<(string, bool)>();
        foreach (var a in assets)
        {
            var replaced = keys.TryGetValue("s:" + a.Address, out var k);
            if (!replaced) k = AddKey(a.Address);
            var e = Entries.Count;
            Entries.Add(new CatalogEntry(AddInternalId(a.InternalId), bundled, depKey, depHash, -1, k, Index(ResourceTypes, a.ResourceType, "resource type")));
            Buckets[k].Entries.Clear();
            Buckets[k].Entries.Add(e);
            report.Add((a.Address, replaced));
        }
        return new CatalogAppendResult(bundleEntry, depKey, depHash, report);
    }

    /// <summary>The catalog bytes: the original JSON with the four blobs and the m_InternalIds tail spliced in.</summary>
    public byte[] Write()
    {
        var kd = _keyData.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(kd, Buckets.Count);
        var bd = new List<byte>();
        void W(List<byte> l, int v) { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(s, v); l.AddRange(s.ToArray()); }
        W(bd, Buckets.Count);
        foreach (var (off, ents) in Buckets)
        {
            W(bd, off); W(bd, ents.Count);
            foreach (var e in ents) W(bd, e);
        }
        var ed = new List<byte>();
        W(ed, Entries.Count);
        foreach (var e in Entries)
        {
            W(ed, e.InternalId); W(ed, e.Provider); W(ed, e.DependencyKey); W(ed, e.DependencyHash); W(ed, e.ExtraData); W(ed, e.PrimaryKey); W(ed, e.ResourceType);
        }
        var values = new Dictionary<string, string>
        {
            ["m_KeyDataString"] = Convert.ToBase64String(kd),
            ["m_BucketDataString"] = Convert.ToBase64String(bd.ToArray()),
            ["m_EntryDataString"] = Convert.ToBase64String(ed.ToArray()),
            ["m_ExtraDataString"] = Convert.ToBase64String(_extraData.ToArray()),
        };
        var splices = Blobs.Select(b => (Start: _blobRanges[b].Start, End: _blobRanges[b].End, Text: "\"" + values[b] + "\"")).ToList();
        if (InternalIds.Count > _originalInternalIds)
        {
            var sb = new StringBuilder();
            for (var i = _originalInternalIds; i < InternalIds.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(InternalIds[i]).Append('"');
            }
            splices.Add((_internalIdsEnd, _internalIdsEnd, sb.ToString()));
        }
        var ms = new MemoryStream(_raw.Length + 1024);
        var pos = 0;
        foreach (var (start, end, text) in splices.OrderBy(s => s.Start))
        {
            if (start < pos) throw new InvalidOperationException("overlapping catalog splices");
            ms.Write(_raw, pos, start - pos);
            ms.Write(Encoding.UTF8.GetBytes(text));
            pos = end;
        }
        ms.Write(_raw, pos, _raw.Length - pos);
        return ms.ToArray();
    }
}
