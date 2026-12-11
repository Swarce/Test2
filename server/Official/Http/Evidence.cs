namespace Cnr.Official;

/// <summary>
/// What the official server itself has told this run (design §5.2 "Provenance"): share, shadow and avatar ids,
/// system tags and subTypes per type, and the paging positions (cursor + magicNumbers) each list answered with. Filled ONLY by
/// <see cref="ResponseParsers"/> from an <see cref="OfficialResponse"/> (which only <see cref="GatedTransport"/>
/// creates), and read by <see cref="SendGate"/>: every id, tag, subType and cursor the tool sends must be in here.
/// <para>With an <see cref="ISeenIds"/> (the phone's persistent seen sets, design §L.3.3) the share, shadow and avatar
/// ids are also looked up in, and added to, that store; tags, subTypes and positions stay per process.</para>
/// </summary>
public sealed class OfficialEvidence(ISeenIds? seen = null)
{
    private readonly Dictionary<ulong, UserFileType> _shares = new();
    private readonly Dictionary<ulong, UserFileType> _shadows = new();
    private readonly HashSet<ulong> _avatars = new();
    private readonly HashSet<(UserFileType, uint)> _tags = new();
    private readonly HashSet<(UserFileType, int)> _subTypes = new();
    private readonly Dictionary<string, HashSet<long>> _positions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, long), ulong[]> _magic = new();

    // Thread-safe (the phone's live gallery reads and parses on several requests at once): one lock around every access.
    private readonly object _lock = new();

    public int ShareCount { get { lock (_lock) return _shares.Count; } }
    public int ShadowCount { get { lock (_lock) return _shadows.Count; } }
    public int AvatarCount { get { lock (_lock) return _avatars.Count; } }

    public bool HasShare(ulong id, UserFileType type)
    {
        lock (_lock) return _shares.TryGetValue(id, out var t) ? t == type : seen?.HasShare(id, type) == true;
    }

    public bool HasShare(ulong id) { lock (_lock) return _shares.ContainsKey(id) || seen?.HasShare(id, null) == true; }

    public bool HasShadow(ulong id, UserFileType type)
    {
        lock (_lock) return _shadows.TryGetValue(id, out var t) ? t == type : seen?.HasShadow(id, type) == true;
    }

    public bool HasAvatar(ulong id) { lock (_lock) return _avatars.Contains(id) || seen?.HasAvatar(id) == true; }
    public bool HasTag(UserFileType type, uint tag) { lock (_lock) return _tags.Contains((type, tag)); }
    public bool HasSubType(UserFileType type, int subType) { lock (_lock) return _subTypes.Contains((type, subType)); }

    /// <summary>Page 1 (position 0) is always allowed; any other position must have been handed out by an answer
    /// to the same list key.</summary>
    public bool AllowsPosition(string listKey, long position)
    {
        lock (_lock) return position == 0 || (_positions.TryGetValue(listKey, out var s) && s.Contains(position));
    }

    /// <summary>The A8 (GetShareFileVersionInfo) first-page cursor: the client opens the version panel with cursorId
    /// 0xFFFFFFFF and isIncreasing false (<c>UGCPreviewWindow::ShowDetailPanel</c> 0x2F8ABFC; polish tier 1, A4). The
    /// cursor is a version bound ("below the newest"), so that value is the history's first page, like position 0 of a
    /// list.</summary>
    public const long VersionFirstPage = 0xFFFFFFFF;

    /// <summary>The paging key of one share's version history in one direction.</summary>
    public static string VersionKey(ulong shareId, bool increasing) => $"A8|{shareId}|{(increasing ? 1 : 0)}";

    /// <summary>A8 cursors: 0, the decreasing first page 0xFFFFFFFF, or a version an earlier A8 answer listed for the
    /// same share (in either direction).</summary>
    public bool AllowsVersionCursor(ulong shareId, bool increasing, long cursor)
        => (!increasing && cursor == VersionFirstPage) || AllowsPosition(VersionKey(shareId, increasing), cursor);

    /// <summary>Record the versions an A8 answer listed as later cursors of that share (both directions).</summary>
    internal void AddVersions(ulong shareId, IEnumerable<uint> versions)
    {
        foreach (var v in versions)
        {
            AddPosition(VersionKey(shareId, false), v);
            AddPosition(VersionKey(shareId, true), v);
        }
    }

    /// <summary>GetShareFileRank's magicNumbers (design §5.2, §9.2; V, all.fds: request field 7, response field 3
    /// nextMagicNumbers): page 1 (position 0) sends none; a later page must echo exactly the nextMagicNumbers of the
    /// answer that handed out its cursor for the same list key (the newest such answer, if one cursor came twice).</summary>
    public bool MagicMatches(string listKey, long position, IReadOnlyList<ulong> magic)
    {
        if (position == 0) return magic.Count == 0;
        lock (_lock)
        {
            var expected = _magic.TryGetValue((listKey, position), out var m) ? m : [];
            return magic.SequenceEqual(expected);
        }
    }

    internal void AddShare(ulong id, UserFileType type)
    {
        // The first type an answer gave for an id wins; a later different type is ignored (the gate then refuses a
        // path that names the other type).
        lock (_lock) if (id != 0 && _shares.TryAdd(id, type)) seen?.AddShare(id, type);
    }

    internal void AddShadow(ulong id, UserFileType type) { lock (_lock) if (id != 0 && _shadows.TryAdd(id, type)) seen?.AddShadow(id, type); }
    internal void AddAvatar(ulong id) { lock (_lock) if (id != 0 && _avatars.Add(id)) seen?.AddAvatar(id); }
    internal void AddTag(UserFileType type, uint tag) { lock (_lock) _tags.Add((type, tag)); }
    internal void AddSubType(UserFileType type, int subType) { lock (_lock) if (subType != 0) _subTypes.Add((type, subType)); }

    internal void AddPosition(string listKey, long position, IReadOnlyList<ulong>? nextMagic = null)
    {
        if (position <= 0) return;
        lock (_lock)
        {
            if (!_positions.TryGetValue(listKey, out var s)) _positions[listKey] = s = new HashSet<long>();
            s.Add(position);
            _magic[(listKey, position)] = nextMagic is { Count: > 0 } ? nextMagic.ToArray() : [];
        }
    }
}

/// <summary>
/// The phone's persistent seen-id sets (design §L.3.3; the file store is part c, <c>workshop-live/seen.bin</c>): share,
/// shadow and avatar ids that an official answer handed out in this or an earlier process. Only
/// <see cref="OfficialEvidence"/> writes to it, and only from official answers, so the gate's provenance rule still
/// holds for ids the client remembers across restarts. <c>type == null</c> in <see cref="HasShare"/> means any type.
/// </summary>
public interface ISeenIds
{
    bool HasShare(ulong id, UserFileType? type);
    bool HasShadow(ulong id, UserFileType type);
    bool HasAvatar(ulong id);
    void AddShare(ulong id, UserFileType type);
    void AddShadow(ulong id, UserFileType type);
    void AddAvatar(ulong id);
}
