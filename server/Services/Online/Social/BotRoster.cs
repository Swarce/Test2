namespace Cnr.Services.Online.Social;

/// <summary>
/// The local "other players" (online-full.md §3.8): 16 bots shared by friends, guild members / applicants, NPC guilds and the
/// avatar share-data / state answers. Handles are invented and neutral (never a real player's name). Deterministic: the
/// same id always reads the same bot.
/// </summary>
public static class BotRoster
{
    /// <summary>First bot avatar id; bot i has id <c>BaseId + i</c>. Far above the local account ids (10,000,001+).</summary>
    public const ulong BaseId = 0x4200_0000_0000UL;
    public const int Count = 16;
    /// <summary>AvatarState Idle.</summary>
    public const int StateIdle = 1;
    public const string PhotonVersion = "CNRFPS_v18.6.0";

    private static readonly string[] Handles =
    [
        "Bolt Fox", "Quiet Otter", "Red Kite", "Iron Wren", "Lucky Mole", "Swift Heron", "Cobalt Yak", "Amber Lynx",
        "Night Owl", "Pepper Hawk", "Dusty Ram", "Silver Newt", "Mint Gecko", "Brave Puffin", "Stone Bison", "Echo Crane",
    ];

    public sealed record Bot(ulong Id, int Index, string Name, int Level, int IconId, int IconFrameId, int State, string PhotonVersion)
    {
        /// <summary>Last login: <c>now - (index + 1) hours</c>.</summary>
        public ulong LastLoginTime(ulong now) => now > (ulong)(Index + 1) * 3600 ? now - (ulong)(Index + 1) * 3600 : 0;
    }

    public static readonly IReadOnlyList<Bot> All = Enumerable.Range(0, Count).Select(Make).ToArray();

    private static Bot Make(int i) => new(BaseId + (ulong)i, i, Handles[i], 5 + i * 55 / (Count - 1), 0, 0, StateIdle, PhotonVersion);

    public static bool IsBot(ulong avatarId) => avatarId >= BaseId && avatarId < BaseId + Count;

    public static Bot? Get(ulong avatarId) => IsBot(avatarId) ? All[(int)(avatarId - BaseId)] : null;
}
