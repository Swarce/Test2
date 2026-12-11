using Cnr.Core;

namespace Cnr.Services.Online.Ugc;

/// <summary>What the host's gallery factory gets from <see cref="GameServer"/>: the settings (data dir, online.json's
/// LiveWorkshop) and the server clock.</summary>
public sealed record OfficialGalleryContext(ServerSettings Settings, IClock Clock);

/// <summary>Which official list a client request maps to (design §L.3.2; checker C6: no Focus row).</summary>
public enum OfficialList
{
    /// <summary>GetShareFileRank (A1).</summary>
    Rank,
    /// <summary>GetShareFileBySystemTags (A2).</summary>
    SystemTags,
    /// <summary>GetRecommends (A3).</summary>
    Recommends,
    /// <summary>GetSystemRecommends (A4, official custom-mode maps: shadows).</summary>
    SystemRecommends,
    /// <summary>GetShadowRank (A5, SRT_Highlight: shadows).</summary>
    ShadowRank,
    /// <summary>SearchShareFile with an official creator and no keyword (A9: the creator page).</summary>
    CreatorPage,
    /// <summary>SearchShareFile with a keyword (A9, only when live search is on, LU1).</summary>
    Search,
}

/// <summary>
/// The public, non-cursor fields of one client list request (design §L.3.3: the list key is the method plus every
/// non-cursor field). Every value is a client-side picker value or an id the official side handed out earlier; no
/// player data is in here. <see cref="CreatorId"/> is an OFFICIAL avatar id (already unmapped).
/// <see cref="ClientCount"/> is the page size the client asked for (checker C3: the official count follows it).
/// </summary>
public sealed record OfficialListQuery(OfficialList List, uint Type = 0, int Rank = 0, int SubRank = 0, int SubType = 0,
    uint Tag = 0, int RecommendType = 0, ulong CreatorId = 0, string Keyword = "", int ClientCount = 12)
{
    /// <summary>The stock page sizes (checker C3, V ugcoff_endpoints §3.1).</summary>
    public static readonly int[] StockCounts = [5, 10, 12, 30];

    /// <summary>The official page size for this request: the client's count when it is a stock value, else 12.</summary>
    public int OfficialCount => StockCounts.Contains(ClientCount) ? ClientCount : 12;

    /// <summary>Key of the live list (all non-cursor fields, including the official page size: the official
    /// start/cursor positions depend on it).</summary>
    public string Key => $"{List}|{Type}|{Rank}|{SubRank}|{SubType}|{Tag}|{RecommendType}|{CreatorId}|{OfficialCount}|{Keyword}";

    /// <summary>True for the lists whose items are ShadowFileData.</summary>
    public bool IsShadowList => List is OfficialList.SystemRecommends or OfficialList.ShadowRank;
}

/// <summary>A slice of a live list: the official items (raw, as served; ids NOT yet mapped) at the requested offsets,
/// and whether the official list has no more items after them.</summary>
public sealed record OfficialSlice(IReadOnlyList<byte[]> Items, bool Exhausted);

/// <summary>The S3 object families the client GETs for official items (design §L.3.4, G1-G3).</summary>
public enum OfficialBlobFamily { SharePreview, ShareData, ShadowPreview, ShadowData, CreatorIcon }

/// <summary>One S3 object of an official item: family, the client's type (0 for icons) and the OFFICIAL id.</summary>
public sealed record OfficialBlob(OfficialBlobFamily Family, uint Type, ulong OfficialId);

/// <summary>What a local copy of an official item needs (design §L.3.5): the item as served and its Data as served
/// (gzip bytes, unchanged).</summary>
public sealed record OfficialCopySource(byte[] Item, byte[] Data);

/// <summary>The status-page view of the live workshop (no guest id, token, account name or address in it).</summary>
public sealed record OfficialGalleryStatus(bool Active, string State, IReadOnlyList<string> Lines);

/// <summary>
/// The extension point through which the local gallery shows the official workshop live (design §L.3.1, user decision
/// D5). It carries NO network types: <c>Cnr.Services</c> keeps "no outbound code"; the only implementation
/// (<c>Cnr.WorkshopLive</c>) is wired by the embedded host, and only when the loader handed over its HTTPS bridge. Every
/// method is a pure read of the official side; every write the client makes on an official item is answered locally by
/// <see cref="UgcApi"/> (D5.3). A method returns null (or an empty result) for "no official data now": the caller then
/// answers local-only, exactly as without a gallery. Implementations apply their own time budgets and never throw.
/// Ids passed in and handed out here are OFFICIAL ids; <see cref="OfficialIds"/> maps them for the client.
/// Disposing it closes whatever it holds open (the live workshop's guest game session); GameServer does so on stop.
/// </summary>
public interface IOfficialGallery : IAsyncDisposable
{
    /// <summary>Cheap check: settings, kill-switch markers, end of life and the circuit breaker allow live traffic now.</summary>
    bool IsActive { get; }

    /// <summary>The official items at [offset, offset + count) of a live list (fetching official pages in order as
    /// needed, within the request budget).</summary>
    Task<OfficialSlice?> ListAsync(OfficialListQuery query, int offset, int count, CancellationToken ct);

    /// <summary>ShareFileData of official ids: from the item cache, else one GetShareFile for the ids seen before. Unknown
    /// ids are simply absent.</summary>
    Task<IReadOnlyList<byte[]>> SharesAsync(IReadOnlyList<ulong> officialIds, CancellationToken ct);

    /// <summary>UserInfoData of official creators (GetUserInfoByIds for ids seen before).</summary>
    Task<IReadOnlyList<byte[]>> UserInfosAsync(IReadOnlyList<ulong> officialIds, CancellationToken ct);

    /// <summary>The GetShareFileVersionInfoResponse value of an official share, or null.</summary>
    Task<byte[]?> VersionInfoAsync(ulong officialId, bool increasing, uint cursor, int count, CancellationToken ct);

    /// <summary>An S3 object of an official item, served unchanged (disk cache first), or null (the caller answers 404).</summary>
    Task<byte[]?> BlobAsync(OfficialBlob blob, CancellationToken ct);

    /// <summary>The item and its Data for a local copy, or null. Never sends an official copy call.</summary>
    Task<OfficialCopySource?> CopySourceAsync(bool shadow, ulong officialId, CancellationToken ct);

    /// <summary>True when an official answer handed out share <paramref name="officialId"/> (this run or the persistent
    /// seen set); no traffic. Lets a RAW official id that the client kept from an unmapped suit config (polish tier 1, A1)
    /// be recognised: local ids are avatarId*100000+n (at least 1e12), so an id below 2^32 is never local.</summary>
    bool KnowsShare(ulong officialId);

    /// <summary>A cached official share (no traffic), or null.</summary>
    byte[]? CachedShare(ulong officialId);

    /// <summary>Cached official shares of a type (0 = any) whose name contains <paramref name="keyword"/> (no traffic):
    /// the keyword search while live search is off.</summary>
    IReadOnlyList<byte[]> CachedSharesMatching(uint type, string keyword, int max);

    /// <summary>The player used the workshop (any /api ugc call or UGC GET, own files included; embLIVE2 F2): moves the
    /// held session's idle clock only. Never opens a session, never sends; a no-op while live is off.</summary>
    void NoteUse();

    OfficialGalleryStatus Status();

    /// <summary>The status-page switch (writes or deletes the internal kill-switch marker).</summary>
    void SetPlayerSwitch(bool on);
}
