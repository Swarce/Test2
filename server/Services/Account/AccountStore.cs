using System.Text.Json;
using System.Text.Json.Serialization;
using Cnr.Core;
using Cnr.Services.Storage;

namespace Cnr.Services.Account;

public sealed class LocalAccount
{
    public ulong AccountId { get; set; }
    public ulong AvatarId { get; set; }
    public string AccountName { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string Token { get; set; } = "";
    public int Idp { get; set; }
    public int CountryCode { get; set; }
    public ulong CreateTime { get; set; }
    public ulong LastLoginTime { get; set; }

    // Owned items, persisted so a purchase survives relogin. The client adds a bought id to its in-memory
    // AvatarData on a buy result==200, but reloads AvatarData from the server at every login, so ownership has
    // to live here and be sent back in onConnectInitSuccessNew(datas). Each list is a set of ids (deduped on
    // insert). See AvatarDataBuilder for how these map onto the AvatarData protobuf fields.
    public List<uint> SystemWeapons { get; set; } = [];     // weapon ids
    public List<uint> SystemSkins { get; set; } = [];       // character/weapon skin ids (AvatarData.systemSkins)
    public List<uint> SystemArmors { get; set; } = [];      // armor ids
    public List<uint> SystemWeaponSkins { get; set; } = []; // weapon-skin ids (AvatarData.systemWeaponSkins)
    public List<uint> TexturePkgs { get; set; } = [];       // texture package ids
    public List<uint> WeaponEffects { get; set; } = [];     // weapon-effect ids (AvatarData.props.weaponEffects)

    // Equipped weapon loadout, ordered by slot. Unlike the owned lists this is positional: EquipWeaponRequest
    // carries a slot Index and the client renders the equipped list in slot order (AvatarData.equippeds.weapons).
    public List<EquippedWeapon> EquippedWeapons { get; set; } = [];
    public uint WeaponLimitNum { get; set; }                // unlocked weapon slots (0 = use EquipCodec default)

    // A MemberwiseClone is shallow, so the lists would be shared with the stored instance; clone them too so a
    // snapshot handed outside the lock cannot mutate (or be mutated by) the live account.
    public LocalAccount Snapshot()
    {
        var c = (LocalAccount)MemberwiseClone();
        c.SystemWeapons = [.. SystemWeapons];
        c.SystemSkins = [.. SystemSkins];
        c.SystemArmors = [.. SystemArmors];
        c.SystemWeaponSkins = [.. SystemWeaponSkins];
        c.TexturePkgs = [.. TexturePkgs];
        c.WeaponEffects = [.. WeaponEffects];
        // EquippedWeapon is a reference type, so clone each element (a shallow list copy would share them).
        c.EquippedWeapons = EquippedWeapons
            .Select(e => new EquippedWeapon { Slot = e.Slot, WeaponId = e.WeaponId, IsSystem = e.IsSystem })
            .ToList();
        return c;
    }
}

/// <summary>One equipped weapon in a loadout slot. Slot is the position the client sends in EquipWeaponRequest
/// and reads back positionally; IsSystem distinguishes a system (catalog) weapon from a custom one — it MUST be
/// true for a system weapon or the client's IsEquippedWeapon test fails and the weapon shows as not equipped.</summary>
public sealed class EquippedWeapon
{
    public int Slot { get; set; }
    public uint WeaponId { get; set; }
    public bool IsSystem { get; set; }
}

/// <summary>Which owned-item collection a purchase lands in.</summary>
public enum OwnedKind { SystemWeapon, SystemSkin, SystemArmor, SystemWeaponSkin, TexturePkg, WeaponEffect }

public sealed class AccountFile
{
    public int Version { get; set; } = 1;
    public ulong NextId { get; set; } = 10_000_001;
    public List<LocalAccount> Accounts { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AccountFile))]
internal sealed partial class AccountJson : JsonSerializerContext;

/// <summary>
/// Local accounts, one per device/visitor name. Stored in saves/accounts.json with atomic writes.
/// Offline there is one player per install, but the store does not assume it.
/// </summary>
public sealed class AccountStore
{
    private readonly string _path;
    private readonly IClock _clock;
    private readonly object _gate = new();
    private AccountFile _file;

    public AccountStore(string saveDir, IClock clock)
    {
        _path = Path.Combine(saveDir, "accounts.json");
        _clock = clock;
        var data = AtomicFile.Read(_path, d => TryParse(d) != null);
        _file = data != null ? TryParse(data)! : new AccountFile();
        if (data == null && File.Exists(_path))
            throw new InvalidOperationException($"{_path} exists but neither it nor its backups can be read; refusing to overwrite it");
        Log.Info("account", $"{_file.Accounts.Count} local account(s)");
    }

    private static AccountFile? TryParse(byte[] d)
    {
        try { return JsonSerializer.Deserialize(d, AccountJson.Default.AccountFile); }
        catch (JsonException) { return null; }
    }

    /// <summary>Find the account for this visitor (by account name, then device id) or create one.</summary>
    public LocalAccount LoginOrCreate(string accountName, string deviceId, int idp, int countryCode)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => accountName.Length > 0 && a.AccountName == accountName)
                   ?? _file.Accounts.FirstOrDefault(a => deviceId.Length > 0 && a.DeviceId == deviceId);
            // A visitor login with neither a name nor a device id: this is a single-player server, so keep using
            // the most recent account instead of starting over on every login.
            if (acc == null && accountName.Length == 0 && deviceId.Length == 0)
                acc = _file.Accounts.OrderByDescending(a => a.LastLoginTime).FirstOrDefault();
            var now = _clock.UnixSeconds();
            if (acc == null)
            {
                acc = new LocalAccount
                {
                    AccountId = _file.NextId++,
                    AccountName = accountName,
                    DeviceId = deviceId,
                    Idp = idp,
                    CountryCode = countryCode,
                    CreateTime = now,
                };
                acc.AvatarId = acc.AccountId; // one avatar per account
                _file.Accounts.Add(acc);
                Log.Info("account", $"created local account {acc.AccountId}");
            }
            acc.LastLoginTime = now;
            if (deviceId.Length > 0) acc.DeviceId = deviceId;
            acc.Token = NewToken();
            Save();
            return acc.Snapshot(); // callers read it outside the lock
        }
    }

    // A fresh session token (32 lowercase hex chars = 16 random bytes). Built from Guid.NewGuid, which is
    // cryptographically strong on .NET and backed by getrandom on every target we ship (the Linux desktop
    // host and the Android/bionic NativeAOT embedded build). It deliberately avoids
    // System.Security.Cryptography: the OpenSSL-backed RNG shim is absent on Android and aborts the process
    // on first use (device-confirmed: SIGABRT in InitializeOpenSSLShim). The token is a local session id for
    // an offline single-player server, so Guid-grade randomness is more than sufficient.
    private static string NewToken() => Guid.NewGuid().ToString("N"); // 32 lowercase hex chars

    public LocalAccount? ByToken(string token)
    {
        lock (_gate) return _file.Accounts.FirstOrDefault(a => a.Token.Length > 0 && a.Token == token)?.Snapshot();
    }

    /// <summary>
    /// Resolve the account to drive the KBE world for this baseapp login: by account name, else — since this is
    /// a single-player server — the most recently used one, else a fresh one. Returns a snapshot (the live list
    /// is mutated only under the lock by <see cref="AddOwned"/>). The returned <see cref="LocalAccount.AccountId"/>
    /// is the handle to pass back to AddOwned.
    /// </summary>
    public LocalAccount ForWorld(string accountName)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => accountName.Length > 0 && a.AccountName == accountName)
                   ?? _file.Accounts.OrderByDescending(a => a.LastLoginTime).FirstOrDefault();
            if (acc == null)
            {
                acc = new LocalAccount
                {
                    AccountId = _file.NextId++,
                    AccountName = accountName,
                    CreateTime = _clock.UnixSeconds(),
                    LastLoginTime = _clock.UnixSeconds(),
                };
                acc.AvatarId = acc.AccountId;
                _file.Accounts.Add(acc);
                Save();
                Log.Info("account", $"created local account {acc.AccountId} (world login)");
            }
            return acc.Snapshot();
        }
    }

    private static List<uint>? ListFor(LocalAccount a, OwnedKind kind) => kind switch
    {
        OwnedKind.SystemWeapon => a.SystemWeapons,
        OwnedKind.SystemSkin => a.SystemSkins,
        OwnedKind.SystemArmor => a.SystemArmors,
        OwnedKind.SystemWeaponSkin => a.SystemWeaponSkins,
        OwnedKind.TexturePkg => a.TexturePkgs,
        OwnedKind.WeaponEffect => a.WeaponEffects,
        _ => null,
    };

    /// <summary>
    /// Record that an account now owns an item (idempotent). Persists immediately so the purchase survives a
    /// crash or relogin. Returns true if the item was newly added. Unknown account id or kind is a no-op.
    /// </summary>
    public bool AddOwned(ulong accountId, OwnedKind kind, uint id)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            var list = acc != null ? ListFor(acc, kind) : null;
            if (list == null) return false;
            if (list.Contains(id)) return false;
            list.Add(id);
            Save();
            return true;
        }
    }

    /// <summary>Equip <paramref name="weaponId"/> into loadout slot <paramref name="slot"/> (replacing whatever
    /// was there), persisting immediately. Returns false only for an unknown account id. The caller verifies
    /// ownership before calling.</summary>
    public bool SetEquippedWeapon(ulong accountId, int slot, uint weaponId, bool isSystem)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (acc == null) return false;
            var e = acc.EquippedWeapons.FirstOrDefault(x => x.Slot == slot);
            if (e == null) { e = new EquippedWeapon { Slot = slot }; acc.EquippedWeapons.Add(e); }
            e.WeaponId = weaponId;
            e.IsSystem = isSystem;
            acc.EquippedWeapons.Sort((x, y) => x.Slot.CompareTo(y.Slot));
            Save();
            return true;
        }
    }

    /// <summary>Clear loadout slot <paramref name="slot"/>. Returns true if a weapon was removed.</summary>
    public bool ClearEquippedWeapon(ulong accountId, int slot)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (acc == null) return false;
            int n = acc.EquippedWeapons.RemoveAll(x => x.Slot == slot);
            if (n > 0) Save();
            return n > 0;
        }
    }

    /// <summary>A snapshot of the account by id (read outside the lock), or null if unknown.</summary>
    public LocalAccount? Get(ulong accountId)
    {
        lock (_gate) return _file.Accounts.FirstOrDefault(a => a.AccountId == accountId)?.Snapshot();
    }

    private void Save() => AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(_file, AccountJson.Default.AccountFile));
}
