using System.Buffers.Binary;
using Cnr.Core;
using Cnr.Official;

namespace Cnr.WorkshopLive;

/// <summary>
/// <c>workshop-live/seen.bin</c> (design §L.3.3): the official share, shadow and avatar ids that an official answer
/// handed out, in this or an earlier process, so the gate's provenance rule still holds for ids the client remembers
/// across restarts (follows, Focus, chat links). Only <see cref="OfficialEvidence"/> adds to it, and only from official
/// answers. Ids only (no names, no content); at most <see cref="MaxPerKind"/> per kind (later ids are not remembered
/// across restarts). Format: "CNRSEEN1", then records {u8 kind (1 share, 2 shadow, 3 avatar), u8 type, u64 id} little
/// endian. Thread-safe; <see cref="Flush"/> writes atomically when something changed.
/// </summary>
public sealed class SeenIdsFile : ISeenIds
{
    public const string FileName = "seen.bin";
    public const int MaxPerKind = 50_000;
    private static readonly byte[] Magic = "CNRSEEN1"u8.ToArray();

    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<ulong, UserFileType> _shares = new();
    private readonly Dictionary<ulong, UserFileType> _shadows = new();
    private readonly HashSet<ulong> _avatars = new();
    private bool _dirty, _loaded;

    public SeenIdsFile(string dir) { _path = Path.Combine(dir, FileName); }

    public int Count { get { lock (_lock) { Load(); return _shares.Count + _shadows.Count + _avatars.Count; } } }

    public bool HasShare(ulong id, UserFileType? type)
    {
        lock (_lock) { Load(); return _shares.TryGetValue(id, out var t) && (type == null || t == type); }
    }

    public bool HasShadow(ulong id, UserFileType type) { lock (_lock) { Load(); return _shadows.TryGetValue(id, out var t) && t == type; } }
    public bool HasAvatar(ulong id) { lock (_lock) { Load(); return _avatars.Contains(id); } }

    public void AddShare(ulong id, UserFileType type) { lock (_lock) { Load(); if (_shares.Count < MaxPerKind && _shares.TryAdd(id, type)) _dirty = true; } }
    public void AddShadow(ulong id, UserFileType type) { lock (_lock) { Load(); if (_shadows.Count < MaxPerKind && _shadows.TryAdd(id, type)) _dirty = true; } }
    public void AddAvatar(ulong id) { lock (_lock) { Load(); if (_avatars.Count < MaxPerKind && _avatars.Add(id)) _dirty = true; } }

    /// <summary>Write the file when ids were added since the last write. Never throws.</summary>
    public void Flush()
    {
        byte[] bytes;
        lock (_lock)
        {
            if (!_dirty) return;
            int n = _shares.Count + _shadows.Count + _avatars.Count;
            bytes = new byte[Magic.Length + n * 10];
            Magic.CopyTo(bytes, 0);
            int p = Magic.Length;
            void Put(byte kind, UserFileType type, ulong id)
            {
                bytes[p] = kind; bytes[p + 1] = (byte)type;
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(p + 2), id);
                p += 10;
            }
            foreach (var (id, t) in _shares) Put(1, t, id);
            foreach (var (id, t) in _shadows) Put(2, t, id);
            foreach (var id in _avatars) Put(3, 0, id);
            _dirty = false;
        }
        try { LiveFiles.WriteAtomic(_path, bytes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("live", $"cannot write {FileName}: {e.Message}");
            lock (_lock) _dirty = true;
        }
    }

    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        byte[] b;
        try { if (!File.Exists(_path)) return; b = File.ReadAllBytes(_path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("live", $"cannot read {FileName}: {e.Message}"); return; }
        if (b.Length < Magic.Length || !b.AsSpan(0, Magic.Length).SequenceEqual(Magic) || (b.Length - Magic.Length) % 10 != 0)
        {
            Log.Warn("live", $"{FileName} is not in the expected format; starting with an empty set");
            return;
        }
        for (int p = Magic.Length; p < b.Length; p += 10)
        {
            byte kind = b[p], type = b[p + 1];
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(p + 2));
            if (id == 0) continue;
            switch (kind)
            {
                case 1 when type is >= 1 and <= 12 && _shares.Count < MaxPerKind: _shares.TryAdd(id, (UserFileType)type); break;
                case 2 when type is >= 1 and <= 12 && _shadows.Count < MaxPerKind: _shadows.TryAdd(id, (UserFileType)type); break;
                case 3 when _avatars.Count < MaxPerKind: _avatars.Add(id); break;
            }
        }
    }
}
