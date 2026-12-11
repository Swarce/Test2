using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Storage;

namespace Cnr.Tests;

/// <summary>AtomicFile recovery and cleanup, and AccountStore's behaviour when a save cannot be read or written.</summary>
public sealed class StorageTests
{
    private static readonly byte[] Good = "{\"ok\":1}"u8.ToArray();

    private static bool IsGood(byte[] d) => d.AsSpan().SequenceEqual(Good);

    [Fact]
    public void Read_recovers_from_a_garbage_main_file_through_the_newest_backup()
    {
        var dir = TestData.TempDir();
        var path = Path.Combine(dir, "save.json");
        AtomicFile.Write(path, Good);
        AtomicFile.Write(path, "garbage"u8.ToArray());     // rotates Good into .bak1
        Assert.Equal(Good, File.ReadAllBytes(path + ".bak1"));
        Assert.Equal(Good, AtomicFile.Read(path, IsGood));
        Assert.Null(AtomicFile.Read(Path.Combine(dir, "absent.json"), IsGood));
    }

    [Fact]
    public void A_failed_write_leaves_no_temp_file_and_keeps_the_previous_save()
    {
        var dir = TestData.TempDir();
        var path = Path.Combine(dir, "save.json");
        AtomicFile.Write(path, Good);
        AtomicFile.BeforeFlushForTests = _ => throw new IOException("synthetic: disk full");
        try { Assert.Throws<IOException>(() => AtomicFile.Write(path, "new"u8.ToArray())); }
        finally { AtomicFile.BeforeFlushForTests = null; }
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Assert.Equal(Good, File.ReadAllBytes(path));
    }

    [Fact]
    public void The_store_refuses_to_overwrite_a_save_it_cannot_read()
    {
        var dir = TestData.TempDir();
        var path = Path.Combine(dir, "accounts.json");
        File.WriteAllText(path, "not json");
        for (int i = 1; i <= AtomicFile.Backups; i++) File.WriteAllText($"{path}.bak{i}", "not json either");
        var e = Assert.Throws<InvalidOperationException>(() => new AccountStore(dir, new SystemClock()));
        Assert.Contains("refusing to overwrite", e.Message);
        Assert.Equal("not json", File.ReadAllText(path));
    }

    [Fact]
    public void The_store_reads_through_a_backup_and_removes_stale_temp_files()
    {
        var dir = TestData.TempDir();
        var first = new AccountStore(dir, new SystemClock());
        var acc = first.ForWorld("p1");
        first.AddOwned(acc.AccountId, OwnedKind.SystemSkin, 7);   // a second save, so .bak1 holds a good file
        var path = Path.Combine(dir, "accounts.json");
        File.WriteAllText(path, "{ truncated");
        var stale = Path.Combine(dir, "accounts.json.123-abc.tmp");
        File.WriteAllText(stale, "partial");

        var store = new AccountStore(dir, new SystemClock());
        Assert.NotNull(store.Get(acc.AccountId));
        Assert.False(File.Exists(stale));
    }

    /// <summary>The KBE-path writers log a failed save instead of throwing (a throw would drop the game connection with no
    /// reply); the change stays in memory.</summary>
    [Fact]
    public void Kbe_path_writes_survive_a_failed_save()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new SystemClock());
        Directory.CreateDirectory(Path.Combine(dir, "accounts.json"));   // every later rename onto it fails

        var acc = store.ForWorld("fresh");                                 // creates the account: a save
        Assert.True(store.SetEquippedWeapon(acc.AccountId, 0, 42, isSystem: true));
        Assert.Equal(42u, Assert.Single(store.Get(acc.AccountId)!.EquippedWeapons).WeaponId);
        Assert.True(store.ClearEquippedWeapon(acc.AccountId, 0));
        Assert.Empty(store.Get(acc.AccountId)!.EquippedWeapons);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    /// <summary>The /api login also survives a failed save: it answers with the account and its new token instead of a 500
    /// (which would lock the player out for as long as the disk stays full), and the next good save writes it.</summary>
    [Fact]
    public void Api_login_survives_a_failed_save_and_the_next_save_persists_it()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new SystemClock());
        var blocker = Path.Combine(dir, "accounts.json");
        Directory.CreateDirectory(blocker);                                 // every rename onto it fails (per store, no global hook)

        var acc = store.LoginOrCreate("api-user", "dev-1", 0, 0);
        Assert.NotEqual(0UL, acc.AccountId);
        Assert.False(string.IsNullOrEmpty(acc.Token));
        var again = store.LoginOrCreate("api-user", "dev-1", 0, 0);        // still answers, same account
        Assert.Equal(acc.AccountId, again.AccountId);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        Directory.Delete(blocker);
        Assert.True(store.AddOwned(again.AccountId, OwnedKind.SystemSkin, 7));   // the next successful save
        var reloaded = new AccountStore(dir, new SystemClock()).Get(again.AccountId);
        Assert.NotNull(reloaded);
        Assert.Equal(again.Token, reloaded!.Token);
    }
}
