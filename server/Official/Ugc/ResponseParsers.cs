using System.Text;

namespace Cnr.Official;

/// <summary>APIResponse{1 errorCode, 2 content Any} (V, all.fds).</summary>
public sealed record ApiAnswer(int ErrorCode, string TypeUrl, byte[] Value)
{
    public const int Success = 1, ServerError = 2, MethodNotFound = 3, PermissionDenied = 4, InvalidParameter = 5,
        NetworkError = 6, ServiceNotFound = 7;

    public static string CodeName(int c) => c switch
    {
        0 => "Unknown", 1 => "Success", 2 => "ServerError", 3 => "MethodNotFound", 4 => "PermissionDenied",
        5 => "InvalidParameter", 6 => "NetworkError", 7 => "ServiceNotFound", _ => "code " + c,
    };
}

/// <summary>One ShareFileData as served: the raw sub-message bytes (kept unchanged) plus the parsed keys.</summary>
public sealed record ShareItem(ulong Id, int Type, int SubType, string PreviewMd5, ulong CreatorId,
    IReadOnlyList<uint> SystemTags, IReadOnlyList<int> FieldNumbers, byte[] Raw);

/// <summary>One ShadowFileData as served.</summary>
public sealed record ShadowItem(ulong Id, int Type, string PreviewMd5, byte[] Raw);

/// <summary>A decoded share list page (A1, A2, A3, A6, A9). <see cref="NextMagicNumbers"/> only exists in
/// GetShareFileRankResponse (field 3, V all.fds); empty otherwise. <see cref="NextCursor64"/> is SearchShareFile's
/// u64 next cursor (A9); the int32 lists leave it equal to <see cref="NextCursorId"/>.</summary>
public sealed record ShareListPage(int NextCursorId, IReadOnlyList<ShareItem> Files, IReadOnlyList<ulong> NextMagicNumbers,
    long NextCursor64 = 0);

/// <summary>
/// Parses official answers and is the ONLY writer of <see cref="OfficialEvidence"/> (design §5.2 provenance). It
/// accepts only <see cref="OfficialResponse"/>s, which only <see cref="GatedTransport"/> creates.
/// </summary>
public static class ResponseParsers
{
    /// <summary>APIResponse; throws <see cref="FormatException"/> when the body is not one.</summary>
    public static ApiAnswer ParseApiResponse(byte[] body)
    {
        if (body.Length == 0) throw new FormatException("empty body");
        int code = 0; string typeUrl = ""; byte[] value = [];
        foreach (var f in StrictProto.ReadLenient(body))
        {
            if (f.Number == 1 && f.Wire == 0) code = (int)f.Varint;
            else if (f.Number == 2 && f.Wire == 2)
            {
                foreach (var a in StrictProto.ReadLenient(f.Bytes!))
                {
                    if (a.Number == 1 && a.Wire == 2)
                    {
                        try { typeUrl = new UTF8Encoding(false, true).GetString(a.Bytes!); }
                        catch (DecoderFallbackException e) { throw new FormatException("Any.type_url is not UTF-8", e); }
                    }
                    else if (a.Number == 2 && a.Wire == 2) value = a.Bytes!;
                }
            }
        }
        return new ApiAnswer(code, typeUrl, value);
    }

    /// <summary>The errorCode of a legacy ugc.client.WebResponse (only to recognise TOKEN_INVALID), or null.</summary>
    public static int? UgcWebResponseCode(ApiAnswer a)
    {
        if (a.TypeUrl != Endpoints.UgcWebResponseTypeUrl) return null;
        try
        {
            return (int)StrictProto.ReadLenient(a.Value).Where(f => f.Number == 1 && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
        }
        catch (FormatException) { return null; }
    }

    /// <summary>Decode a share list answer (GetShareFileRank: {1 nextCursorId, 2 files, 3 nextMagicNumbers};
    /// GetShareFileBySystemTags: {1 nextCursorId, 2 files}; SearchShareFile: {1 nextCursorId u64, 2 files};
    /// GetRecommends / GetShareFile: {1 files}) and record its
    /// ids, tags, subTypes, creators and next position (with the magicNumbers the next page must echo).</summary>
    public static ShareListPage ShareList(OfficialEvidence ev, OfficialResponse resp, ApiAnswer answer)
    {
        var shape = resp.Shape ?? throw new ArgumentException("not an /api answer");
        if (answer.TypeUrl != Endpoints.ResponseTypeUrl(shape.Method)) throw new FormatException("unexpected type_url " + answer.TypeUrl);
        bool search = shape.Method == ApiMethod.SearchShareFile;
        bool cursorList = search || shape.Method is ApiMethod.GetShareFileRank or ApiMethod.GetShareFileBySystemTags;
        bool shareList = cursorList || shape.Method is ApiMethod.GetRecommends or ApiMethod.GetShareFile;
        if (!shareList) throw new ArgumentException($"{shape.Method} is not a share list");
        int filesField = cursorList ? 2 : 1;

        int next = 0; long next64 = 0;
        var items = new List<ShareItem>();
        var fields = StrictProto.ReadLenient(answer.Value);
        foreach (var f in fields)
        {
            if (cursorList && f.Number == 1 && f.Wire == 0)
            {
                if (search) { next64 = f.Varint <= long.MaxValue ? (long)f.Varint : 0; next = unchecked((int)f.Varint); }
                else { StrictProto.TryInt32(f.Varint, out next); next64 = next; }
            }
            else if (f.Number == filesField && f.Wire == 2) items.Add(ParseShare(f.Bytes!));
        }
        IReadOnlyList<ulong> magic = shape.Method == ApiMethod.GetShareFileRank ? StrictProto.Varints(fields, 3) : [];

        foreach (var it in items)
        {
            if (it.Id == 0 || it.Type is < 1 or > 12) continue;
            var t = (UserFileType)it.Type;
            ev.AddShare(it.Id, t);
            ev.AddSubType(t, it.SubType);
            foreach (var tag in it.SystemTags) ev.AddTag(t, tag);
            ev.AddAvatar(it.CreatorId);
        }
        // a suit's config (23 SuitConfig{1 items rep SuitItem{1 shareId, 2 type UserFileType, 3 subType}}, all.fds)
        // names its items by official share id: an official answer handed those ids out, so they are evidence like the
        // creator ids above (preview and use of the suit fetch exactly these). Recorded after every top-level entry,
        // so an item listed on the same page keeps the type its own ShareFileData gave (the first type wins).
        foreach (var it in items)
            if (it.Id != 0 && it.Type == (int)UserFileType.Suit)
                foreach (var (id, type) in SuitItems(it.Raw))
                    ev.AddShare(id, (UserFileType)type);
        RecordPosition(ev, shape, next64, items.Count, magic);
        return new ShareListPage(next, items, magic, next64);
    }

    /// <summary>Decode a shadow list answer (GetSystemRecommends / GetShadowRank: {1 files}).</summary>
    public static IReadOnlyList<ShadowItem> ShadowList(OfficialEvidence ev, OfficialResponse resp, ApiAnswer answer)
    {
        var shape = resp.Shape ?? throw new ArgumentException("not an /api answer");
        if (shape.Method is not (ApiMethod.GetSystemRecommends or ApiMethod.GetShadowRank)) throw new ArgumentException($"{shape.Method} is not a shadow list");
        if (answer.TypeUrl != Endpoints.ResponseTypeUrl(shape.Method)) throw new FormatException("unexpected type_url " + answer.TypeUrl);
        var items = new List<ShadowItem>();
        foreach (var f in StrictProto.ReadLenient(answer.Value).Where(f => f.Number == 1 && f.Wire == 2))
        {
            var fs = StrictProto.ReadLenient(f.Bytes!);
            ulong id = V(fs, 1); int type = (int)V(fs, 2);
            items.Add(new ShadowItem(id, type, S(fs, 8), f.Bytes!));
            if (id != 0 && type is >= 1 and <= 12) ev.AddShadow(id, (UserFileType)type);
        }
        RecordPosition(ev, shape, 0, items.Count);
        return items;
    }

    /// <summary>Decode GetUserInfoByIds ({1 infos rep UserInfoData}) and record the avatar ids.</summary>
    public static IReadOnlyList<ulong> UserInfos(OfficialEvidence ev, OfficialResponse resp, ApiAnswer answer)
    {
        var shape = resp.Shape ?? throw new ArgumentException("not an /api answer");
        if (shape.Method != ApiMethod.GetUserInfoByIds || answer.TypeUrl != Endpoints.ResponseTypeUrl(shape.Method))
            throw new FormatException("unexpected answer");
        var ids = new List<ulong>();
        foreach (var f in StrictProto.ReadLenient(answer.Value).Where(f => f.Number == 1 && f.Wire == 2))
        {
            ulong id = AvatarId(StrictProto.ReadLenient(f.Bytes!));
            ids.Add(id);
            ev.AddAvatar(id);
        }
        return ids;
    }

    /// <summary>Decode GetShareFileVersionInfo ({1 hasMore, 2 rep ShareFileVersionInfoData{1 version, 2 info, 3
    /// createTime}}) and record its versions as later cursors of that share (polish tier 1, A4). Returns the versions.</summary>
    public static IReadOnlyList<uint> VersionInfo(OfficialEvidence ev, OfficialResponse resp, ApiAnswer answer)
    {
        var shape = resp.Shape ?? throw new ArgumentException("not an /api answer");
        if (shape.Method != ApiMethod.GetShareFileVersionInfo || answer.TypeUrl != Endpoints.ResponseTypeUrl(shape.Method))
            throw new FormatException("unexpected answer");
        var versions = new List<uint>();
        foreach (var f in StrictProto.ReadLenient(answer.Value).Where(f => f.Number == 2 && f.Wire == 2))
        {
            ulong v = V(StrictProto.ReadLenient(f.Bytes!), 1);
            if (v is > 0 and <= uint.MaxValue) versions.Add((uint)v);
        }
        if (shape.Ids.Count == 1) ev.AddVersions(shape.Ids[0], versions);
        return versions;
    }

    private static void RecordPosition(OfficialEvidence ev, QueryShape shape, long nextCursor, int itemCount,
        IReadOnlyList<ulong>? nextMagic = null)
    {
        if (shape.ListKey == null) return;
        if (shape.PositionKind == PositionKind.Cursor) ev.AddPosition(shape.ListKey, nextCursor, nextMagic);
        else if (shape.PositionKind == PositionKind.Start && itemCount >= shape.Count) ev.AddPosition(shape.ListKey, shape.Position + shape.Count);
    }

    internal static ShareItem ParseShare(byte[] raw)
    {
        var fs = StrictProto.ReadLenient(raw);
        ulong creator = 0;
        var creatorBytes = fs.Where(f => f.Number == 2 && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
        if (creatorBytes != null) creator = AvatarId(StrictProto.ReadLenient(creatorBytes));
        var tags = new List<uint>();
        var extra = fs.Where(f => f.Number == 28 && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
        if (extra != null) tags.AddRange(StrictProto.Varints(StrictProto.ReadLenient(extra), 1).Select(v => (uint)v));
        StrictProto.TryInt32(V(fs, 7), out int subType);
        return new ShareItem(V(fs, 1), (int)V(fs, 6), subType, S(fs, 13), creator, tags,
            fs.Select(f => f.Number).Distinct().Order().ToList(), raw);
    }

    /// <summary>The (shareId, type) of each SuitItem in ShareFileData 23 whose id is non-zero and whose type is 1..12
    /// and not Suit itself; a malformed config or item yields nothing for that part.</summary>
    internal static IReadOnlyList<(ulong Id, int Type)> SuitItems(byte[] shareFileData)
    {
        var res = new List<(ulong, int)>();
        try
        {
            var config = StrictProto.ReadLenient(shareFileData).Where(f => f.Number == 23 && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
            if (config == null) return res;
            foreach (var f in StrictProto.ReadLenient(config).Where(f => f.Number == 1 && f.Wire == 2))
            {
                List<Field> item;
                try { item = StrictProto.ReadLenient(f.Bytes!); }
                catch (FormatException) { continue; }
                ulong id = V(item, 1), type = V(item, 2);
                if (id != 0 && type is >= 1 and <= 12 && type != (ulong)UserFileType.Suit) res.Add((id, (int)type));
            }
        }
        catch (FormatException) { }
        return res;
    }

    /// <summary>UserInfoData{9 details AvatarInfo{1 id}}.</summary>
    private static ulong AvatarId(List<Field> userInfo)
    {
        var d = userInfo.Where(f => f.Number == 9 && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
        return d == null ? 0 : V(StrictProto.ReadLenient(d), 1);
    }

    private static ulong V(List<Field> fs, int n) => fs.Where(f => f.Number == n && f.Wire == 0).Select(f => f.Varint).LastOrDefault();

    private static string S(List<Field> fs, int n)
    {
        var b = fs.Where(f => f.Number == n && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
        return b == null ? "" : Encoding.UTF8.GetString(b);
    }
}
