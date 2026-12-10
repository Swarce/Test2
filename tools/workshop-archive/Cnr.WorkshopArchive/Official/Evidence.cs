namespace Cnr.WorkshopArchive.Official;

/// <summary>
/// What the official server itself has told this run (design §5.2 "Provenance"): share, shadow and avatar ids,
/// system tags and subTypes per type, and the paging positions (cursor + magicNumbers) each list answered with. Filled ONLY by
/// <see cref="ResponseParsers"/> from an <see cref="OfficialResponse"/> (which only <see cref="GatedTransport"/>
/// creates), and read by <see cref="SendGate"/>: every id, tag, subType and cursor the tool sends must be in here.
/// </summary>
public sealed class OfficialEvidence
{
    private readonly Dictionary<ulong, UserFileType> _shares = new();
    private readonly Dictionary<ulong, UserFileType> _shadows = new();
    private readonly HashSet<ulong> _avatars = new();
    private readonly HashSet<(UserFileType, uint)> _tags = new();
    private readonly HashSet<(UserFileType, int)> _subTypes = new();
    private readonly Dictionary<string, HashSet<long>> _positions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, long), ulong[]> _magic = new();

    public int ShareCount => _shares.Count;
    public int ShadowCount => _shadows.Count;
    public int AvatarCount => _avatars.Count;

    public bool HasShare(ulong id, UserFileType type) => _shares.TryGetValue(id, out var t) && t == type;
    public bool HasShare(ulong id) => _shares.ContainsKey(id);
    public bool HasShadow(ulong id, UserFileType type) => _shadows.TryGetValue(id, out var t) && t == type;
    public bool HasAvatar(ulong id) => _avatars.Contains(id);
    public bool HasTag(UserFileType type, uint tag) => _tags.Contains((type, tag));
    public bool HasSubType(UserFileType type, int subType) => _subTypes.Contains((type, subType));

    /// <summary>Page 1 (position 0) is always allowed; any other position must have been handed out by an answer
    /// to the same list key.</summary>
    public bool AllowsPosition(string listKey, long position) =>
        position == 0 || (_positions.TryGetValue(listKey, out var s) && s.Contains(position));

    /// <summary>GetShareFileRank's magicNumbers (design §5.2, §9.2; V, all.fds: request field 7, response field 3
    /// nextMagicNumbers): page 1 (position 0) sends none; a later page must echo exactly the nextMagicNumbers of the
    /// answer that handed out its cursor for the same list key (the newest such answer, if one cursor came twice).</summary>
    public bool MagicMatches(string listKey, long position, IReadOnlyList<ulong> magic)
    {
        if (position == 0) return magic.Count == 0;
        var expected = _magic.TryGetValue((listKey, position), out var m) ? m : [];
        return magic.SequenceEqual(expected);
    }

    internal void AddShare(ulong id, UserFileType type)
    {
        // The first type an answer gave for an id wins; a later different type is ignored (the gate then refuses a
        // path that names the other type).
        if (id != 0) _shares.TryAdd(id, type);
    }

    internal void AddShadow(ulong id, UserFileType type) { if (id != 0) _shadows.TryAdd(id, type); }
    internal void AddAvatar(ulong id) { if (id != 0) _avatars.Add(id); }
    internal void AddTag(UserFileType type, uint tag) => _tags.Add((type, tag));
    internal void AddSubType(UserFileType type, int subType) { if (subType != 0) _subTypes.Add((type, subType)); }

    internal void AddPosition(string listKey, long position, IReadOnlyList<ulong>? nextMagic = null)
    {
        if (position <= 0) return;
        if (!_positions.TryGetValue(listKey, out var s)) _positions[listKey] = s = new HashSet<long>();
        s.Add(position);
        _magic[(listKey, position)] = nextMagic is { Count: > 0 } ? nextMagic.ToArray() : [];
    }
}
