using System.Buffers.Binary;
using Cnr.Official;
using Cnr.WorkshopLive;

namespace Cnr.Tests.Workshop;

/// <summary>
/// <c>workshop-live/seen.bin</c> (design §L.3.3): the round trip, every rejected file shape (an empty set, never a
/// crash), the records that are skipped, the per-kind cap and the re-dirty after a failed write. Synthetic ids only.
/// </summary>
public sealed class SeenIdsFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cnr-seenids-test-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Magic = "CNRSEEN1"u8.ToArray();

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); else if (File.Exists(_dir)) File.Delete(_dir); }
        catch (IOException) { }
    }

    private string FilePath => Path.Combine(_dir, SeenIdsFile.FileName);

    private static byte[] Record(byte kind, byte type, ulong id)
    {
        var r = new byte[10];
        r[0] = kind; r[1] = type;
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(2), id);
        return r;
    }

    private void WriteFile(params byte[][] parts)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(FilePath, parts.SelectMany(p => p).ToArray());
    }

    [Fact]
    public void Ids_survive_a_restart_with_their_types()
    {
        var s = new SeenIdsFile(_dir);
        s.AddShare(1001, UserFileType.Weapon);
        s.AddShadow(2001, UserFileType.Map);
        s.AddAvatar(3001);
        s.Flush();
        Assert.Equal(Magic.Length + 3 * 10, new FileInfo(FilePath).Length);

        var again = new SeenIdsFile(_dir);
        Assert.Equal(3, again.Count);
        Assert.True(again.HasShare(1001, UserFileType.Weapon));
        Assert.True(again.HasShare(1001, null));
        Assert.False(again.HasShare(1001, UserFileType.Skin));
        Assert.True(again.HasShadow(2001, UserFileType.Map));
        Assert.False(again.HasShadow(2001, UserFileType.Weapon));
        Assert.True(again.HasAvatar(3001));
        Assert.False(again.HasAvatar(1001));
    }

    [Fact]
    public void Nothing_is_written_when_nothing_was_added()
    {
        var s = new SeenIdsFile(_dir);
        s.Flush();
        Assert.False(File.Exists(FilePath));
        s.AddAvatar(7);
        s.Flush();
        Assert.True(File.Exists(FilePath));
        File.Delete(FilePath);
        s.AddAvatar(7);                                      // already known: not dirty
        s.Flush();
        Assert.False(File.Exists(FilePath));
    }

    public static TheoryData<string, byte[]> BadFiles => new()
    {
        { "empty", [] },
        { "truncated magic", "CNRSEE"u8.ToArray() },
        { "wrong magic", "CNRSEEN2"u8.ToArray().Concat(Record(1, 1, 5)).ToArray() },
        { "length not a multiple of 10", Magic.Concat(Record(1, 1, 5)).Concat(new byte[] { 1, 2, 3 }).ToArray() },
        { "a truncated record", Magic.Concat(Record(1, 1, 5).Take(9)).ToArray() },
    };

    [Theory]
    [MemberData(nameof(BadFiles))]
    public void A_file_in_the_wrong_format_gives_an_empty_set_and_is_replaced_on_the_next_write(string what, byte[] bytes)
    {
        WriteFile(bytes);
        var s = new SeenIdsFile(_dir);
        Assert.True(s.Count == 0, what);
        Assert.False(s.HasShare(5, null), what);
        s.AddShare(9, UserFileType.Skin);
        s.Flush();
        Assert.True(new SeenIdsFile(_dir).HasShare(9, UserFileType.Skin), what);
        Assert.Equal(Magic.Length + 10, new FileInfo(FilePath).Length);
    }

    [Fact]
    public void Bad_records_are_skipped_and_the_good_ones_kept()
    {
        WriteFile(Magic,
            Record(1, 1, 0),            // id 0
            Record(1, 0, 11),           // share type 0
            Record(1, 13, 12),          // share type above 12
            Record(2, 0, 13),           // shadow type 0
            Record(2, 13, 14),          // shadow type above 12
            Record(4, 1, 15),           // unknown kind
            Record(0, 1, 16),           // unknown kind
            Record(1, 12, 21),          // good: Sticker share
            Record(2, 3, 22),           // good: Map shadow
            Record(3, 0, 23),           // good: avatar (type ignored)
            Record(3, 99, 24));         // good: avatar (type ignored)
        var s = new SeenIdsFile(_dir);
        Assert.Equal(4, s.Count);
        Assert.True(s.HasShare(21, UserFileType.Sticker));
        Assert.True(s.HasShadow(22, UserFileType.Map));
        Assert.True(s.HasAvatar(23));
        Assert.True(s.HasAvatar(24));
        foreach (ulong id in new ulong[] { 0, 11, 12, 15, 16 }) Assert.False(s.HasShare(id, null), id.ToString());
        Assert.False(s.HasAvatar(15));
        Assert.False(s.HasAvatar(16));
    }

    [Fact]
    public void At_most_MaxPerKind_ids_of_a_kind_are_loaded_and_added()
    {
        int n = SeenIdsFile.MaxPerKind + 5;
        var bytes = new byte[Magic.Length + n * 10];
        Magic.CopyTo(bytes, 0);
        for (int i = 0; i < n; i++) Record(3, 0, (ulong)i + 1).CopyTo(bytes, Magic.Length + i * 10);
        WriteFile(bytes);
        var s = new SeenIdsFile(_dir);
        Assert.Equal(SeenIdsFile.MaxPerKind, s.Count);
        Assert.True(s.HasAvatar((ulong)SeenIdsFile.MaxPerKind));
        Assert.False(s.HasAvatar((ulong)SeenIdsFile.MaxPerKind + 1));
        s.AddAvatar(1_000_000_000);                          // the avatar set is full
        Assert.False(s.HasAvatar(1_000_000_000));
        s.AddShare(1_000_000_000, UserFileType.Weapon);      // the share set is not
        Assert.True(s.HasShare(1_000_000_000, UserFileType.Weapon));
    }

    [Fact]
    public void A_failed_write_keeps_the_ids_dirty_and_the_next_flush_writes_them()
    {
        // the folder cannot be created: a plain file sits where it should be
        File.WriteAllBytes(_dir, [1]);
        var s = new SeenIdsFile(_dir);
        s.AddShare(4242, UserFileType.Armor);
        s.Flush();                                           // logs, never throws
        Assert.True(File.Exists(_dir));
        File.Delete(_dir);
        s.Flush();                                           // nothing new was added, but the failed write re-dirtied
        Assert.True(new SeenIdsFile(_dir).HasShare(4242, UserFileType.Armor));
    }
}
