# The online/avatar system, offline (embONL1)

Status: **implemented on the computer. Except where a device result in [STATUS.md](../STATUS.md) (embONL1, embONL1b)
already shows it, everything in this document is expected behaviour, to be confirmed on a device.** Code:
`server/Services/Online/` (module rules in [MODULES.md](../MODULES.md#online-features-serverservicesonline)); tests:
`tests/Cnr.Tests/*Online*`, `RewardEngineTests`, `BattlePassTests`, `BenefitEventsTests`, `HomelandTests`,
`GuildSocialMailTests`, `UgcTests`, `GameConfigReaderTests` and the end-to-end `OnlineEndToEndTests`.

Goal: every online/avatar feature the client can reach gets a correct, state-changing answer (a grant that persists,
an echo, or a clean refusal where nothing meaningful is possible), the state survives a relogin, and no screen is
left with a hung spinner or a client exception. The game is single player: "other players" are emulated locally only
where that makes a screen useful (a local guild, three NPC guilds, bot friends, system mail).

## 0. Ground rules

1. **No game data in the repo.** Config tables (TextAssets) are read at runtime from the player's own installed APK
   (§2). Client-baked tables follow two precedents: small numeric tables are code constants with a comment saying where
   they come from; large ones are git-ignored generated partials (`*.g.cs`), written by `tools/gen_baked_tables.py`
   from the player's own copy. When a table is missing, the feature still answers with a documented fallback.
2. **Never block the game.** Every CommonRequest the server routes gets exactly one reply. A handler that throws (any
   exception) or declines is answered with `ErrorCode=1` and its response class with an empty value (a clean failure:
   `isSuccess=false` / `code=0`), so the client's per-CallId callback resolves and the spinner closes. A throwing KBE
   base method or match hook is logged and skipped; the game connection stays up. A failed save is logged and the
   reply still goes out.
3. **No real payments.** Coupons, the client's offline payment rail, are granted as a large persisted balance
   (1,000,000, refilled at login below 10,000). Play Billing, Xsolla and Voxpay stay dead. Coins, gems, gift boxes and
   guild coins stay pinned at 2e9 as before; level 100.
4. **Never double-apply a reward.** When the reply's own client handler applies a reward list, the server only mirrors
   it in its persisted state. The `notifyReceiveReward` push (alias 1) is used only for grants that have no reply of
   their own (mail claims, emote packs).
5. **Synthetic tests only.** Tests that need the real game read `CNR_XAPK` and skip without it.

## 1. Architecture

### 1.1 Persisted state

`LocalAccount.Online` holds one `OnlineState`: schema version, the per-account RNG (seed and counter, so no roll can be
replayed), the feature epoch (the Monday 00:00 UTC start of the current one-year window, which anchors every event
window and the battle-pass season: set at migration, moved to the current week once the window has ended; a window
that lies in the future after the date was set back is left alone, so the battle-pass progress survives), the daily period counters, and one sub-state per feature, each in
its own folder (`Online/<Feature>/...State.cs`): props counters not stored before, cosmetics, equip, weapons, badges,
single mode, battle pass, tasks, benefit, events, homeland, guild (null outside a guild), social, mail and the UGC
index.

* Every member has a default, so an older save loads unchanged. `OnlineMigration` brings an account to the current
  schema at world login and before any online handler; seeders (homeland space, welcome mail, the daily modifier
  top-up, ...) check their own flags; the coupon balance is set by the migration and refilled at login. The account
  file version stays 1 (the change is additive).
* Snapshots deep-copy `Online` through the source-generated JSON context (no reflection; NativeAOT-safe).
* Bounds keep the file small: 200 mails, 100 chat lines per friend, 50 guild log entries, 20 applicants, 18 fish
  records. UGC content bytes are not in the JSON (§3.9).
* Fields that every login now carries for a migrated account, even untouched: coupons (props 34), the per-account
  secret (prop 14), the weapon-rebuild modifier top-up (props 35), armor plan in use 1 and two armor plans
  (EquippedData 18/19), the growth-fund record while the premium pass is on, and, while events are on, the event
  login records. An account that never logged in after this wave keeps its old bytes.

### 1.2 Routing

* **CommonRequests** (`reqCommonRequest`): the KBE listener asks the `CommonRegistry` first (feature handlers, then
  the refusal table as fallback). The remaining explicit listener cases are equip/unequip weapon, the match result
  (whose match hooks are the extension point), user flags (persisted, deliberately no reply: the client applied the
  flag first and a reply would apply it again), the UGC slot extension and the store kinds. Each reply is sent as
  Before pushes, the `onCommonResponse`, then After pushes. A day rollover in a session pushes a fresh
  `onDailyContent` (alias 26) before the reply that noticed it.
* **KBE base methods**: the `KbeMethodRegistry` answers the guild utypes, single mode, skin and texture equip, inlay
  card chests, the custom-weapon write-through, the custom action, chat, cancel match / match and the custom-mode
  result, before the listener's older tables.
* **/api**: new services register on `FrontendService` next to the existing ones in `GameServer`: `benefit`,
  `recall`, `battle-pass`, `social` (+ `push/UploadDeviceToken`), `message`, `ugc`, `bytes-storage`. Their pushes go
  to the live game connection when there is one; otherwise the state is simply emitted at the next login.
* **Refusal table**: kinds the client constructs but that are dead or unreachable offline get `ErrorCode=1 +
  <Stem>Response` with an empty value or one failure code. Kinds whose empty response would mean success or carry
  state are excluded from it and have real handlers.

### 1.3 Reward engine

One function applies a reward list to the persisted account the way the client's own reward code applies it to its
in-session copy, so the state at the next login equals what the player saw. Rows the client skips (pinned currencies,
energy, battle-pass exp, weapon/armor/skin debris, fishing rods) are stored by the server and refreshed in the session
with the push the client listens to (`onPropsChanged`, a props notify on alias 79, `AddFishingRodsNotice` before the
reply). A source flag tells whether the client applies the list itself (the normal reply case) or the server must
push it (mail, emote packs, timers).

### 1.4 Periods

Days start at 00:00 UTC, weeks on Monday 00:00 UTC (the client's global-build rule). Daily caps are enforced by the
server (guild sign-in and donations, single-mode points, free chests and gifts, post-match battle-pass exp 50, ...)
and reach the client through `onDailyContent` at login and after a rollover.

### 1.5 Login

* **AvatarData** gains, each only when non-default: equipped cosmetics (EquippedData 3, 4, 10-27), UGC items with
  nextId and property maps (8), system moulds (11), single-mode data (12), owned cosmetics (16/18/19/33/34/37:
  persisted grants plus, with `OwnAllCosmetics`, every id of the config tables), Social VIP (17), the new props
  counters (20), monster retrofit (25), growth fund (30), weapon plates (31), the homeland weapon rack (36), weapon
  relations (38), weapon rebuild records (39), inlay cards and plate numbers inside each weapon, and records 14-37.
* **LoginExtraData** gains special offers (8), rookie free gifts (11), the game battle counter (16), coupon limits
  (23), the recharge event (24) and level speed-up (26). The special boss (18) and light event (22) records are never
  sent: those Halloween events are removed (§3.6).
* **Delayed login task** (about 1.5 s after the login burst), in this order: the guild (alias 29 + 35 in a guild, else
  the old -105 release), the weapon replay, the 30-day sign-in state (alias 87), `onDailyContent` (26), the newbie gift
  packs (86), then the alias 79 batches: ServerSwitches, the CommonNotify state (battle-pass task collection, event VIP,
  homeland space, ...), the task notify, the recharge config, and the BattleSeason removal last as before.
* **ServerSwitches** has one owner (the push replaces the whole object): battle-pass season 32 with its window, the
  30-day sign-in window, the event windows (event VIP "Xmas26Limited", Colee shop "IceFish2026", event slot, game
  battle counter) as a rolling one-year window from the feature epoch, `isC2Open = true` (the client inverts it on
  arrival, so the stored value stays false as before). Never set: survival season, time-limited modes, theme-chest
  fields (unless `ThemeChests`), puzzle, check-ins, special boss 85-88 and light event 94-97 (removed Halloween events,
  §3.6), gift packs. Behind `PushServerSwitches` and `EventsAlwaysOn`.
* The login goes out as ONE KBE frame (65534-byte payload limit, as 0xFFFF marks an extended length; a bigger one is
  dropped and the client stalls on loading), so the unbounded part, the UGC properties in AvatarData 8, is bounded twice: each stored property is capped
  at 4 KB (`UgcRules.MaxPropertyBytes`: AddUserFile and the copies refuse a bigger one, the KBE write-through keeps the
  old one), and the properties of one login share a 16 KB budget (`UgcCodec.LoginPropertyBudget`); a type whose map no
  longer fits goes out as {limit, nextId} only and its properties are left to the client's GetUserFile path (logged).
  Two budget tests: a fully populated synthetic account (under 48 KB), and the same with every UGC slot at the
  property cap plus a config-backed ownership seed (under the frame limit with margin). Expected; to be confirmed on a
  device (in particular, how the client treats a type sent without its property map).

### 1.6 Settings

`OnlineSettings` (in `ServerSettings.Online`, overridable by `<DataDir>/online.json`): `PushServerSwitches` (true),
`OwnAllCosmetics` (true), `EventsAlwaysOn` (true), `BattlePassPremium` (true), `BattlePassStartExp` (8900 = level 90),
`RebuildModifierTopUp` (99 per weapon type, once per UTC day), `StartingCoupons` (1,000,000), `CouponRefillBelow`
(10,000), `Handbook` (false), `ThemeChests` (false; opens only the candy window, the chests are not implemented),
`RedemptionCodes` (empty; optional local codes), `LiveWorkshop` (the live official workshop switches). In
`online.json` an absent member keeps its default and an explicit `null` section reads as that section's defaults; a
file that cannot be parsed is ignored with a warning and the live workshop is then off (a broken edit fails closed).

## 2. Game config at runtime

The config TextAssets are read from the player's own installed APK, never copied out of the process and never
committed. Source: in the embedded host this package's `base.apk` found through `/proc/self/maps` (then the other
APKs mapped from the same install folder, in case the bundle is in a split); in the standalone
host `--game`, `ServerSettings.GameApk` or `CNR_XAPK`; in tests `ServerSettings.GameConfigDir` (a folder of synthetic
TextAsset files) or preloaded rows. The reader opens the ZIP central directory, finds the config bundle, reads its
UnityFS container (LZ4 blocks), the serialized file and its TextAssets, and decodes only the fields the server needs.
The host warms the config up in the background at start (one `config tables:` summary line with every row count, and a
`FALLBACK` warning naming the empty tables), so the bundle is parsed before the first login and a device log shows
whether it was read; any failure (no APK, another format, a decode error) logs one warning and yields an empty table.
When the run-time `system_armor` table is empty, the armor type of a system armor comes from a build-time snapshot
(`SystemArmorTypes.g.cs`, git-ignored, written by `tools/gen_armor_types.py` from `CNR_XAPK` in `scripts/build.sh`). Every consumer has a fallback: the ownership seed shrinks to persisted grants, chests fall back
to generic pools, task lists to none, shops to refusals.

Tables used: system weapons (grades, minimum levels, relations), weapon skins (skin chest pools), weapon inlay cards,
system armors, armor inlay cards, defense modules, badges, emotes, the cosmetic families, survival tool skins,
battle-pass task configs, tasks, coupon item groups, the three special-offer kinds, the homeland fish / bait / rod /
props tables, the const table (daily caps) and the guild store.

Client-baked tables that are not TextAssets: battle-pass tiers, newbie levels, weekly retain and basic chest are
generated partials (absent: empty, the feature falls back and says so in the log). FestivalGacha,
theme chests and handbook level rewards have no extracted table yet: authored stand-ins, or the feature stays off.

## 3. Feature groups

### 3.1 Equip and cosmetics

Sprays, background frames, entrance effects, kill icons, honor medals, planned armors (two plans; the reply always
carries the whole plan, never omits it), the armor plan in use, hidden armor types, defense modules (activate and
upgrade with the client's stone/core costs), armor inlay cards, survival props, hunter items, monster skins, player and
monster badges, weapon slots, weapon plates, system moulds and emote packs (granted with one alias 1 push before the
reply). KBE 48 equips a character skin (alias 30, exactly one item), KBE 50 a map texture (alias 31). With
`OwnAllCosmetics`, every cosmetic id of the config tables is owned at login (these families have no acquisition path in
this build); VIP-typed frames still need Social VIP. Custom skins are activated once a UGC copy exists (§3.9). System
armors carry three attributes from the client's own pool (ArmorAttributeToolClass), and armor reforge, save / discard
(KBE 41), attribute exchange (42) and card inlay (43) work on them (Online/Equip/ArmorReforge.cs); custom armors are
not reforged.

### 3.2 Weapons

Weapon-skin chests (four pools, x1 and x10; owned skins become debris), weapon rebuild (one modifier per use, apply or
discard, reset; a daily top-up of 99 modifiers per weapon type), inlay card debris, the card chest (KBE 101) and the
debris-to-card exchange (KBE 99), weapon relations (clamped to the client's maximum) and their rewards, promotion buys,
monster retrofit and factors, the component exchange (KBE 108), expired try cards (KBE 53, with the alias 99 prompt),
and custom armor activation (KBE 70). KBE 105 (debris exchange) and 107 mirror the client's own deduction: the skin's
`debris` from `weaponSkinDebris[skinId]`, the weapon's `debris` from `systemWeaponDebris[id]` (exchangeType 29) or from
`weaponComponents[defaultGrade]` (exchangeType 33), the entry removed at or below the cost. Event-gated weapon tries stay refused (their source event or offer is not
emulated).

### 3.3 Badges

Badge chest (rolls favour the chosen badge for three days after a slot priority is set), compose, durability
recovery and consumption, slot priority.

### 3.4 Battle pass and tasks

`battle-pass/GetCurrentSeason` is answered from the persisted state (season 32, starting exp 8900 = level 90, golden
track unlocked with `BattlePassPremium`). Tier claims grant the generated tier rewards (fallback: grade stones per
tier) and return the levels granted; the golden unlock and level upgrades cost nothing; extra gifts past the last tier
are authored. The task collection (daily, weekly per week index, fixed) is generated deterministically from the
account RNG and the day/week, pushed at login as a CommonNotify, refreshed on request, moved by the client's one-minute
timer and by a match hook (wins, kills, headshots, ratings per mode), and claimed for battle-pass exp. Post-match extra
exp is capped at 50 a day. The game battle counter, level speed-up, growth fund, the season weapon vote and the
post-ad extra match reward are answered. Achievement and daily tasks come from the client's task table, with a task
notify at login and after progress (`ReceiveTaskRewards` uses the task.client type_url). The handbook runs only with
`Handbook`. The BP exchange shop and rerun pools stay refused (their data is not in the client).

### 3.5 Daily and free rewards, ads, newbie

On the global build every ad button ends at "ad not ready, skip with 1 coupon" and sends `SkipAdsRequest{Coupon}`,
answered with the stored coupon balance (never 0). So every ad completes with one extra tap and the screen then sends
its normal reward request: ads rewards, the ad gift bank, the daily free gift, FreeVip (Social VIP +30 days),
the three rookie free weapons, newbie levels (generated table, with the alias 86 state at login), the weekly retain
(`benefit/GetWeeklyRetain` and its claims, polled at every login), redemption codes from the optional local table, the
video record. KBE 54 `WatchAdsForGem` is now a grant. Retired gifts (check-ins, weekend gifts, hero back, payback,
recharge benefits) are refused; `recall/*` and the Anniversary26 teams answer typed refusals (they need other players).

### 3.6 Events, coupons, shops, chests

The home Treasure chest (`CommonSlots`, which used to hang), the UGC custom-skin entry reward, coupon shops
(`BuyItemWithCoupon` from the client's coupon item groups with daily / all-time limits; `PurchaseWithCoupon` for
special offers, weapon rebuild cards and the products whose names are constants at the client's call sites: growth
fund `specialoffer10dollar`/`GrowthFund`, GemBoost `specialoffer3dollar`/`GemBoost` (VIP type 4, 15 days, INFERRED),
Social VIP `socialpack` (30 days), crafting VIP `craftingvip7days` / `craftingvip30days` (VIP type 1); every coupon spent fills the cumulative recharge
counter), special offers generated per day by weight and level, the FestivalGacha event VIP (draws, collections, gift
records, task counters) and the cumulative recharge rewards. The recharge tiers are the six rows the client's event
window bakes in (`CumulativeRechargeEventCtrl::CreateTiers` 0x369C058 / `.cctor` 0x369D1F8; polish tier 1, A2): 60 gift
boxes x10; 300 x25; 900 x25 + icon frame 169; 1600 x50 + spray 67; 2800 x50 + background frame 17; 3888 x100 + armor
446, pushed the same in ConfigNotify 23 (the window ignores the pushed tiers; the old INFERRED 980 / 1980 / 3280 / 6480
never matched a claim and simply stay unmatched in an old save). The crafting VIP's daily reward (task 7001, type VIP,
no processName) counts as done while VIP type 1 is active (`VIPDailyRewardWindow::GetCraftVipReward` 0x40F2FE8); 7002
has no known UI and stays a stored counter. Xmas event items start at 1000 and gain 500 a day. Theme
chests are not implemented: `SlotCandyTreasureBox` is always refused (NotInEvent) and no CandyTreasureBoxes notify is
sent; `ThemeChests` only opens the candy window (ServerSwitches 64/65), so leave it off. Retired events (light
chaser, moon light, lucky money, event energy, time-limited games, ...) are refused.

**Removed: the Halloween events** "Lantern Wishing" (COCGacha light event, `Activity_LightUpPumpkin_Title`) and
"Pumpkin Party" (DailyBattle special boss, `Activity_DailyBattle_Task_Title`, also the home special-mode button). The
player reported that they do not work and have no menu assets in this build. The server sets none of ServerSwitches
85-88 / 94-97, sends no LoginExtraData 18 / 22, grants no pumpkins and counts no special-boss matches; LightEventSlot,
LightEventReceiveLightedRewards, LightEventExchange, LightEventDailyExchange and SpecialBossReceiveDailyRewards are
clean refusals (isSuccess = false), and a LightEventItem reward (type 86) is echoed only. Client check (disassembly):
`COCGachaIAPCtrl::IsEventValid` and `DailyBattleEventCtrl::IsEventValid` both need IsLightEvent / IsSpecialBossOpening
(time windows 96/97 and 87/88, false while 0) and `lightEventName == "Halloween26Limited"` (false while unset); the
home special-mode button is shown only while DailyBattle_Event is valid. specialBossName (85) is not read by any
client code found. The light-event / special-boss record getters return null with the windows closed and every
caller found checks for null (AddLightEventItem, AddSpecialBossItem, the HUD getters). No kept feature reads these
fields: event VIP uses 26/27/37 and the common switch, battle pass 8-10, the game battle counter 83/84, Colee 89-92,
LimitedIAPPack the gift-pack fields; a retired summer preview entry that borrowed the light-event window now reads
no window. Saves that still hold `Events.Light` / `Events.SpecialBoss` load (unknown JSON members are skipped) and
drop them at the next save. Expected; to be confirmed on a device.

### 3.7 Homeland

The homeland space is created at migration (2000 coins, a primary rod, 20 primary bait, the Colee shop open with both
pack unlocks) and pushed at every login; it is never re-pushed after a reply. Fishing is decided by the server with
the account RNG (rod and bait consumption, distance and quality rules), with sell, rod / bait / prop shops,
the 9-row crystal exchange, prayers, the daily free gift, collection rewards, the guide reward, the weapon rack
(AvatarData 36) and the Colee shop (welcome and free gifts, draws, hire and auto fishing). Every reply carries every
currency total. Rods arrive only through `AddFishingRodsNotice` pushed before the reply. Friend homelands and visits
stay dead.

### 3.8 Guild, friends, mail, chat

* **Guild**: the KBE guild methods (create, quit, kick, appoint, disband, declaration, bulletin, upgrade, funds, sign
  in, store) with every GuildNotify the client needs; alias 29 + 35 at login while in a guild. Three NPC guilds of bot
  members can be joined; an own guild gets three bot applicants at creation and one more a day. Donate and rename are
  answered; guild-battle kinds get idle answers (a team of one; the team match is refused). Own guild id
  `0x4700_0000_0000 + avatarId`; NPC guilds `0x4700_FFFF_0000 + 1..3` with invented names.
* **Friends**: 16 roster bots with invented neutral names; `social/*` friend requests to a bot are accepted at once
  (friendAdded pushed), with the friend list, unread counts, recommendations, request settings and extra info.
* **Mail**: a welcome mail seeded once with four attachments, claimed once (reward engine plus one alias 1 push),
  take-all and clear; server mails for guild events; a MailNotify when a mail arrives in a session.
* **Chat**: private chat to a friend is stored (with a canned bot reply); guild chat is shown through a GuildNotify.
  The world / recruit chat service is not served.

### 3.9 UGC and bytes-storage

The UGC index (own files with their property blobs, shares, room snapshots, follows, votes, bytes-storage details)
lives in the account JSON; the content bytes are blobs on disk (`<SaveDir>/ugc/<avatarId>/...`,
`<SaveDir>/storage/...`; validated path components, atomic writes, 64 MiB cap). `ugc/*` answers own files (add,
modify, delete, review passed at once), a local gallery of the player's own shares, copies of shares and room
snapshots, own rows on the ranks, suits, follows and rewards; election and reviewer kinds answer "not in an
election" / "not a checker". `bytes-storage/*` answers the palette and the homeland layout (a success always carries
its detail). The S3 and STORAGE GET routes serve those blobs (404 when absent, never 500). AvatarData 8 carries nextId
and the per-type property maps; the custom-weapon KBE methods 66/67/68/70 mirror the property the client now holds.
Custom user icons use negative icon ids, served at `Show/UserFileUserIcon/<avatarId>` with their MD5 in AvatarInfo.
The type segment of every S3 path is the client's C# enum name (`UserFileWeapon` .. `UserFileSticker`): its path
builders call `Enum.ToString()`, not the proto OriginalName `UserFile_Weapon`, which the router still accepts
defensively. Expected; to be confirmed on a device.
MD5 (of the gunzipped content) and SHA-1 are managed code, because the OpenSSL shim is absent in the game process. The
per-account secret (prop 14) lets the client's download path run. The editors load since the PAD-off base (embONL1b
device result: the workshop opens and saves).

### 3.10 KBE misc and single mode

Single mode: every `notifySingleModeAction` is answered (alias 80), which is what makes respawn, medkits and bullet
packs work, and the record, points (daily cap) and highest score persist in AvatarData 12; the cash gift box needs
300 points. The custom-mode match result (KBE 51) is recorded and answered; cancel match is answered (alias 20); a
match request is refused (-1).

## 4. Coverage

The client has 240 CommonRequest classes; 165 have a constructor site (the other 75 are never sent). Of those 165:
107 are answered by feature handlers, 45 by the refusal table and 13 by explicit listener cases (one of them, user
flags, persists without a reply by design). None falls through to the log-and-drop default. The audit is a test
(`OnlineEndToEndTests.Coverage_audit_every_constructed_kind_has_an_owner`), and another test sends every kind the
registry answers, with an empty and with a malformed body, and checks each gets exactly one response with its CallId.

The /api services added by this wave answer every method the client calls on them; the methods without a caller keep
the typed-empty fallback (rank and battle-season boards, account screens, dun-163, third-party, pay, destroy).

## 5. What stays refused or dead, and why

* **Other players**: world/recruit chat, friend homelands, guild-war matches, recall/invites, Anniversary26 teams,
  gifts to friends. Guild, friends and mail are emulated because their screens are useful alone.
* **Real money**: Play Billing, Xsolla, pay, IAP pushes, first-purchase gifts, recharge benefits, payback.
* **Retired events**: light chaser, moon light, treasure bowl, lucky money, event energy, sign-in event VIP,
  check-ins, weekend gift, gift-pack ad event, time-limited games.
* **Ranked battle season**: still removed at login and after each match; its reward kinds refuse; match requests -1.
* **Survival season**, server maintenance, the time fixer: not sent.
* **Event-gated weapon tries**, the BP exchange shop and rerun pools: refused (armor reforge works for system armors, §3.1).
* **Handbook**: implemented but off by default until its level table is extracted.
* **Theme chests**: not implemented (no extracted table); always refused, `ThemeChests` only opens their window.

## 6. INFERRED values (a device log may contradict them)

Skin and card chest grade weights, duplicate and card debris rates, the card exchange cost 50, component exchange
rates, badge roll odds and the three-day chance-up window, the custom armor item count 3; the FestivalGacha
stand-in pool and exchange, the coupon price of special offers and rebuild cards (a flat 100; the fixed-name products are charged their price
from the client's coupon price table, which is not inferred), the GemBoost days
(15) and the VIP days per product; battle-pass task progress mapping, the "Classic" mode set, extra-gift contents,
growth-fund gems, the upgrade cost 0; homeland starter amounts, fish quality weights, the prayer pool, Colee pity and
amounts; guild upgrade spending its funds, bot replies, NPC guild contents, the mail expiry of 365 days; the UGC week
flag of the battle-season map status, the share counter keys, the homeland content file name, the summary GET formats
and the cap for types without a slot limit. Each is a named constant in its feature folder.

## 7. Known gaps (deferred)

* Reading the real config bundle from the installed `base.apk` is not yet confirmed from a device log: STATUS records
  the embONL1 / embONL1b feature answers, not the start-up `config tables:` line, which will show it (the real-game
  test reads the bundle on the computer from `CNR_XAPK`; the xapk's base split holds it, stored). Only the armor types have a build-time fallback; with an empty config the ownership seed, emotes
  (`chat_phiz`), the battle-pass task list, tasks / achievements and coupon groups still fall back to empty.
* Theme chests, the FestivalGacha full pool and handbook level rewards need an emulator pass over the client's
  constructors.
* Not mirrored: KBE 69 custom skin level, KBE 72 weapon-effect write-through (needs the
  weapon-effect config decoder); the custom-mode result (KBE 51) does not push the mode achievement update.
* Chest-driven battle-pass tasks and level speed-up key 2 (no hook from the chest handler); season tasks that need a
  ranked or survival season; achievement tasks whose data the server never receives.
* Guild-battle lobby notifies, bot member activity, the CHAT TCP service.
* Previews and items of other players come only through the live official workshop until the servers close
  ([workshop-live.md](workshop-live.md)); without it they are 404. Election and reviewer tools stay refused.
* PurchaseWithCoupon: the novice packs (`Newbie2:1..4`) and the rookie benefits pack (`MARKET_SPECIAL_2`) answer
  InvalidProduct (their contents are not known offline); data-driven storefronts (gem / coin packs of
  RechargeManager, the ad-free card, ice-fishing and Xmas lucky packs, InAppGift) answer InvalidProduct unless their
  name is a special offer's. Each refusal logs both strings, so a device log names the missing products.
* Explicit listener cases (equip/unequip weapon, store kinds) still drop a malformed body without a reply, as before
  this wave.

## 8. Device checklist (send both log files after each)

All items: expected; to be confirmed on a device.

1. Login: no new popups; the lobby battle-pass button is visible; mailbox red dot; the weekly-retain home button; the
   homeland opens with 2000 coins and a rod. The server log has no `FALLBACK` line for HintLogin,
   GetRecommendLikes, AutoTakeRewardHint, GetBattleSeasonMapStatus or the benefit polls. The log has one
   `config tables:` line (row counts, all non-zero) and a `config bundle found in base.apk` line.
2. Warehouse: equip armor plans 1 and 2, activate and upgrade a defense module, equip a skin (alias 30), sprays,
   frames and kill icons; relogin: all still equipped.
3. Chests: weapon-skin chest A x1 and x10, the card chest, the home Treasure chest; relogin: items owned, debris shown.
   Then exchange a weapon skin for its debris and a weapon for weapon debris; relogin: the debris stays spent.
4. Battle pass: claim all tiers, the task tab shows today's tasks, online minutes tick every minute, post-match exp in
   BR / Mutation (capped at 50); relogin keeps the claimed state.
5. Ads: any "free" button, then "skip with coupon", then the reward is granted and the coupon balance shown.
6. Event tabs: FestivalGacha, cumulative recharge after a coupon purchase; no "Lantern Wishing" (COCGacha) or
   "Pumpkin Party" (DailyBattle) tab and no Pumpkin Party home button (removed Halloween events), and no
   `LightEvent*` / `SpecialBossReceiveDailyRewards` request in the server log; the special-offer shop contents; the growth fund, GemBoost, Social VIP and crafting VIP bought with
   coupons (relogin: active). Any `PurchaseWithCouponRequest` refusal line names a product still missing.
7. Homeland: guide reward, try and commit fishing, sell, buy a rod, exchange, Colee gifts and draw; relogin keeps it.
8. Guild: create (then the icon upload and its change notify), sign in, donate, buy store item 3 (weapon 74 owned after
   relogin), join an NPC guild, a guild chat line shows.
9. Friends: add a bot, chat and see the bot reply, unread count. Mail: collect the welcome mail (items applied), clear.
10. Single mode: medkit, bullet and respawn work; continue after a relogin.
11. UGC: create a custom weapon, save it, relogin, a custom user icon, share and copy a map,
    a custom-mode room on an own map.
