using Cnr.Core;
using Cnr.Official;
using Cnr.Official.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Ugc;

namespace Cnr.WorkshopLive;

/// <summary>
/// The live, read-only official workshop on the phone (design §L.3, user decision D5): the
/// <see cref="IOfficialGallery"/> the local gallery merges with the player's own shares. Lists are read live page by
/// page (A1-A5, A9) through the one gate, with the client's int32 offsets mapped onto the official cursors (at most
/// ceil(count / officialCount) + 1 official calls per client request, checker C3), items deduplicated and cached; S3
/// objects (G1-G3) go through a bounded disk cache; a "use" gets the item and its Data for a LOCAL copy (no official
/// copy call). Writes never leave the phone: there is no write builder anywhere, and the gate has no row for one.
/// Nothing is sent at construction (design §L.3.7); every answer falls back to local-only on any failure within its
/// budget, and the kill switch, the settings and the end-of-life dates stop all traffic (cache hits still serve).
/// Every entry point the player's workshop use reaches notes activity at its start and end (design §K.4.1): the held
/// game session closes 2 minutes after the last one. Activity never opens a session or sends anything.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class LiveWorkshop : IOfficialGallery
{
    private readonly LiveOptions _o;
    private readonly LiveState _state;
    private readonly SeenIdsFile _seen;
    private readonly LiveSession _session;
    private readonly LiveItems _items = new();
    private readonly Lru<string, LiveList> _lists = new(MaxLists);
    private readonly LiveBlobCache _cache;
    private readonly Lru<string, DateTimeOffset> _negative = new(2000);

    public const int MaxLists = 64;
    public static readonly TimeSpan NegativeTtl = TimeSpan.FromMinutes(2);

    public LiveWorkshop(LiveOptions options, Func<SendGate, RateLimiter, GatedTransport> transportFactory, IKbeConnector connector)
    {
        _o = options;
        _state = new LiveState(options);
        _seen = new SeenIdsFile(options.Dir);
        _session = new LiveSession(options, _state, _seen, transportFactory, connector);
        _cache = new LiveBlobCache(Path.Combine(options.Dir, "cache"), options.Settings.CacheMiB);
        Log.Info("live", _state.Allowed(out var why)
            ? "live official workshop ready (nothing is sent until the gallery is opened)"
            : $"live official workshop off: {why}");
    }

    internal LiveState State => _state;
    internal LiveSession Session => _session;
    internal LiveBlobCache Cache => _cache;

    public bool IsActive => _state.Allowed(out _);

    /// <summary>Notes workshop activity now and again when disposed (start and end of an entry point), only while live
    /// is on.</summary>
    private Activity Use() => new(IsActive ? _session : null);

    private readonly struct Activity : IDisposable
    {
        private readonly LiveSession? _s;
        public Activity(LiveSession? s) { _s = s; s?.NoteActivity(); }
        public void Dispose() => _s?.NoteActivity();
    }

    /// <summary>Any workshop request of the player, own files included (embLIVE2 F2): moves the held session's idle
    /// clock only; never opens a session, never sends; nothing while live is off.</summary>
    public void NoteUse()
    {
        if (IsActive) _session.NoteActivity();
    }

    /// <summary>Close the held game session and wait for it (bounded): GameServer.DisposeAsync / cnr_stop, tests.</summary>
    public ValueTask DisposeAsync() => _session.DisposeAsync();

    // ------------------------------------------------------------------ lists

    public async Task<OfficialSlice?> ListAsync(OfficialListQuery q, int offset, int count, CancellationToken ct)
    {
        if (count <= 0 || offset < 0 || !IsActive || !Valid(q)) return null;
        using var use = Use();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_o.Budgets.List);
        var list = _lists.GetOrAdd(q.Key, () => new LiveList());
        try { await list.Lock.WaitAsync(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        try
        {
            var now = _o.Now();
            // the TTL ends a list only when the client starts it again (offset 0): a player still scrolling keeps the
            // list they are on, so a deeper page is never cut short by a refill under the per-request call cap.
            // Stale-while-revalidate (embLIVE2 F3): an expired list is refreshed only once a tokened read is possible
            // now; until then it is served as it is (up to StaleMax), and a refresh that brings nothing puts it back.
            bool fetched = list.FetchedUtc != DateTimeOffset.MinValue;
            bool expired = fetched && (now - list.FetchedUtc > LiveList.Ttl || now < list.FetchedUtc);
            bool refresh = offset == 0 && expired;
            bool more = refresh || (list.Items.Count < offset + count && !list.Exhausted && list.Items.Count < LiveList.MaxItems);
            // a page the cache already holds (within its TTL) is served without a login: only an official read needs
            // the token; when the login is not possible now, what is held is served (nothing held: local-only)
            if (more && !await _session.EnsureLoginAsync(_o.Budgets.FirstSessionWait, budget.Token).ConfigureAwait(false))
            {
                if (refresh && now - list.FetchedUtc > LiveList.StaleMax)
                {
                    list.Reset();                                   // too old to show: local-only until a login works
                    return null;
                }
                if (list.Items.Count <= offset) return null;
                if (refresh) Log.Info("live", $"{q.List} list: no login possible now; its {list.Items.Count} cached item(s) from {(now - list.FetchedUtc).TotalMinutes:0} min ago are served");
                return new OfficialSlice(list.Items.Skip(offset).Take(count).ToList(), false);
            }
            LiveList.Saved? before = null;
            if (refresh) { before = list.Save(); list.Reset(); }
            int n = q.OfficialCount, calls = 0, cap = (count + n - 1) / n + 1;
            while (more && list.Items.Count < offset + count && !list.Exhausted && calls < cap && list.Items.Count < LiveList.MaxItems)
            {
                calls++;
                bool got = await FetchNextAsync(list, q, budget.Token).ConfigureAwait(false);
                if (!got && before != null && calls == 1)
                {
                    list.Restore(before);                           // the refresh brought nothing: keep the old page
                    break;
                }
                if (!got) break;
            }
            _seen.Flush();
            if (list.Items.Count >= LiveList.MaxItems) list.Exhausted = true;
            var items = list.Items.Skip(offset).Take(count).ToList();
            return new OfficialSlice(items, list.Exhausted && offset + count >= list.Items.Count);
        }
        finally { list.Lock.Release(); }
    }

    /// <summary>The live ranges (checker C3/C5): anything else is answered local-only without asking the gate.</summary>
    private bool Valid(OfficialListQuery q)
    {
        bool type = UgcRules.IsValidType(q.Type), sub = q.SubType is >= 0 and <= Endpoints.MaxLiveSubType;
        return q.List switch
        {
            OfficialList.Rank => type && sub && q.Rank is >= 1 and <= 11 && q.SubRank is >= 0 and <= 2,
            OfficialList.SystemTags => type && sub && q.Rank is >= 1 and <= 11 && q.Tag is >= 1 and <= Endpoints.MaxLiveSystemTag,
            OfficialList.Recommends => type && sub && q.RecommendType is 0 or 1,
            OfficialList.SystemRecommends => type && _o.Settings.Shadows,
            OfficialList.ShadowRank => _o.Settings.Shadows,
            OfficialList.CreatorPage => type && sub && q.CreatorId != 0 && q.Keyword.Length == 0,
            OfficialList.Search => type && sub && _o.Settings.Search && SearchKeyword.TryCreate(q.Keyword, out _),
            _ => false,
        };
    }

    /// <summary>One official page of the list, appended (new, mappable ids only). False when nothing came.</summary>
    private async Task<bool> FetchNextAsync(LiveList l, OfficialListQuery q, CancellationToken ct)
    {
        int n = q.OfficialCount;
        var t = (UserFileType)q.Type;
        SearchKeyword? kw = null;
        if (q.List == OfficialList.Search) SearchKeyword.TryCreate(q.Keyword, out kw);
        int cursor = l.Cursor, start = l.Start;
        ulong cursor64 = l.Cursor64;
        var magic = l.Magic;
        ApiMethod method = q.List switch
        {
            OfficialList.Rank => ApiMethod.GetShareFileRank,
            OfficialList.SystemTags => ApiMethod.GetShareFileBySystemTags,
            OfficialList.Recommends => ApiMethod.GetRecommends,
            OfficialList.SystemRecommends => ApiMethod.GetSystemRecommends,
            OfficialList.ShadowRank => ApiMethod.GetShadowRank,
            _ => ApiMethod.SearchShareFile,
        };
        var read = await _session.ApiAsync(method, (fe, tok) => q.List switch
        {
            OfficialList.Rank => OfficialRequests.GetShareFileRank(fe, t, (RankType)q.Rank, (SubRankType)q.SubRank, q.SubType, cursor, n, magic, tok),
            OfficialList.SystemTags => OfficialRequests.GetShareFileBySystemTags(fe, t, q.SubType, q.Tag, (RankType)q.Rank, cursor, n, tok),
            OfficialList.Recommends => OfficialRequests.GetRecommends(fe, (RecommendType)q.RecommendType, t, q.SubType, start, n, tok),
            OfficialList.SystemRecommends => OfficialRequests.GetSystemRecommends(fe, t, start, n, tok),
            OfficialList.ShadowRank => OfficialRequests.GetShadowRank(fe, ShadowRankType.Highlight, start, n, tok),
            _ => OfficialRequests.SearchShareFile(fe, t, q.SubType, kw, q.CreatorId, cursor64, n, tok),
        }, ct).ConfigureAwait(false);
        if (read == null) return false;
        var ev = _session.Gate!.Evidence;
        int got;
        try
        {
            if (q.IsShadowList)
            {
                var shadows = ResponseParsers.ShadowList(ev, read.Response, read.Answer);
                got = shadows.Count;
                foreach (var s in shadows)
                {
                    if (s.Id == 0 || s.Type is < 1 or > 12 || OfficialIds.ToLocal(s.Id) == 0) continue;
                    _items.Shadows.Set(s.Id, s.Raw);
                    if (l.Ids.Add(s.Id)) l.Items.Add(s.Raw);
                }
                l.Start += n;
            }
            else
            {
                var page = ResponseParsers.ShareList(ev, read.Response, read.Answer);
                got = page.Files.Count;
                foreach (var it in page.Files)
                {
                    if (it.Id == 0 || it.Type is < 1 or > 12 || OfficialIds.ToLocal(it.Id) == 0) continue;
                    RememberShare(it.Id, it.Raw);
                    if (l.Ids.Add(it.Id)) l.Items.Add(it.Raw);
                }
                switch (q.List)
                {
                    case OfficialList.Rank or OfficialList.SystemTags:
                        if (page.NextCursorId <= 0 || page.NextCursorId == l.Cursor) l.Exhausted = true;
                        l.Cursor = page.NextCursorId;
                        l.Magic = page.NextMagicNumbers;
                        break;
                    case OfficialList.CreatorPage or OfficialList.Search:
                        if (page.NextCursor64 <= 0 || (ulong)page.NextCursor64 == l.Cursor64) l.Exhausted = true;
                        l.Cursor64 = (ulong)Math.Max(0, page.NextCursor64);
                        break;
                    default:
                        l.Start += n;
                        break;
                }
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            _state.RecordFailure($"{method}: the answer did not decode", unreachable: false);
            return false;
        }
        if (l.FetchedUtc == DateTimeOffset.MinValue) l.FetchedUtc = _o.Now();
        if (got < n) l.Exhausted = true;                     // a short page ends the official list (LC.1)
        return got > 0;
    }

    private void RememberShare(ulong id, byte[] raw)
    {
        _items.Shares.Set(id, raw);
        // the creator's UserInfoData rides inside the share: cache it for GetUserInfoByIds
        ulong creator = OfficialRewrite.ShareCreator(raw);
        if (creator == 0) return;
        try
        {
            var info = CommonCodec.ReadFields(raw).Where(f => f.Field == 2 && f.Wire == 2).Select(f => f.Bytes).LastOrDefault();
            if (info != null) _items.Users.Set(creator, info);
        }
        catch (FormatException) { }
    }

    // ------------------------------------------------------------------ by id

    public async Task<IReadOnlyList<byte[]>> SharesAsync(IReadOnlyList<ulong> officialIds, CancellationToken ct)
    {
        using var use = Use();
        var found = new Dictionary<ulong, byte[]>();
        var missing = new List<ulong>();
        foreach (var id in officialIds.Distinct())
        {
            if (_items.Shares.TryGet(id, out var raw)) found[id] = raw;
            else if (id != 0) missing.Add(id);
        }
        if (missing.Count > 0 && IsActive)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(_o.Budgets.List);
            if (await _session.EnsureLoginAsync(_o.Budgets.FirstSessionWait, budget.Token).ConfigureAwait(false))
            {
                var ev = _session.Gate!.Evidence;
                var seen = missing.Where(id => ev.HasShare(id)).Take(Endpoints.MaxIdsPerRequest).ToList();
                if (seen.Count > 0)
                {
                    var read = await _session.ApiAsync(ApiMethod.GetShareFile, (fe, tok) => OfficialRequests.GetShareFile(fe, seen, tok), budget.Token).ConfigureAwait(false);
                    if (read != null)
                    {
                        try
                        {
                            foreach (var it in ResponseParsers.ShareList(ev, read.Response, read.Answer).Files)
                                if (it.Id != 0 && seen.Contains(it.Id)) { RememberShare(it.Id, it.Raw); found[it.Id] = it.Raw; }
                        }
                        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
                        {
                            _state.RecordFailure("GetShareFile: the answer did not decode", unreachable: false);
                        }
                        _seen.Flush();
                    }
                }
            }
        }
        return officialIds.Distinct().Where(found.ContainsKey).Select(id => found[id]).ToList();
    }

    public async Task<IReadOnlyList<byte[]>> UserInfosAsync(IReadOnlyList<ulong> officialIds, CancellationToken ct)
    {
        using var use = Use();
        var found = new Dictionary<ulong, byte[]>();
        var missing = new List<ulong>();
        foreach (var id in officialIds.Distinct())
        {
            if (_items.Users.TryGet(id, out var raw)) found[id] = raw;
            else if (id != 0) missing.Add(id);
        }
        if (missing.Count > 0 && IsActive)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(_o.Budgets.List);
            if (await _session.EnsureLoginAsync(_o.Budgets.FirstSessionWait, budget.Token).ConfigureAwait(false))
            {
                var ev = _session.Gate!.Evidence;
                var seen = missing.Where(ev.HasAvatar).Take(Endpoints.MaxIdsPerRequest).ToList();
                if (seen.Count > 0)
                {
                    var read = await _session.ApiAsync(ApiMethod.GetUserInfoByIds, (fe, tok) => OfficialRequests.GetUserInfoByIds(fe, seen, tok), budget.Token).ConfigureAwait(false);
                    if (read != null)
                    {
                        try
                        {
                            ResponseParsers.UserInfos(ev, read.Response, read.Answer);
                            foreach (var raw in RepeatedMessages(read.Answer.Value, 1))
                            {
                                ulong id = OfficialRewrite.UserInfoId(raw);
                                if (id != 0 && seen.Contains(id)) { _items.Users.Set(id, raw); found[id] = raw; }
                            }
                        }
                        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
                        {
                            _state.RecordFailure("GetUserInfoByIds: the answer did not decode", unreachable: false);
                        }
                        _seen.Flush();
                    }
                }
            }
        }
        return officialIds.Distinct().Where(found.ContainsKey).Select(id => found[id]).ToList();
    }

    public async Task<byte[]?> VersionInfoAsync(ulong officialId, bool increasing, uint cursor, int count, CancellationToken ct)
    {
        if (!IsActive || count is < 1 or > Endpoints.MaxCount) return null;
        using var use = Use();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_o.Budgets.List);
        if (!await _session.EnsureLoginAsync(_o.Budgets.FirstSessionWait, budget.Token).ConfigureAwait(false)) return null;
        var ev = _session.Gate!.Evidence;
        if (!ev.HasShare(officialId) || !ev.AllowsVersionCursor(officialId, increasing, cursor)) return null;
        var read = await _session.ApiAsync(ApiMethod.GetShareFileVersionInfo,
            (fe, tok) => OfficialRequests.GetShareFileVersionInfo(fe, officialId, increasing, cursor, count, tok), budget.Token).ConfigureAwait(false);
        if (read == null) return null;
        try { ResponseParsers.VersionInfo(ev, read.Response, read.Answer); }       // the listed versions become later cursors
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            _state.RecordFailure("GetShareFileVersionInfo: the answer did not decode", unreachable: false);
            return null;
        }
        return read.Answer.Value;
    }

    // ------------------------------------------------------------------ S3 objects

    public async Task<byte[]?> BlobAsync(OfficialBlob blob, CancellationToken ct)
    {
        if (blob.OfficialId == 0 || OfficialIds.ToLocal(blob.OfficialId) == 0) return null;
        using var use = Use();                       // also a disk-cache hit is the player browsing the workshop
        if (blob.Family == OfficialBlobFamily.CreatorIcon && !_o.Settings.CreatorIcons) return null;
        if (blob.Family is OfficialBlobFamily.ShadowData or OfficialBlobFamily.ShadowPreview && !_o.Settings.Shadows) return null;
        bool data = blob.Family is OfficialBlobFamily.ShareData or OfficialBlobFamily.ShadowData;
        uint type = blob.Type;
        // the type in the path must match the item's type when the item is known (design §L.3.4)
        byte[]? item = blob.Family switch
        {
            OfficialBlobFamily.ShareData or OfficialBlobFamily.SharePreview => _items.Shares.TryGet(blob.OfficialId, out var s) ? s : null,
            OfficialBlobFamily.ShadowData or OfficialBlobFamily.ShadowPreview => _items.Shadows.TryGet(blob.OfficialId, out var h) ? h : null,
            _ => null,
        };
        if (item != null)
        {
            bool shadow = blob.Family is OfficialBlobFamily.ShadowData or OfficialBlobFamily.ShadowPreview;
            uint known = shadow ? OfficialRewrite.ShadowKey(item).Type : OfficialRewrite.ShareKey(item).Type;
            if (known != type) return null;                     // item is null for creator icons
        }
        string key = $"{blob.Family}-{type}-{blob.OfficialId}";
        string tag = Tag(blob, item);
        if (_cache.Get(key, tag) is { } hit) return hit;
        if (!IsActive) return null;
        if (_negative.TryGet(key, out var until) && _o.Now() < until) return null;
        if (blob.Family != OfficialBlobFamily.CreatorIcon && !UgcRules.IsValidType(type)) return null;

        var timeout = data ? _o.Budgets.Data : _o.Budgets.Preview;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(data ? _o.Budgets.Copy : _o.Budgets.Preview);
        var t = (UserFileType)Math.Max(1u, type);
        var read = await _session.BlobAsync(s3 => blob.Family switch
        {
            OfficialBlobFamily.ShareData => OfficialRequests.ShareBlob(s3, BlobKind.Data, t, blob.OfficialId),
            OfficialBlobFamily.SharePreview => OfficialRequests.ShareBlob(s3, BlobKind.Preview, t, blob.OfficialId),
            OfficialBlobFamily.ShadowData => OfficialRequests.ShadowBlob(s3, BlobKind.Data, t, blob.OfficialId),
            OfficialBlobFamily.ShadowPreview => OfficialRequests.ShadowBlob(s3, BlobKind.Preview, t, blob.OfficialId),
            _ => OfficialRequests.CreatorIcon(s3, blob.OfficialId),
        }, timeout, budget.Token).ConfigureAwait(false);
        // only a real absence is remembered (403/404, or a body that can never be used); a timeout, a cancelled
        // budget, a busy bridge, a transport error, 5xx or 429 is retried on the next request
        if (read.Outcome == BlobOutcome.Failed) return null;
        var body = read.Body;
        if (read.Outcome == BlobOutcome.Absent || body == null || body.Length == 0
            || body.Length > (data ? LiveBlobCache.MaxDataBytes : LiveBlobCache.MaxImageBytes))
        {
            _negative.Set(key, _o.Now() + NegativeTtl);
            return null;
        }
        _cache.Put(key, tag, body, image: !data);
        return body;
    }

    /// <summary>The cache tag of an object: the item's md5 (preview md5, shadow content md5, creator icon md5) or the
    /// share's version for share Data; "" when the item is not known now.</summary>
    private string Tag(OfficialBlob blob, byte[]? item)
    {
        try
        {
            switch (blob.Family)
            {
                case OfficialBlobFamily.SharePreview when item != null: return "md5:" + Str(item, 13);
                case OfficialBlobFamily.ShareData when item != null: return "v:" + Var(item, 9);
                case OfficialBlobFamily.ShadowPreview when item != null: return "md5:" + Str(item, 8);
                case OfficialBlobFamily.ShadowData when item != null: return "md5:" + Str(item, 14);
                case OfficialBlobFamily.CreatorIcon when _items.Users.TryGet(blob.OfficialId, out var u):
                    var details = CommonCodec.ReadFields(u).Where(f => f.Field == 9 && f.Wire == 2).Select(f => f.Bytes).LastOrDefault();
                    return details == null ? "" : "md5:" + Str(details, 5);
            }
        }
        catch (FormatException) { }
        return "";
    }

    // ------------------------------------------------------------------ use (local copy)

    public async Task<OfficialCopySource?> CopySourceAsync(bool shadow, ulong officialId, CancellationToken ct)
    {
        using var use = Use();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_o.Budgets.Copy);
        byte[]? item;
        if (shadow) item = _items.Shadows.TryGet(officialId, out var s) ? s : null;
        else item = (await SharesAsync([officialId], budget.Token).ConfigureAwait(false)).FirstOrDefault();
        if (item == null) return null;
        uint type = shadow ? OfficialRewrite.ShadowKey(item).Type : OfficialRewrite.ShareKey(item).Type;
        var data = await BlobAsync(new OfficialBlob(shadow ? OfficialBlobFamily.ShadowData : OfficialBlobFamily.ShareData, type, officialId), budget.Token).ConfigureAwait(false);
        return data == null ? null : new OfficialCopySource(item, data);
    }

    // ------------------------------------------------------------------ cache-only reads, status

    public bool KnowsShare(ulong officialId) => officialId != 0 && (_items.Shares.TryGet(officialId, out _) || _seen.HasShare(officialId, null));

    public byte[]? CachedShare(ulong officialId) => _items.Shares.TryGet(officialId, out var r) ? r : null;

    public IReadOnlyList<byte[]> CachedSharesMatching(uint type, string keyword, int max)
    {
        var res = new List<byte[]>();
        foreach (var raw in _items.Shares.Values())
        {
            var (id, t, name) = OfficialRewrite.ShareKey(raw);
            if (id == 0 || (type != 0 && t != type)) continue;
            if (keyword.Length > 0 && !name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            res.Add(raw);
            if (res.Count >= max) break;
        }
        return res;
    }

    public OfficialGalleryStatus Status()
    {
        bool active = _state.Allowed(out var why);
        var lines = new List<string>
        {
            "guest: " + (_session.GuestPresent ? "present (one throwaway guest for this install; never your account)" : "not created yet"),
            (_session.Token is { } t ? t.ToString() : "token: none") + " (memory only; it lives as long as its game session)",
            _session.Guest.StatusLine(),
            _session.LoginsLine(),
            "router: " + (_session.RouterUtc is not { } r ? "not asked yet"
                : _session.RouterStale ? $"stale since a network failure (last OK at {LiveFiles.Iso(r)})" : $"OK at {LiveFiles.Iso(r)}"),
            $"official items seen: {_items.Shares.Count} shares, {_items.Shadows.Count} maps, {_items.Users.Count} creators; lists {_lists.Count}",
            $"disk cache: {_cache.TotalBytes / (1 << 20)} of {_cache.CapBytes / (1 << 20)} MiB ({_cache.Count} objects)",
            "last outcome: " + (_state.LastOutcome is { } o ? $"{o} ({LiveFiles.Iso(_state.LastOutcomeUtc!.Value)})" : "none yet"),
            "live search (your typed keyword sent to the official server): " + (_o.Settings.Search ? "on" : "off"),
        };
        if (_session.Guest.DroppedRepeat is { } dr) lines.Add(dr + " (diagnostic only)");
        return new OfficialGalleryStatus(active, active ? "on (read-only; nothing of yours is sent)" : "off: " + why, lines);
    }

    public void SetPlayerSwitch(bool on) => _state.SetPlayerSwitch(on);

    // ------------------------------------------------------------------ small protobuf helpers

    private static IEnumerable<byte[]> RepeatedMessages(byte[] msg, int field)
    {
        foreach (var f in CommonCodec.ReadFields(msg))
            if (f.Field == field && f.Wire == 2) yield return f.Bytes;
    }

    private static string Str(byte[] msg, int field) =>
        CommonCodec.ReadFields(msg).Where(f => f.Field == field && f.Wire == 2)
            .Select(f => System.Text.Encoding.UTF8.GetString(f.Bytes)).LastOrDefault() ?? "";

    private static ulong Var(byte[] msg, int field) =>
        CommonCodec.ReadFields(msg).Where(f => f.Field == field && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
}
