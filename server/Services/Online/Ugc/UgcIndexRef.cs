namespace Cnr.Services.Online.Ugc;

/// <summary>UGC counters kept in the account JSON; the files and their index live on disk (design §2.9).</summary>
public sealed class UgcIndexRef
{
    /// <summary>UserFileType -> next file index.</summary>
    public Dictionary<uint, uint> NextIndex { get; set; } = new();
    public ulong NextShareId { get; set; } = 1;
    public uint RewardScore { get; set; }
    public bool CustomUserIcon { get; set; }
}
