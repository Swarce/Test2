using System.Text.Json;
using Cnr.Services.Online.Badges;
using Cnr.Services.Online.BattlePass;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Events;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Homeland;
using Cnr.Services.Online.Mail;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Single;
using Cnr.Services.Online.Social;
using Cnr.Services.Online.Tasks;
using Cnr.Services.Online.Ugc;
using Cnr.Services.Online.Weapons;

namespace Cnr.Services.Online.Common;

/// <summary>
/// Everything the offline online/avatar system persists for one account, as one JSON object under
/// <c>LocalAccount.Online</c>. Every member defaults, so a save written before this wave loads with an empty state
/// (SchemaVersion 0) and <see cref="OnlineMigration"/> brings it to the current version at the next world login.
/// Feature states live in their feature folders (one file each). Deep copies go through a JSON round trip
/// (<see cref="Clone"/>), never hand-written field copies.
/// </summary>
public sealed class OnlineState
{
    /// <summary>0 = never migrated; <see cref="OnlineMigration.Current"/> after the first world login.</summary>
    public int SchemaVersion { get; set; }

    /// <summary>Per-account RNG seed (set at migration) and draw counter (<see cref="AccountRng"/>).</summary>
    public ulong RngSeed { get; set; }
    public ulong RngCounter { get; set; }

    /// <summary>Monday 00:00 UTC of the first login after this wave: the origin of the event windows, the weekly retain
    /// and the battle-pass season (<see cref="Notify.ServerSwitchesBuilder"/>).</summary>
    public ulong FeatureEpoch { get; set; }

    /// <summary>The client's daily / weekly limit counters (alias 26 onDailyContent carries the daily ones).</summary>
    public PeriodCounters Daily { get; set; } = new();
    public PeriodCounters Weekly { get; set; } = new();

    public PropsState Props { get; set; } = new();
    public CosmeticState Cosmetics { get; set; } = new();
    public EquipState Equip { get; set; } = new();
    public WeaponState Weapons { get; set; } = new();
    public BadgeState Badges { get; set; } = new();
    public SingleModeState Single { get; set; } = new();
    public BattlePassState BattlePass { get; set; } = new();
    public TaskState Tasks { get; set; } = new();
    public BenefitState Benefit { get; set; } = new();
    public EventState Events { get; set; } = new();
    public HomelandState Homeland { get; set; } = new();

    /// <summary>The guild the player is in (own or a copied NPC guild); null = not in a guild.</summary>
    public GuildState? Guild { get; set; }
    public ulong LastLeftGuildTime { get; set; }

    public SocialState Social { get; set; } = new();
    public MailState Mail { get; set; } = new();

    /// <summary>UGC counters only; the blobs live on disk next to the save.</summary>
    public UgcIndexRef Ugc { get; set; } = new();

    /// <summary>A deep copy (JSON round trip through the source-generated context).</summary>
    public OnlineState Clone()
        => JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(this, Account.AccountJson.Default.OnlineState),
                                      Account.AccountJson.Default.OnlineState) ?? new OnlineState();
}
