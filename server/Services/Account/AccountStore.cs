using System.Text.Json;
using System.Text.Json.Serialization;
using Cnr.Core;
using Cnr.Services.Online.Common;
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
    // Weapon-effect counts (effectId -> count), summed from reqBuyWeaponEffect's num the way the client adds them in-session.
    // An owned effect missing here (a save written before counts were kept) counts 1, as AvatarData always sent before.
    public Dictionary<uint, uint> WeaponEffectCounts { get; set; } = new();

    // Equipped weapon loadout, ordered by slot. Unlike the owned lists this is positional: EquipWeaponRequest
    // carries a slot Index and the client renders the equipped list in slot order (AvatarData.equippeds.weapons).
    public List<EquippedWeapon> EquippedWeapons { get; set; } = [];
    public uint WeaponLimitNum { get; set; }                // unlocked weapon slots (0 = use EquipCodec default)

    // Avatar profile, persisted so every change the client makes locally on a 200 reply comes back at the next login
    // (the client reloads it all from the server). Every field defaults so a save written before these existed loads
    // unchanged. See AvatarProfileHandlers / AvatarDataBuilder for the wire side.
    public string Nickname { get; set; } = "";              // "" = not renamed yet: AvatarProfileCodec.DisplayName gives the default
    public string Introduction { get; set; } = "";          // signature (property 11)
    public int IconId { get; set; }                         // property 10
    public int IconFrameId { get; set; }                    // property 9; also listed in UserIconFrames (AvatarData field 16)
    public int ChatBubbleId { get; set; }                   // EquippedData.chatBubbleId (field 6)
    public Dictionary<uint, uint> Records { get; set; } = new(); // AvatarData.records (field 4); key 10 is never stored
    public uint NickNameCards { get; set; }                 // AvatarPropsData.nickNameCard (field 2)
    public List<uint> UserIconFrames { get; set; } = [];    // frames the player equipped (AvatarData.userIconFrames, field 16)
    public List<uint> ChatBubbles { get; set; } = [];       // bubbles the player equipped (AvatarData.chatBubbles, field 18)
    public List<UserFlag> UserFlags { get; set; } = [];     // OperateUserFlagsRequest state; emitted at login as LoginExtraData.clientRecord
    // The period the stored daily (FlagType 1) / weekly (FlagType 2) flags belong to: the unix second of that UTC day's
    // 00:00 / that week's Monday 00:00 (Periods.DayStart / WeekStart). 0 (a save written before these
    // existed) never matches a real period, so such flags count as stale: the next daily/weekly write clears them first
    // and the login does not emit them, which is what the client itself does with a stale bucket.
    public ulong DailyFlagsStamp { get; set; }
    public ulong WeeklyFlagsStamp { get; set; }

    // UGC slot limits the player unlocked or expanded through NewExtendUgcItemLimitRequest (UserFileType -> limit).
    // A type missing here has limit 0 (locked). Emitted at login as AvatarData.ugcItems (field 8) for the seeded types.
    public Dictionary<uint, uint> UgcLimits { get; set; } = new();

    // System-weapon levels the client set through reqBuySystemWeapon(id, lv, ...) (buy = 1, upgrade = the target level).
    // weaponId -> highest level seen; a weapon missing here uses its config minimum (WeaponExtraData.level, field 2).
    public Dictionary<uint, uint> WeaponLevels { get; set; } = new();

    // Wave 6 store state. System-weapon grades the client raised through reqUpgradeWeaponGrade (weaponId -> grade; a weapon
    // missing here uses its config defaultGrade, WeaponExtraData.grade field 1). The inlay card in each weapon slot
    // (reqEquippedWeaponInlayCard), so reqUnEquippedWeaponInlayCard can name the card it returns; persisted, not emitted
    // at login yet. Equipped system-weapon skins (reqEquippedSystemWeaponSkin), most recent last; persisted, not emitted
    // yet (needs the skin -> weapon config table).
    public Dictionary<uint, uint> SystemWeaponGrades { get; set; } = new();
    public List<WeaponInlayCard> WeaponInlayCards { get; set; } = [];
    public List<uint> EquippedWeaponSkins { get; set; } = [];

    // The player's own finished matches (CompetitionResultRequest), newest last, bounded to MatchHistory.Max. The profile
    // and leaderboard answers and AvatarData.achievements (field 5) are aggregated from it. NextMatchId numbers the
    // records (the local battleId the battle-result list pages by).
    public List<MatchRecord> MatchHistory { get; set; } = [];
    public ulong NextMatchId { get; set; } = 1;

    // Running per-mode totals (GameMode -> counters, AllMode 0 excluded), raised once per newly recorded match and never
    // trimmed, so AvatarData.achievements (field 5) and the alias 42 push keep counting past MatchHistory.Max. null in a
    // save written before they existed: seeded once from MatchHistory at the next recorded match, and until then the
    // readers fall back to the history (MatchHistory.ModeTotalsOf), so an old save reads exactly as before.
    public Dictionary<uint, ModeCounters>? ModeCounters { get; set; }

    // Daily login rewards (research R-4): the four values the client keeps for its 30-day sign-in panel, in the client's
    // own units. LoginsLastReceivedDate = unix second of UTC 00:00 of the day of the last claim (0 = never); LoginsCount =
    // claims in the current month (0..30); LoginsYear / LoginsMonth = the UTC year / month (1..12) they belong to (0 in a
    // save written before these existed, which PlayerLogins.Normalize turns into the current month with count 0, exactly
    // what the client's own LocallyRefreshPlayerLogins does). Sent at login as alias 87 onSyncPlayerLogins.
    public uint LoginsLastReceivedDate { get; set; }
    public uint LoginsCount { get; set; }
    public uint LoginsYear { get; set; }
    public uint LoginsMonth { get; set; }

    // Weapon-grade upgrade materials, persisted so what the client adds and spends in-session comes back at login as
    // AvatarPropsData.weaponGradeStones (field 16) and weaponGradeCores (field 15, coreId -> count). Raised by the daily
    // login rewards (types 28 / 32), lowered by a successful reqUpgradeWeaponGrade (the client deducts the same amounts).
    public uint WeaponGradeStones { get; set; }
    public Dictionary<uint, uint> WeaponGradeCores { get; set; } = new();

    // Store families bought through CommonRequests (StoreCommonHandlers). Each list is a set of ids (deduped
    // on insert) and comes back at login as the AvatarData field named; every field is written only when non-empty, so a
    // save written before these existed loads with empty lists and logs in with unchanged AvatarData bytes.
    public List<uint> CharacterItems { get; set; } = [];       // BuyCharacterItemRequest (AvatarData.characterItems, 24)
    public List<uint> FlyEffects { get; set; } = [];           // ActiveFlyEffectRequest (AvatarData.flyEffects, 21)
    public List<uint> MutationMonsterItems { get; set; } = []; // BuyMutationMonsterRequest (AvatarData.mutationMonsterItems, 23)
    // UnlockOrUpgradeSurvivalPropsRequest (AvatarData.survivalModeProps, 26): guards 3 / gliders 4 / diveEffects 5 are
    // id sets; strategy tools are SurvivalModeProps.strategyTools (field 1, id -> StrategyTool.level). The level is the
    // number of unlock/upgrade calls (first = 1); what a level means in survival mode is inferred, to be confirmed on a
    // device. It never goes down.
    public List<uint> SurvivalGuards { get; set; } = [];
    public List<uint> SurvivalGliders { get; set; } = [];
    public List<uint> SurvivalDiveEffects { get; set; } = [];
    public Dictionary<uint, uint> SurvivalStrategyTools { get; set; } = new();
    // Equipped character item (ModifyEquippedCharacterItemRequest; EquippedData.characterItemId, field 9) and fly effect
    // (EquipFlyEffectRequest; EquippedData.flyEffectId, field 7). 0 = none (omitted at login).
    public uint CharacterItemId { get; set; }
    public uint FlyEffectId { get; set; }
    // Equipped mutation-monster items (ModifyEquippedMutationMonsterRequest.itemIds, the whole list each time;
    // EquippedData.mutationMonsterIds, field 8, packed). Empty = none (omitted at login).
    public List<uint> EquippedMutationMonsters { get; set; } = [];

    // The offline online/avatar system (battle pass, events, cosmetics, homeland, guild, mail, ...): one JSON object,
    // every member defaulting, migrated at world login (OnlineMigration). A save written before it existed loads with an
    // empty state.
    public OnlineState Online { get; set; } = new();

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
        c.WeaponEffectCounts = new Dictionary<uint, uint>(WeaponEffectCounts);
        // EquippedWeapon is a reference type, so clone each element (a shallow list copy would share them).
        c.EquippedWeapons = EquippedWeapons
            .Select(e => new EquippedWeapon { Slot = e.Slot, WeaponId = e.WeaponId, IsSystem = e.IsSystem })
            .ToList();
        c.Records = new Dictionary<uint, uint>(Records);
        c.UserIconFrames = [.. UserIconFrames];
        c.ChatBubbles = [.. ChatBubbles];
        c.UgcLimits = new Dictionary<uint, uint>(UgcLimits);
        c.UserFlags = UserFlags.Select(f => new UserFlag { FlagType = f.FlagType, Key = f.Key, Value = f.Value }).ToList();
        c.WeaponLevels = new Dictionary<uint, uint>(WeaponLevels);
        c.SystemWeaponGrades = new Dictionary<uint, uint>(SystemWeaponGrades);
        c.WeaponInlayCards = WeaponInlayCards.Select(x => x.Clone()).ToList();
        c.EquippedWeaponSkins = [.. EquippedWeaponSkins];
        c.MatchHistory = MatchHistory.Select(m => m.Clone()).ToList();
        c.ModeCounters = ModeCounters?.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        c.WeaponGradeCores = new Dictionary<uint, uint>(WeaponGradeCores);
        c.CharacterItems = [.. CharacterItems];
        c.FlyEffects = [.. FlyEffects];
        c.MutationMonsterItems = [.. MutationMonsterItems];
        c.SurvivalGuards = [.. SurvivalGuards];
        c.SurvivalGliders = [.. SurvivalGliders];
        c.SurvivalDiveEffects = [.. SurvivalDiveEffects];
        c.SurvivalStrategyTools = new Dictionary<uint, uint>(SurvivalStrategyTools);
        c.EquippedMutationMonsters = [.. EquippedMutationMonsters];
        c.Online = Online.Clone(); // JSON round trip (deep copy) through the source-generated context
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

/// <summary>One custom user flag as the client last set it through OperateUserFlagsRequest (flagType 0 permanent,
/// 1 daily, 2 weekly; key; value). Stored as the resulting state, upserted by (FlagType, Key) and deleted on a
/// Remove, so the list stays bounded by the number of distinct flags.</summary>
public sealed class UserFlag
{
    public int FlagType { get; set; }
    public int Key { get; set; }
    public long Value { get; set; }
}

/// <summary>One inlay card in a weapon slot, as reqEquippedWeaponInlayCard(isSystem, weaponId, cardId, index) set it.</summary>
public sealed class WeaponInlayCard
{
    public bool IsSystem { get; set; }
    public uint WeaponId { get; set; }
    public int Index { get; set; }
    public uint CardId { get; set; }

    public WeaponInlayCard Clone() => (WeaponInlayCard)MemberwiseClone();
}

/// <summary>
/// One finished match as the client reported it in CompetitionResultRequest.result (CompetitionResult field numbers in
/// <see cref="Kbe.ResultCodec"/>). CreateTime is the client's own value (0 when it sent none); RecordedAt is the server
/// time it was first seen. Id is the local battle id (monotonic per account).
/// </summary>
public sealed class MatchRecord
{
    public ulong Id { get; set; }
    public uint Mode { get; set; }              // GameMode
    public string MapName { get; set; } = "";
    public bool IsWin { get; set; }
    public uint Kills { get; set; }
    public uint HeadShots { get; set; }
    public uint Assists { get; set; }
    public uint MaxKill { get; set; }
    public uint Deaths { get; set; }
    public uint Damage { get; set; }
    public uint Hurt { get; set; }
    public ulong CreateTime { get; set; }
    public uint LastTime { get; set; }          // match length (seconds, inferred)
    public uint Rating { get; set; }            // GameRatingTag
    public bool IsAIBattle { get; set; }
    public bool IsMvp { get; set; }
    public ulong RecordedAt { get; set; }

    /// <summary>The time shown for this match: the client's createTime, else when the server recorded it.</summary>
    [JsonIgnore] public ulong ShownTime => CreateTime != 0 ? CreateTime : RecordedAt;

    public MatchRecord Clone() => (MatchRecord)MemberwiseClone();
}

/// <summary>The running totals of one GameMode (see <see cref="LocalAccount.ModeCounters"/>); the same sums as
/// <see cref="MatchTotals"/>, saturating at uint.MaxValue.</summary>
public sealed class ModeCounters
{
    public uint Total { get; set; }
    public uint Wins { get; set; }
    public uint Kills { get; set; }
    public uint Deaths { get; set; }
    public uint Assists { get; set; }
    public uint Time { get; set; }
    public uint Mvp { get; set; }
    public ulong NewestMatchTime { get; set; }   // MatchTotals.LastShownTime (not on the wire)

    public static ModeCounters From(MatchTotals t) => new()
    {
        Total = t.Total, Wins = t.Wins, Kills = t.Kills, Deaths = t.Deaths, Assists = t.Assists, Time = t.Time,
        Mvp = t.Mvp, NewestMatchTime = t.LastShownTime,
    };

    public MatchTotals ToTotals() => new(Total, Wins, Kills, Deaths, Assists, Time, Mvp, NewestMatchTime);

    public void Add(MatchRecord m)
    {
        Total = Sat(Total, 1);
        if (m.IsWin) Wins = Sat(Wins, 1);
        Kills = Sat(Kills, m.Kills);
        Deaths = Sat(Deaths, m.Deaths);
        Assists = Sat(Assists, m.Assists);
        Time = Sat(Time, m.LastTime);
        if (m.IsMvp) Mvp = Sat(Mvp, 1);
        NewestMatchTime = Math.Max(NewestMatchTime, m.ShownTime);
    }

    private static uint Sat(uint a, uint b) => a > uint.MaxValue - b ? uint.MaxValue : a + b;

    public ModeCounters Clone() => (ModeCounters)MemberwiseClone();
}

/// <summary>Which owned-item collection a purchase lands in.
/// Append only: the values are not persisted today, but keep the existing numbers stable anyway.</summary>
public enum OwnedKind
{
    SystemWeapon, SystemSkin, SystemArmor, SystemWeaponSkin, TexturePkg, WeaponEffect,
    CharacterItem, FlyEffect, MutationMonster, SurvivalStrategyTool, SurvivalGuard, SurvivalGlider, SurvivalDiveEffect,
}

public sealed class AccountFile
{
    public int Version { get; set; } = 1;
    public ulong NextId { get; set; } = 10_000_001;
    public List<LocalAccount> Accounts { get; set; } = [];
}

// AllowNamedFloatingPointLiterals (PERSIST-1): a NaN / Infinity float that reaches the online state is written as "NaN" /
// "Infinity" instead of throwing out of every Save and Snapshot (Online.Clone) for the rest of the process. Finite numbers
// are written exactly as before.
[JsonSourceGenerationOptions(WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(AccountFile))]
[JsonSerializable(typeof(Dictionary<uint, uint>))]
[JsonSerializable(typeof(List<UserFlag>))]
[JsonSerializable(typeof(List<MatchRecord>))]
[JsonSerializable(typeof(Dictionary<uint, ModeCounters>))]
[JsonSerializable(typeof(List<WeaponInlayCard>))]
[JsonSerializable(typeof(OnlineState))]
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
        DeleteStaleTempFiles(saveDir);
        Log.Info("account", $"{_file.Accounts.Count} local account(s)");
    }

    /// <summary>Remove temp files a crashed or failed earlier write left behind (AtomicFile names them
    /// accounts.json.&lt;pid&gt;-&lt;guid&gt;.tmp). One store owns the folder, so none of them is in use.</summary>
    private static void DeleteStaleTempFiles(string saveDir)
    {
        if (!Directory.Exists(saveDir)) return;
        foreach (var tmp in Directory.EnumerateFiles(saveDir, "accounts.json.*.tmp"))
        {
            try { File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("account", $"cannot delete {Path.GetFileName(tmp)}: {e.Message}"); }
        }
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
            SaveOrWarn();   // a full disk must not turn the /api login into a 500 (the token is already rotated in memory)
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

    /// <summary>The store's clock (match-history timestamps).</summary>
    public IClock Clock => _clock;

    /// <summary>The online feature settings the world-login migration uses (starting balances). The host sets it from
    /// <see cref="ServerSettings.Online"/>.</summary>
    public OnlineSettings OnlineSettings { get; set; } = new();

    /// <summary>
    /// The account an /api call acts for: the one holding this session token, else (single-player server) the most
    /// recently logged-in one. Null only when no account exists. Never creates one.
    /// </summary>
    public LocalAccount? ForApi(string token)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => token.Length > 0 && a.Token == token)
                   ?? _file.Accounts.OrderByDescending(a => a.LastLoginTime).FirstOrDefault();
            return acc?.Snapshot();
        }
    }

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
                SaveOrWarn();
                Log.Info("account", $"created local account {acc.AccountId} (world login)");
            }
            // Bring the online state to the current schema and run the per-login upkeep (coupon refill, epoch roll).
            if (OnlineMigration.Run(acc, _clock.Now, OnlineSettings) | OnlineMigration.Login(acc, _clock.Now, OnlineSettings))
                SaveOrWarn();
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
        OwnedKind.CharacterItem => a.CharacterItems,
        OwnedKind.FlyEffect => a.FlyEffects,
        OwnedKind.MutationMonster => a.MutationMonsterItems,
        OwnedKind.SurvivalGuard => a.SurvivalGuards,
        OwnedKind.SurvivalGlider => a.SurvivalGliders,
        OwnedKind.SurvivalDiveEffect => a.SurvivalDiveEffects,
        _ => null, // SurvivalStrategyTool is a map (id -> level), handled in AddOwned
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
            if (acc != null && kind == OwnedKind.SurvivalStrategyTool)
            {
                // Owning a strategy tool = having a level; an owned one keeps its level (use AddOrUpgradeStrategyTool to raise it).
                if (!acc.SurvivalStrategyTools.TryAdd(id, 1)) return false;
                SaveOrWarn();
                return true;
            }
            var list = acc != null ? ListFor(acc, kind) : null;
            if (list == null) return false;
            if (list.Contains(id)) return false;
            list.Add(id);
            SaveOrWarn();
            return true;
        }
    }

    /// <summary>Equip <paramref name="weaponId"/> into loadout slot <paramref name="slot"/> (replacing whatever
    /// was there), persisting immediately. Returns false only for an unknown account id. Ownership is not checked (the
    /// client only offers owned weapons).</summary>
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
            SaveOrWarn();
            return true;
        }
    }

    /// <summary>Unlock (level 1) or upgrade (level + 1, saturating) survival strategy tool <paramref name="id"/>, persisting
    /// immediately. Returns the new level, or 0 for an unknown account id. Levels never go down.</summary>
    public uint AddOrUpgradeStrategyTool(ulong accountId, uint id)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (acc == null) return 0;
            uint old = acc.SurvivalStrategyTools.GetValueOrDefault(id);
            uint level = old == uint.MaxValue ? old : old + 1;
            acc.SurvivalStrategyTools[id] = level;
            SaveOrWarn();
            return level;
        }
    }

    /// <summary>Set the equipped character item (EquippedData.characterItemId; 0 = none), persisting immediately. Returns
    /// false only for an unknown account id. Ownership is not checked (the client only offers owned items).</summary>
    public bool SetEquippedCharacterItem(ulong accountId, uint itemId)
        => MutateIf(accountId, a => { if (a.CharacterItemId == itemId) return false; a.CharacterItemId = itemId; return true; });

    /// <summary>Set the equipped fly effect (EquippedData.flyEffectId; 0 = none), persisting immediately. Returns false only
    /// for an unknown account id.</summary>
    public bool SetEquippedFlyEffect(ulong accountId, uint effectId)
        => MutateIf(accountId, a => { if (a.FlyEffectId == effectId) return false; a.FlyEffectId = effectId; return true; });

    /// <summary>Replace the equipped mutation-monster list (EquippedData.mutationMonsterIds; empty = none) with
    /// <paramref name="itemIds"/>, in the client's order, persisting immediately. Returns false only for an unknown account
    /// id. Ownership is not checked (the client sends ids it owns).</summary>
    public bool SetEquippedMutationMonsters(ulong accountId, IReadOnlyList<uint> itemIds)
        => MutateIf(accountId, a =>
        {
            if (a.EquippedMutationMonsters.SequenceEqual(itemIds)) return false;
            a.EquippedMutationMonsters = [.. itemIds];
            return true;
        });

    /// <summary>Clear loadout slot <paramref name="slot"/>. Returns true if a weapon was removed.</summary>
    public bool ClearEquippedWeapon(ulong accountId, int slot)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (acc == null) return false;
            int n = acc.EquippedWeapons.RemoveAll(x => x.Slot == slot);
            if (n > 0) SaveOrWarn();
            return n > 0;
        }
    }

    /// <summary>
    /// Apply <paramref name="change"/> to the live account under the lock and persist it at once (atomic write).
    /// Returns false, without saving, for an unknown account id. The callback must not block or call back into the
    /// store; anything it needs to report goes out through a captured local.
    /// </summary>
    public bool Mutate(ulong accountId, Action<LocalAccount> change)
        => MutateIf(accountId, a => { change(a); return true; });

    /// <summary>
    /// Like <see cref="Mutate"/>, but <paramref name="change"/> reports whether it changed anything; a no-op (false) is
    /// not saved, so it does not rotate the backups. Returns false only for an unknown account id.
    /// </summary>
    public bool MutateIf(ulong accountId, Func<LocalAccount, bool> change)
    {
        lock (_gate)
        {
            var acc = _file.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (acc == null) return false;
            if (change(acc)) SaveOrWarn();
            return true;
        }
    }

    /// <summary>A snapshot of the account by id (read outside the lock), or null if unknown.</summary>
    public LocalAccount? Get(ulong accountId)
    {
        lock (_gate) return _file.Accounts.FirstOrDefault(a => a.AccountId == accountId)?.Snapshot();
    }

    private void Save() => AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(_file, AccountJson.Default.AccountFile));

    /// <summary>
    /// Save from a game request (KBE loop or /api): a failed write (disk full, permissions) is logged and the in-memory change is
    /// kept, so the caller still sends its reply instead of the exception dropping the connection ("never block the
    /// game"). The next successful save writes the change; the previous file and its backups are untouched.
    /// </summary>
    private void SaveOrWarn()
    {
        try { Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("account", $"save failed: {e.Message}; the change is kept in memory and written with the next save");
        }
        // A serialization failure (PERSIST-1: a value the JSON writer refuses) must not throw out of every later Mutate
        // either: log it and keep going; the file on disk stays the last good save.
        catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException or JsonException)
        {
            Log.Warn("account", $"save failed (serialization): {e.GetType().Name}: {e.Message}; the file keeps the last good save");
        }
    }
}
