using System.Globalization;
using Cnr.Services.Kbe;

namespace Cnr.WorkshopArchive.Official;

/// <summary>
/// The typed request builders (design §5.1 layer 1): one static method per allowed row of §4 (A0-A8, G1-G3) and
/// nothing else. Each takes validated primitives (enums, ints, ids) and writes the protobuf itself; there is no API
/// that takes a method name, a type_url, a path or raw bytes. The <see cref="SendGate"/> checks every result again
/// on its final bytes, independently.
/// </summary>
public static class OfficialRequests
{
    private static List<KeyValuePair<string, string>> Headers(bool post)
    {
        var h = new List<KeyValuePair<string, string>>
        {
            new("User-Agent", Endpoints.UserAgent),
            new("X-Unity-Version", Endpoints.UnityVersion),
        };
        if (post) h.Add(new("Content-Type", Endpoints.PostContentType));
        return h;
    }

    /// <summary>A0: POST {front}/router/ServerCheck, raw GetServerAddrRequest{2 platform, 3 gameVersion} (+1
    /// languageCode only when the player chose one). No APIRequest wrapper, no token (V).</summary>
    public static OutboundRequest ServerCheck(ServerTarget front, int? routerLanguage)
    {
        var w = new ProtoWriter();
        if (routerLanguage is int l) w.OptVarint(1, (ulong)l);
        w.OptString(2, Endpoints.RouterPlatform);
        w.OptString(3, Endpoints.RouterGameVersion);
        return new("POST", front.Origin + Endpoints.RouterPath, Headers(true), w.ToArray(), "A0 ServerCheck");
    }

    private static OutboundRequest Api(ServerTarget frontend, ApiMethod m, ProtoWriter inner, string label)
    {
        var any = new ProtoWriter();
        any.OptString(1, Endpoints.TypeUrl(m));
        var bytes = inner.ToArray();
        if (bytes.Length > 0) any.LenField(2, bytes);
        var req = new ProtoWriter();
        // APIRequest field 1 (token) is deliberately never written: the token is empty/absent (decision D1).
        req.LenField(2, any.ToArray());
        return new("POST", frontend.Origin + Endpoints.ApiPathPrefix + m.ToString(), Headers(true), req.ToArray(), label);
    }

    /// <summary>A1: GetShareFileRank{1 userfile, 2 rank, 3 subRank, 4 subType, 5 cursorId, 6 count, 7 magicNumbers
    /// packed}. <paramref name="magicNumbers"/> is empty on page 1 and on a later page exactly the previous answer's
    /// nextMagicNumbers (GetShareFileRankResponse field 3, V all.fds; V the client echoes them, &lt;LoadRankData&gt;b__1).
    /// The gate checks the echo against what the official answer handed out.</summary>
    public static OutboundRequest GetShareFileRank(ServerTarget frontend, UserFileType type, RankType rank,
        SubRankType subRank, int subType, int cursorId, int count, IReadOnlyList<ulong>? magicNumbers = null)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)type); w.OptVarint(2, (ulong)rank); w.OptVarint(3, (ulong)subRank);
        w.OptInt32(4, subType); w.OptInt32(5, cursorId); w.OptInt32(6, count);
        StrictProto.PackedUInt64(w, 7, magicNumbers ?? []);
        return Api(frontend, ApiMethod.GetShareFileRank, w, $"A1 GetShareFileRank {type}/{rank} cursor {cursorId}");
    }

    /// <summary>A2: GetShareFileBySystemTags{1 userfile, 2 subType, 3 systemTag, 4 rank, 5 cursorId, 6 count}.</summary>
    public static OutboundRequest GetShareFileBySystemTags(ServerTarget frontend, UserFileType type, int subType,
        uint systemTag, RankType rank, int cursorId, int count)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)type); w.OptInt32(2, subType); w.OptVarint(3, systemTag); w.OptVarint(4, (ulong)rank);
        w.OptInt32(5, cursorId); w.OptInt32(6, count);
        return Api(frontend, ApiMethod.GetShareFileBySystemTags, w, $"A2 GetShareFileBySystemTags {type}/{systemTag}");
    }

    /// <summary>A3: GetRecommends{1 recommendType, 2 userFileType, 3 subType, 4 start, 5 count}.</summary>
    public static OutboundRequest GetRecommends(ServerTarget frontend, RecommendType recommend, UserFileType type,
        int subType, int start, int count)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)recommend); w.OptVarint(2, (ulong)type); w.OptInt32(3, subType);
        w.OptInt32(4, start); w.OptInt32(5, count);
        return Api(frontend, ApiMethod.GetRecommends, w, $"A3 GetRecommends {recommend}/{type} start {start}");
    }

    /// <summary>A4: GetSystemRecommends{1 userFileType, 2 start, 3 count}.</summary>
    public static OutboundRequest GetSystemRecommends(ServerTarget frontend, UserFileType type, int start, int count)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)type); w.OptInt32(2, start); w.OptInt32(3, count);
        return Api(frontend, ApiMethod.GetSystemRecommends, w, $"A4 GetSystemRecommends {type} start {start}");
    }

    /// <summary>A5: GetShadowRank{1 rankType, 2 start, 3 count}.</summary>
    public static OutboundRequest GetShadowRank(ServerTarget frontend, ShadowRankType rank, int start, int count)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)rank); w.OptInt32(2, start); w.OptInt32(3, count);
        return Api(frontend, ApiMethod.GetShadowRank, w, $"A5 GetShadowRank start {start}");
    }

    /// <summary>A6: GetShareFile{1 shareIds packed}.</summary>
    public static OutboundRequest GetShareFile(ServerTarget frontend, IReadOnlyList<ulong> shareIds)
    {
        var w = new ProtoWriter();
        StrictProto.PackedUInt64(w, 1, shareIds);
        return Api(frontend, ApiMethod.GetShareFile, w, $"A6 GetShareFile x{shareIds.Count}");
    }

    /// <summary>A7: GetUserInfoByIds{1 userIds packed}.</summary>
    public static OutboundRequest GetUserInfoByIds(ServerTarget frontend, IReadOnlyList<ulong> userIds)
    {
        var w = new ProtoWriter();
        StrictProto.PackedUInt64(w, 1, userIds);
        return Api(frontend, ApiMethod.GetUserInfoByIds, w, $"A7 GetUserInfoByIds x{userIds.Count}");
    }

    /// <summary>A8: GetShareFileVersionInfo{1 shareId, 2 isIncreasing, 3 cursorId, 4 count}.</summary>
    public static OutboundRequest GetShareFileVersionInfo(ServerTarget frontend, ulong shareId, bool isIncreasing,
        uint cursorId, int count)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, shareId); w.OptBool(2, isIncreasing); w.OptVarint(3, cursorId); w.OptInt32(4, count);
        return Api(frontend, ApiMethod.GetShareFileVersionInfo, w, $"A8 GetShareFileVersionInfo {shareId}");
    }

    private static OutboundRequest Get(ServerTarget s3, string rest, string label) =>
        new("GET", s3.BaseWithSlash + rest, Headers(false), null, label);

    private static string Id(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>G1: GET {S3}Share/{Data|Preview}/{TypeName}/{shareId}.</summary>
    public static OutboundRequest ShareBlob(ServerTarget s3, BlobKind kind, UserFileType type, ulong shareId) =>
        Get(s3, $"Share/{kind}/{Endpoints.TypeSegment(type)}/{Id(shareId)}", $"G1 Share/{kind} {type} {shareId}");

    /// <summary>G2: GET {S3}Shadow/{Data|Preview}/{TypeName}/{shadowId}.</summary>
    public static OutboundRequest ShadowBlob(ServerTarget s3, BlobKind kind, UserFileType type, ulong shadowId) =>
        Get(s3, $"Shadow/{kind}/{Endpoints.TypeSegment(type)}/{Id(shadowId)}", $"G2 Shadow/{kind} {type} {shadowId}");

    /// <summary>G3: GET {S3}Show/UserFileUserIcon/{avatarId} (creator icons, V GetShowFilePath).</summary>
    public static OutboundRequest CreatorIcon(ServerTarget s3, ulong avatarId) =>
        Get(s3, $"Show/{Endpoints.TypeSegment(UserFileType.UserIcon)}/{Id(avatarId)}", $"G3 Show icon {avatarId}");
}
