using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Services.Account;
using Cnr.Services.Online.Guild;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The GET side of UGC and bytes-storage (online-full.md §3.9; onl_ugc §1.2, §1.3, §3.2 and verifier corr. 5). The client
/// downloads from the S3 and STORAGE hosts, which the router points at this server; the query (<c>?timestamp=</c>) is
/// already stripped by the HTTP layer. Routes:
/// <list type="bullet">
/// <item><c>/User/{secret}/{avatarId}/{Type}/{index}</c>: the file content as uploaded (the secret, KBE prop 14,
/// may be empty and is ignored);</item>
/// <item><c>/Share/Data|Preview/{Type}/{shareId}</c> and <c>/Shadow/Data/{Type}/{shadowId}</c>: the
/// snapshots (the owner is the id's avatar part, <see cref="UgcRules.ShareId"/>);</item>
/// <item><c>/Show/UserFileUserIcon/{avatarId}</c> and <c>/Show/UserFileGuildIcon/{guildId}</c>: the custom icon the
/// avatar / guild uses (negative icon id), whose MD5 is AvatarInfo.iconMD5 / GuildData.iconMd5;</item>
/// <item>STORAGE: <c>/{key}/summary/{avatarId}</c> (ContentSummary), <c>/{key}/content/{key}_{hash}</c>,
/// <c>/summary/{avatarId}</c> (Summary) and <c>/content/{avatarId}/{file}</c>.</item>
/// </list>
/// <c>{Type}</c> is what the client's UgcService path builders write: <c>UserFileType.ToString()</c>, the C# enum name
/// (<c>UserFileWeapon</c> .. <c>UserFileSticker</c>, <see cref="UgcRules.TypeNames"/>), from the formats
/// <c>User/{0}/{1}/{2}/{3}</c> (secret, avatarId, type, index), <c>Share/{0}/{1}/{2}</c> and <c>Shadow/{0}/{1}/{2}</c>
/// (Data|Preview, type, id) and <c>Show/{0}/{1}</c> (type, id; PrepareUserIconCache passes 5, PrepareGuildIconCache 6).
/// The proto OriginalName (<c>UserFile_Weapon</c>) is accepted too, defensively; any other type segment is 404.
/// Anything absent is 404, which the client reads as "nothing remote" (ParseDownloadResult: 403/404 -&gt; ok, no data);
/// an exception is logged and also answered 404, never 500 (a STORAGE error sends the client back to the sign-in
/// screen). <see cref="TryHandle"/> returns null for paths that are not UGC routes (the caller falls back).
/// Official items of the live workshop (design §L.3.4: ids in the <see cref="OfficialIds"/> range) are served by
/// <see cref="TryHandleAsync"/> through the <see cref="IOfficialGallery"/> (disk cache first; the bytes unchanged: Data
/// stays gzip, Preview raw); any failure is 404, so the client shows its default image.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class UgcGetRouter(AccountStore store, UgcStore blobs, IOfficialGallery? gallery = null)
{
    /// <summary>The GET routes, the live official branch included. Null for paths that are not UGC routes.</summary>
    public async Task<HttpResponse?> TryHandleAsync(HttpRequest req)
    {
        if (req.Method == "GET" && OfficialBlobOf(req.Path) is { } blob)
        {
            gallery?.NoteUse();
            byte[]? body = null;
            try { body = gallery == null ? null : await gallery.BlobAsync(blob, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) { Log.Warn("http", $"GET {req.Path}: live workshop failed ({e.GetType().Name}) -> 404"); }
            Stats.Inc(body != null ? "ugc.live.get" : "ugc.live.get404");
            var resp = body != null ? HttpResponse.Bytes(body) : HttpResponse.NotFound();
            resp.LogNote = $"official {blob.Family}";          // one line per GET: the server's [req] line carries it
            return resp;
        }
        return TryHandle(req);
    }

    /// <summary>The official object a GET path names (Share|Shadow/Data|Preview/{Type}/{id} or
    /// Show/UserFileUserIcon/{id} with an id in the official range), or null.</summary>
    public static OfficialBlob? OfficialBlobOf(string path)
    {
        var s = path.Split('/');
        if (s.Length == 5 && s[0].Length == 0 && s[1] is "Share" or "Shadow" && s[2] is "Data" or "Preview"
            && UgcRules.TypeOf(s[3]) is { } type && ulong.TryParse(s[4], out var id) && OfficialIds.IsOfficial(id))
        {
            var family = (s[1], s[2]) switch
            {
                ("Share", "Data") => OfficialBlobFamily.ShareData,
                ("Share", _) => OfficialBlobFamily.SharePreview,
                ("Shadow", "Data") => OfficialBlobFamily.ShadowData,
                _ => OfficialBlobFamily.ShadowPreview,
            };
            return new OfficialBlob(family, type, OfficialIds.ToOfficial(id));
        }
        if (s.Length == 4 && s[0].Length == 0 && s[1] == "Show" && UgcRules.TypeOf(s[2]) == UgcRules.UserIcon
            && ulong.TryParse(s[3], out var avatar) && OfficialIds.IsOfficial(avatar))
            return new OfficialBlob(OfficialBlobFamily.CreatorIcon, 0, OfficialIds.ToOfficial(avatar));
        return null;
    }

    public HttpResponse? TryHandle(HttpRequest req)
    {
        if (req.Method != "GET") return null;
        var s = req.Path.Split('/');                        // keeps empty segments: "/User//1/UserFileWeapon/3"
        if (s.Length < 3 || s[0].Length != 0) return null;
        try
        {
            var r = Route(s);
            if (r == null) return null;
            if (s[1] is "User" or "Share" or "Shadow") gallery?.NoteUse();     // workshop files (embLIVE2 F2); not homeland storage
            var (body, what) = r.Value;
            Stats.Inc(body != null ? "ugc.get" : "ugc.get404");
            var resp = body != null ? HttpResponse.Bytes(body) : HttpResponse.NotFound();
            resp.LogNote = what;                               // one line per GET: the server's [req] line carries it
            // a player or bot icon without custom bytes is the normal case (the rank screen asks three times): Debug
            resp.Quiet = body == null && s[1] == "Show" && s.Length == 4 && UgcRules.TypeOf(s[2]) == UgcRules.UserIcon;
            return resp;
        }
        catch (Exception e)
        {
            Log.Warn("http", $"GET {req.Path} failed ({e.GetType().Name}: {e.Message}) -> 404");
            return HttpResponse.NotFound();
        }
    }

    /// <summary>(body or null for 404, log note), or null when the path is no UGC route.</summary>
    private (byte[]? Body, string What)? Route(string[] s)
    {
        switch (s[1])
        {
            case "User" when s.Length == 6:
            {
                if (!ulong.TryParse(s[3], out var avatar) || UgcRules.TypeOf(s[4]) is not { } type || !uint.TryParse(s[5], out var index))
                    return (null, "malformed user file path");
                return (blobs.Read(UgcStore.FilePath(avatar, type, index)), $"user file ({type},{index})");
            }
            case "Share" when s.Length == 5 && s[2] is "Data" or "Preview":
            {
                if (UgcRules.TypeOf(s[3]) is null) return (null, $"unknown type segment '{s[3]}'");
                if (!ulong.TryParse(s[4], out var id)) return (null, "malformed share id");
                ulong owner = id / 100_000;
                return (blobs.Read(s[2] == "Data" ? UgcStore.SharePath(owner, id) : UgcStore.PreviewPath(owner, id)), $"share {s[2]} {id}");
            }
            case "Shadow" when s.Length == 5 && s[2] is "Data" or "Preview":
            {
                if (UgcRules.TypeOf(s[3]) is null) return (null, $"unknown type segment '{s[3]}'");
                if (!ulong.TryParse(s[4], out var id)) return (null, "malformed shadow id");
                if (s[2] == "Preview") return (null, "no shadow previews offline");
                return (blobs.Read(UgcStore.ShadowPath(id / 100_000, id)), $"shadow {id}");
            }
            case "Show" when s.Length == 4:
                return Show(s[2], s[3]);
            case "Preview" or "Check":
                return (null, "not served offline");
            case "summary" when s.Length == 3:
            {
                if (!ulong.TryParse(s[2], out var avatar) || Owner(avatar) is not { } a) return (null, "unknown avatar");
                var paths = a.Online.Ugc.Paths;
                return (paths.Count > 0 ? BytesStorageApi.PathSummary(paths) : null, $"path summary ({paths.Count})");
            }
            case "content" when s.Length == 4:
            {
                if (!ulong.TryParse(s[2], out var avatar) || Owner(avatar) is not { } a) return (null, "unknown avatar");
                var path = a.Online.Ugc.Paths.Keys.FirstOrDefault(p => FileNameCandidates(p).Contains(s[3]));
                return (path != null ? blobs.Read(UgcStore.PathContent(avatar, path)) : null, $"path content '{s[3]}'");
            }
        }
        if (s.Length == 4 && BytesStorageApi.IsValidKey(s[1]))
        {
            if (s[2] == "summary")
            {
                if (!ulong.TryParse(s[3], out var avatar) || Owner(avatar) is not { } a) return (null, "unknown avatar");
                return (a.Online.Ugc.Keys.TryGetValue(s[1], out var ks) && ks.Details.Count > 0 ? BytesStorageApi.ContentSummary(ks) : null,
                        $"'{s[1]}' summary");
            }
            if (s[2] == "content")
            {
                // {key}_{hashValue} (GetContentFileName, INFERRED); the path names no avatar, so the most recent account
                // (single-player server) is searched.
                var a = store.ForApi("");
                string prefix = s[1] + "_";
                if (a == null || !s[3].StartsWith(prefix, StringComparison.Ordinal) || !a.Online.Ugc.Keys.TryGetValue(s[1], out var ks))
                    return (null, $"'{s[1]}' content");
                string hash = s[3][prefix.Length..];
                foreach (var (index, m) in ks.Details)
                    if (m.Hash == hash) return (blobs.Read(UgcStore.KeyedPath(a.AvatarId, s[1], index)), $"'{s[1]}' #{index}");
                return (null, $"'{s[1]}' content {hash}");
            }
        }
        return null;
    }

    private (byte[]? Body, string What) Show(string typeName, string idText)
    {
        if (!ulong.TryParse(idText, out var id)) return (null, "malformed show id");
        var type = UgcRules.TypeOf(typeName);
        if (type == UgcRules.UserIcon)
        {
            if (Owner(id) is not { } a || a.IconId >= 0) return (null, $"avatar {id} has no custom icon");
            return (blobs.Read(UgcStore.FilePath(a.AvatarId, UgcRules.UserIcon, (uint)-(long)a.IconId)), $"user icon of {id}");
        }
        if (type == UgcRules.GuildIcon)
        {
            var a = id > GuildRules.OwnBase && id < GuildRules.NpcBase ? Owner(id - GuildRules.OwnBase) : null;
            a ??= store.ForApi("");                         // a joined NPC guild keeps its NPC id
            var g = a?.Online.Guild;
            if (a == null || g == null || g.GuildId != id || g.IconId >= 0) return (null, $"guild {id} has no custom icon");
            return (blobs.Read(UgcStore.FilePath(a.AvatarId, UgcRules.GuildIcon, (uint)-(long)g.IconId)), $"guild icon of {id}");
        }
        return (null, $"show {typeName} not served");
    }

    /// <summary>The account of an avatar id (one avatar per account: AvatarId = AccountId).</summary>
    private LocalAccount? Owner(ulong avatarId) => store.Get(avatarId) is { } a && a.AvatarId == avatarId ? a : null;

    /// <summary>The names a homeland path may take in <c>/content/{avatarId}/{file}</c>: the client's FormatContentFilename
    /// transform was not traced (INFERRED), so the path itself, '/' replaced by '_', the URL-escaped path and its SHA1-hex
    /// are all accepted.</summary>
    public static IEnumerable<string> FileNameCandidates(string path)
    {
        yield return path;
        yield return path.Replace('/', '_');
        yield return Uri.EscapeDataString(path);
        yield return UgcHash.Sha1Hex(System.Text.Encoding.UTF8.GetBytes(path));
    }
}
