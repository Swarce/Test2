using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The <c>/api bytes-storage/*</c> service (package riovox.protocol.bytes_storage.client; online-full.md §3.9, onl_ugc §6). Two
/// uses: the skin editor's colour palette (keyed content, key "palette": CreateContent / ModifyContent / DeleteContent;
/// the client saves a swatch locally only after APIResponse 1 AND error_code Success 1, and dereferences the detail, so
/// a success always carries a ContentDetail, verifier corr. 9) and the homeland layout files (path content: PutContent /
/// DelContent, retried every 900 s until Success). The ErrorCode enum here has Success = 1. Contents are stored as
/// received in <see cref="UgcStore"/> (served back by the STORAGE GET routes), hashValue = SHA1-hex of those bytes.
/// Reviews pass at once. Expected; to be confirmed on a device.
/// </summary>
public sealed class BytesStorageApi
{
    public const string Pkg = "riovox.protocol.bytes_storage.client.";

    /// <summary>bytes_storage ErrorCode: Success 1, NoSuchKey 2, NoSuchIndex 3, OutOfLimit 4, InvalidPath 5, NoSuchPath 6.</summary>
    public const int Success = 1, NoSuchKey = 2, NoSuchIndex = 3, OutOfLimit = 4, InvalidPath = 5, NoSuchPath = 6;
    /// <summary>CheckState.Passed.</summary>
    public const int CheckPassed = 2;
    /// <summary>Bounds: contents per key, path contents per account, key and path lengths.</summary>
    public const int MaxPerKey = 500, MaxPaths = 500, MaxKeyLength = 64, MaxPathLength = 512;
    /// <summary>Most distinct keys per account (the client uses a couple, e.g. the palette): a client cycling keys must not
    /// grow the save file and the storage tree without bound.</summary>
    public const int MaxKeys = 8;

    private readonly AccountStore _store;
    private readonly OnlineServices _online;
    private readonly UgcStore _blobs;

    public BytesStorageApi(AccountStore store, OnlineServices online, UgcStore blobs)
    {
        _store = store;
        _online = online;
        _blobs = blobs;
    }

    public static BytesStorageApi Register(FrontendService api, AccountStore store, OnlineServices online, UgcStore blobs)
    {
        var h = new BytesStorageApi(store, online, blobs);
        void R(string method, Func<ApiCall, ApiResult> fn) => api.Register(new ApiHandler("bytes-storage", method, fn));
        R("CreateContent", h.CreateContent);
        R("ModifyContent", h.ModifyContent);
        R("DeleteContent", h.DeleteContent);
        R("PutContent", h.PutContent);
        R("DelContent", h.DelContent);
        R("CheckContent", h.CheckContent);
        R("GetCheckResult", h.GetCheckResult);
        return h;
    }

    /// <summary>A key the store accepts (it becomes a directory name).</summary>
    public static bool IsValidKey(string key) => key.Length is > 0 and <= MaxKeyLength && UgcStore.IsSafe(key);

    /// <summary>CreateContentRequest{1 key, 2 content} -&gt; {1 error_code, 2 detail ContentDetail{1 index, 2 createTime,
    /// 3 updateTime, 4 hashValue, 5 fileSize}}: index = the key's counter + 1.</summary>
    public ApiResult CreateContent(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        string key = req?.Str(1) ?? "";
        byte[] content = Bytes(req, 2);
        var acc = Account(c);
        if (acc == null || req == null) return Code(c, "CreateContentResponse", NoSuchKey, req == null ? "malformed request" : "no account");
        if (!IsValidKey(key)) return Code(c, "CreateContentResponse", NoSuchKey, $"key '{key}' refused");
        ulong now = Now;
        uint index = 0;
        UgcBlobMeta? meta = null;
        bool tooManyKeys = false;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var keys = a.Online.Ugc.Keys;
            if (!keys.TryGetValue(key, out var ks))
            {
                if (keys.Count >= MaxKeys) { tooManyKeys = true; return false; }
                keys[key] = ks = new UgcKeyedStore();
            }
            if (ks.Details.Count >= MaxPerKey) return false;
            index = ++ks.Counter;
            ks.Details[index] = meta = Meta(content, now, now);
            return true;
        });
        if (meta == null) return Code(c, "CreateContentResponse", OutOfLimit,
            tooManyKeys ? $"too many keys ({MaxKeys} stored), new key '{key}' refused" : $"key '{key}' holds {MaxPerKey} contents");
        _blobs.Write(UgcStore.KeyedPath(acc.AvatarId, key, index), content);
        return Detail(c, "CreateContentResponse", index, meta, $"'{key}' #{index} created, {content.Length} B");
    }

    /// <summary>ModifyContentRequest{1 key, 2 index, 3 content} -&gt; {1 error_code, 2 detail}; NoSuchIndex when absent.</summary>
    public ApiResult ModifyContent(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        string key = req?.Str(1) ?? "";
        uint index = req?.U32(2) ?? 0;
        byte[] content = Bytes(req, 3);
        var acc = Account(c);
        if (acc == null || req == null || !IsValidKey(key)) return Code(c, "ModifyContentResponse", NoSuchKey, $"key '{key}'");
        ulong now = Now;
        UgcBlobMeta? meta = null;
        Ctx(acc.AccountId).Mutate(a =>
        {
            if (!a.Online.Ugc.Keys.TryGetValue(key, out var ks) || !ks.Details.TryGetValue(index, out var old)) return false;
            ks.Details[index] = meta = Meta(content, old.CreateTime, now);
            return true;
        });
        if (meta == null) return Code(c, "ModifyContentResponse", NoSuchIndex, $"'{key}' #{index} absent");
        _blobs.Write(UgcStore.KeyedPath(acc.AvatarId, key, index), content);
        return Detail(c, "ModifyContentResponse", index, meta, $"'{key}' #{index} modified, {content.Length} B");
    }

    /// <summary>DeleteContentRequest{1 key, 2 index} -&gt; {1 error_code}; deleting an absent index is a success.</summary>
    public ApiResult DeleteContent(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        string key = req?.Str(1) ?? "";
        uint index = req?.U32(2) ?? 0;
        var acc = Account(c);
        if (acc == null || req == null || !IsValidKey(key)) return Code(c, "DeleteContentResponse", NoSuchKey, $"key '{key}'");
        Ctx(acc.AccountId).Mutate(a => a.Online.Ugc.Keys.TryGetValue(key, out var ks) && ks.Details.Remove(index));
        _blobs.Delete(UgcStore.KeyedPath(acc.AvatarId, key, index));
        return Code(c, "DeleteContentResponse", Success, $"'{key}' #{index} deleted");
    }

    /// <summary>PutContentRequest{1 path, 2 content} -&gt; {1 error_code, 2 detail Detail{1 path, 2 createTime, 3 updateTime,
    /// 4 hashValue, 5 fileSize}}.</summary>
    public ApiResult PutContent(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        string path = req?.Str(1) ?? "";
        byte[] content = Bytes(req, 2);
        var acc = Account(c);
        if (acc == null || req == null) return Code(c, "PutContentResponse", InvalidPath, req == null ? "malformed request" : "no account");
        if (path.Length is 0 or > MaxPathLength) return Code(c, "PutContentResponse", InvalidPath, "empty or long path");
        ulong now = Now;
        UgcBlobMeta? meta = null;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var paths = a.Online.Ugc.Paths;
            paths.TryGetValue(path, out var old);
            if (old == null && paths.Count >= MaxPaths) return false;
            paths[path] = meta = Meta(content, old?.CreateTime ?? now, now);
            return true;
        });
        if (meta == null) return Code(c, "PutContentResponse", OutOfLimit, $"{MaxPaths} paths stored");
        _blobs.Write(UgcStore.PathContent(acc.AvatarId, path), content);
        var w = CommonCodec.Ok();
        w.LenField(2, PathDetail(path, meta));
        return Reply(c, "PutContentResponse", w, $"'{path}' stored, {content.Length} B");
    }

    /// <summary>DelContentRequest{1 path} -&gt; {1 error_code Success} (an absent path is a success too: the client only
    /// stops retrying).</summary>
    public ApiResult DelContent(ApiCall c)
    {
        string path = RequestFields.Parse(c.Request)?.Str(1) ?? "";
        var acc = Account(c);
        if (acc == null) return Code(c, "DelContentResponse", NoSuchPath, "no account");
        Ctx(acc.AccountId).Mutate(a => a.Online.Ugc.Paths.Remove(path));
        if (path.Length > 0) _blobs.Delete(UgcStore.PathContent(acc.AvatarId, path));
        return Code(c, "DelContentResponse", Success, $"'{path}' deleted");
    }

    public ApiResult CheckContent(ApiCall c) => Reply(c, "CheckContentResponse", CommonCodec.Ok(), "isSuccess (review passes at once)");

    /// <summary>GetCheckResultRequest -&gt; {1 state Passed 2}.</summary>
    public ApiResult GetCheckResult(ApiCall c) => Code(c, "GetCheckResultResponse", CheckPassed, "Passed");

    // ---- encoders ----------------------------------------------------------------------------------------------------

    private static UgcBlobMeta Meta(byte[] content, ulong created, ulong now)
        => new() { CreateTime = created, UpdateTime = now, Hash = UgcHash.Sha1Hex(content), Size = content.Length };

    public static byte[] ContentDetail(uint index, UgcBlobMeta m)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, index);
        w.OptVarint(2, m.CreateTime);
        w.OptVarint(3, m.UpdateTime);
        w.OptString(4, m.Hash);
        w.OptVarint(5, (ulong)m.Size);
        return w.ToArray();
    }

    public static byte[] PathDetail(string path, UgcBlobMeta m)
    {
        var w = new ProtoWriter();
        w.OptString(1, path);
        w.OptVarint(2, m.CreateTime);
        w.OptVarint(3, m.UpdateTime);
        w.OptString(4, m.Hash);
        w.OptVarint(5, (ulong)m.Size);
        return w.ToArray();
    }

    /// <summary>ContentSummary{1 counter, 2 details map&lt;uint32 index, ContentDetail&gt;} (the keyed summary GET, INFERRED
    /// as a raw proto).</summary>
    public static byte[] ContentSummary(UgcKeyedStore ks)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, ks.Counter);
        foreach (var (index, m) in ks.Details.OrderBy(kv => kv.Key))
        {
            var e = new ProtoWriter();
            e.VarintField(1, index);
            e.LenField(2, ContentDetail(index, m));
            w.LenField(2, e.ToArray());
        }
        return w.ToArray();
    }

    /// <summary>Summary{1 details map&lt;string path, Detail&gt;} (the path summary GET, INFERRED as a raw proto).</summary>
    public static byte[] PathSummary(IReadOnlyDictionary<string, UgcBlobMeta> paths)
    {
        var w = new ProtoWriter();
        foreach (var (path, m) in paths.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var e = new ProtoWriter();
            e.OptString(1, path);
            e.LenField(2, PathDetail(path, m));
            w.LenField(1, e.ToArray());
        }
        return w.ToArray();
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static byte[] Bytes(RequestFields? req, int field) => req?.All(field).LastOrDefault() ?? [];

    private ulong Now => Periods.Unix(_store.Clock.Now);

    private CommonCtx Ctx(ulong accountId) => new(accountId, _store, _store.Clock, _online.Config, _online.Settings);

    private LocalAccount? Account(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        if (a == null || a.Online.SchemaVersion >= OnlineMigration.Current) return a;
        Ctx(a.AccountId).Mutate(_ => false);
        return _store.Get(a.AccountId) ?? a;
    }

    private ApiResult Detail(ApiCall c, string response, uint index, UgcBlobMeta meta, string what)
    {
        var w = CommonCodec.Ok();
        w.LenField(2, ContentDetail(index, meta));
        return Reply(c, response, w, what);
    }

    private static ApiResult Reply(ApiCall c, string response, ProtoWriter w, string what)
    {
        Log.Info("api", $"<- bytes-storage/{c.Method} -> {what}");
        return ApiResult.Ok(Pkg + response, w.ToArray());
    }

    private static ApiResult Code(ApiCall c, string response, int code, string what)
        => Reply(c, response, CommonCodec.Code(code), $"error_code {code}: {what}");
}
