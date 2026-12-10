namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The UGC index kept in the account JSON (online-full.md §3.9): counters plus the small per-item metadata the login and the
/// /api answers need (file rows with their property blobs, shares, shadows, follows, votes, bytes-storage details). The
/// content bytes themselves (uploaded files, share and shadow snapshots, previews, bytes-storage contents) never live
/// here: they are blobs on disk in <see cref="UgcStore"/>. Keeping the index in the account JSON makes every change
/// atomic with the account (one lock, one save) and lets the login emit AvatarData 8 without a disk read. Bounded by the
/// UGC slot limits (<see cref="UgcRules"/>). Expected; to be confirmed on a device.
/// </summary>
public sealed class UgcIndexRef
{
    /// <summary>UserFileType -> next file index the server hands out (starts at 1, never reused; UgcItemData.nextId).</summary>
    public Dictionary<uint, uint> NextIndex { get; set; } = new();
    public ulong NextShareId { get; set; } = 1;
    public uint RewardScore { get; set; }
    public bool CustomUserIcon { get; set; }
    /// <summary>AvatarInfo.iconMD5 while the player's icon is a custom one (iconId &lt; 0): the MD5-hex of the bytes served
    /// at <c>Show/UserFileUserIcon/&lt;avatarId&gt;</c>. "" otherwise.</summary>
    public string UserIconMd5 { get; set; } = "";
    public List<UgcFile> Files { get; set; } = [];
    public List<UgcShare> Shares { get; set; } = [];
    public List<UgcShadow> Shadows { get; set; } = [];
    public ulong NextShadowId { get; set; } = 1;
    public List<UgcFollow> Follows { get; set; } = [];
    /// <summary>shareId -> the score the player gave it (RateShareFile).</summary>
    public Dictionary<ulong, int> Rated { get; set; } = new();
    /// <summary>UserFileType -> the share the player recommends for that type (one per type).</summary>
    public Dictionary<uint, ulong> Recommended { get; set; } = new();
    /// <summary>Battle-season map votes of <see cref="VoteWeek"/>.</summary>
    public List<ulong> Votes { get; set; } = [];
    public uint VoteWeek { get; set; }
    public bool VoteScored { get; set; }
    /// <summary>bytes-storage keyed contents (key "palette"): key -> counter + details by index.</summary>
    public Dictionary<string, UgcKeyedStore> Keys { get; set; } = new();
    /// <summary>bytes-storage path contents (homeland layout files): path -> detail.</summary>
    public Dictionary<string, UgcBlobMeta> Paths { get; set; } = new();
    /// <summary>Live workshop (design §L.3.5/§L.3.6): mapped official share / shadow id -> how many local copies the
    /// player made of it (added to the served downloads). Ratings, recommends and follows of official items use the
    /// maps above, keyed by the mapped id.</summary>
    public Dictionary<ulong, uint> OfficialDownloads { get; set; } = new();
}

/// <summary>One own file (UserFileData + its property blob). The content is on disk (files/&lt;type&gt;/&lt;index&gt;.gz).</summary>
public sealed class UgcFile
{
    public uint Type { get; set; }
    public uint Index { get; set; }
    public string Name { get; set; } = "";
    /// <summary>MD5-hex of the gunzipped content ("" while the file has no content); what the client compares.</summary>
    public string Md5 { get; set; } = "";
    /// <summary>MD5-hex of the content exactly as stored (the bytes the GET routes serve).</summary>
    public string RawMd5 { get; set; } = "";
    /// <summary>Content length as uploaded (gzip).</summary>
    public int Size { get; set; }
    public bool HasContent { get; set; }
    /// <summary>True for a copy of a share or shadow (UserFileData.isDownloaded).</summary>
    public bool IsDownloaded { get; set; }
    public ulong CreateTime { get; set; }
    public ulong UpdateTime { get; set; }
    /// <summary>CheckStatus: NotChecked 0, Checking 1, Checked 2.</summary>
    public int CheckStatus { get; set; }
    public string CheckResult { get; set; } = "";
    public string Description { get; set; } = "";
    public ulong ShareId { get; set; }
    public uint ShareVersion { get; set; }
    public bool IsShareUpdatable { get; set; }
    public ulong SuitId { get; set; }
    /// <summary>The XxxProperty bytes (initProperty, then the KBE write-through); emitted in AvatarData 8.</summary>
    public byte[] Property { get; set; } = [];
    /// <summary>A local copy of an official item (design §L.3.5): the mapped share / shadow id it was copied from (0 for
    /// everything else) and that share's version at the time.</summary>
    public ulong CopiedFrom { get; set; }
    public uint CopiedVersion { get; set; }
}

/// <summary>One share of an own file (the local gallery). Snapshot content on disk (share/&lt;id&gt;.gz / .preview).</summary>
public sealed class UgcShare
{
    public ulong ShareId { get; set; }
    public uint Type { get; set; }
    public uint Index { get; set; }
    public uint Version { get; set; }
    public string Name { get; set; } = "";
    public string EditVersion { get; set; } = "";
    public string Detail { get; set; } = "";
    public List<uint> SystemTags { get; set; } = [];
    public bool IsShareMould { get; set; }
    public ulong CreateTime { get; set; }
    public ulong UpdateTime { get; set; }
    public string PreviewMd5 { get; set; } = "";
    public int Size { get; set; }
    public uint Downloads { get; set; }
    public uint Views { get; set; }
    public uint Reviews { get; set; }
    public int ScoreSum { get; set; }
    public uint Recommends { get; set; }
    public uint CouponPrice { get; set; }
    public byte[] Property { get; set; } = [];
    public List<UgcShareVersion> History { get; set; } = [];
}

public sealed class UgcShareVersion
{
    public uint Version { get; set; }
    public string Info { get; set; } = "";
    public ulong CreateTime { get; set; }
}

/// <summary>A custom-mode room snapshot of an own map (AddShadowFile). Content on disk (shadow/&lt;id&gt;.gz).</summary>
public sealed class UgcShadow
{
    public ulong ShadowId { get; set; }
    public uint Type { get; set; }
    public uint Index { get; set; }
    public ulong ShareId { get; set; }
    public uint ShareVersion { get; set; }
    public string Name { get; set; } = "";
    public string ContentMd5 { get; set; } = "";
    public int Size { get; set; }
    public ulong CreateTime { get; set; }
    public byte[] Property { get; set; } = [];
}

public sealed class UgcFollow
{
    /// <summary>UserFollowType: Content 1, Author 2.</summary>
    public uint Type { get; set; }
    public ulong FollowId { get; set; }
    public uint SubType { get; set; }
}

/// <summary>bytes-storage keyed store: ContentSummary{counter, details}.</summary>
public sealed class UgcKeyedStore
{
    public uint Counter { get; set; }
    public Dictionary<uint, UgcBlobMeta> Details { get; set; } = new();
}

/// <summary>bytes-storage ContentDetail / Detail: times, SHA1-hex of the content as received, size.</summary>
public sealed class UgcBlobMeta
{
    public ulong CreateTime { get; set; }
    public ulong UpdateTime { get; set; }
    public string Hash { get; set; } = "";
    public int Size { get; set; }
}
