# Bot behaviour: player-like movement and a fairer aim (Tier 1-3 and Bots v2 built)

Status: Tier 1-3 shipped in embMATCH6 and ran clean on a device (docs/STATUS.md, embMATCH6 device result: all AI words
applied, `t3: 5 hooks installed`, frame rate held, no anomaly); Bots v2 (embMATCH7 below) ran in the embMATCH7 preview
(embMATCH7 preview device result: the player reports everything works except an unrelated store shelf). How hard and
how fair the bots feel, and each individual tuning, stay expected; to be confirmed on a device by the player. The
sections up to "Recommendation" are the original design, kept as written.

Research and design workflow wf_b44f1300-d54 (2 researchers, 1 designer, 1 verifier), 2026-12-07. Every expect word
was read from the decrypted dump and every new word decoded with capstone; the verifier re-checked all of them.
Sites in 0x2CC6000..0x36C6000 are HTProtect-encrypted at rest (expect = decoded word; the gate loop polls).

## What the stock AI already has

- AttackState::Execute (0x4140ECC) ticks every 0.2 s and calls AILogic::PickAndRoll (0x322FCD8): 40% a 1.5 m step
  right/left/forward/back, 40% a nav point within 10 m, 20% stand. Re-rolled every 0.2 s, so it reads as jitter.
- WarnningState/Warnning() (0x32304E8) is a peek/cover cycle: 30% side-step, 20% hide, 30% walk to target, 20% stand.
- AILogic::RandomJump (0x322E270) plays a jump animation (no vertical motion) and, like four other behaviours, is
  gated on the never-written AILogic.isOptimize (+0x81; reads at 0x322E150, 0x322FDE0, 0x4140D80, 0x4141040, 0x41411C4).
- Aim: RemoteMachineGunOneShot's AI branch spreads by 0.8 deg (0x387F1D4); RotateToTarget turns at 6-12 (0x4140FC4/8);
  CheckEnemy grants a blind acquisition 10% per frame under 15 m and 2% at 15-40 m.

## Tiers

### Tier 1: word patches only (aim nerf, burst fire, isOptimize behaviours, fairer awareness)

Bots miss a lot more and react like humans. The AI spread cone goes from 0.8 deg to 3.0 deg per axis. Rough hit rates: about 75% at 10 m, 40% at 20 m, 20% at 40 m, where today they almost never miss. Body yaw tracking is about half as fast, so bots lag behind a strafing player. The first shot comes about 0.5 s after a bot acquires a target or is hit, instead of the very next frame. Bursts are short (0.6-0.8 s) and 60% of them end in a 2-3 s reload pause, during which the bot keeps moving. Bots no longer acquire through walls: under 15 m stock gave a 10% chance per frame without line of sight, and at 15-40 m a 2% chance. Bots no longer see behind them at 10-15 m. Search chases the player's live position 40% of the time, rising 10% per search tick, instead of 80-100%. The dormant isOptimize mode is switched on at all 5 read sites. That gives random jump animations (2-8% per second per bot). Bots below 30 HP retreat to waypoints 60% of the time instead of 40%. When line of sight is blocked, an attacking bot drops into the Warning (peek/cover) cycle 80% of the time per tick instead of 40%. Warning decisions last 2-4 s instead of 1 s, so side-steps and hide moves actually finish. Search backpedals, i.e. no turning when the destination is behind the bot. CheckStopWalk is NOPed, so RandomJump runs without the walk-while-stopped animation glitch. NOTE on prior research: the 1.3 damage factor at 0x387F7FC applies to bots on the local player's team (WeaponShoot+0xA0==0). Enemy bots already deal 1.0x, because fcsel s1,s1,s2,eq at 0x387F810 picks fmov s2,#1.0 (0x387F800) when +0xA0==1, and SetAIParam sets +0xA0=1 only for team != local team (0x387715C b.ne, then strb at 0x3877174).

Effort: Low. 17 table entries, no new code. Every expect word has been read from recon_libil2cpp.so and every new word decoded with capstone 5.0.7.  
Risk: Low. (1) The aim, rotation and reaction changes stack. If bots become too weak, back off the spread to 2.5 deg (0x1E209003) or the reaction to -0.25 (0x1E3A1000). (2) The reaction-delay path also triggers after a frame hitch longer than 2x the tick (0.4 s), which adds a delay then too. (3) isOptimize visual glitches: the Search backpedal plays the forward-walk animation; jumps are animation-only (no vertical motion; the hitbox may follow the bone animation, unverified). Forcing site 1 also runs RandomJump before the async AILogic.Init has stored mNetPlayerController (+0x20), where its jump branch throws NullReferenceException; the Tier 3 tick hook (H_TICK) skips stock RandomJump until that field is set. (4) The 10 m radius makes bots slower to notice a flanker, though OnDamaged retaliation (0x323108C..0x32310C4) still works. (5) An Attack<->Warning peek oscillation at cover edges is possible, but is now rate-limited by the 0.5 s reaction delay.

| site | expect | new | enc | change |
|---|---|---|---|---|
| 0x387F1D4 | 0xBD431503 | 0x1E211003 | False | AI spread cone 0.8 -> 3.0 deg (RemoteMachineGunOneShot AI branch) |
| 0x4140FC4 | 0x1E231000 | 0x1E211000 | False | RotateToTarget speed min 6 -> 3 |
| 0x4140FC8 | 0x1E251001 | 0x1E231001 | False | RotateToTarget speed max 12 -> 6 |
| 0x4140FA0 | 0x94AE8B2A | 0x1E3C1000 | False | Reaction delay: first AttackState tick at +0.5 s |
| 0x3231A14 | 0x5400148D | 0xD503201F | True | CheckEnemy <15 m: always require line of sight |
| 0x3231C7C | 0x54FFECEC | 0x17FFFF67 | True | CheckEnemy 15-40 m in FOV: always require line of sight |
| 0x32319F4 | 0x1E25D001 | 0x1E249001 | True | CheckEnemy 360-deg radius 15 -> 10 m |
| 0x322E700 | 0x11001E88 | 0x11000E88 | True | FindClosetTarget chase probability 80%+ -> 40%+ |
| 0x322F940 | 0x7100081F | 0x7100141F | True | End-of-burst reload pause 30% -> 60% |
| 0x322C060 | 0x1E229000 | 0x1E209000 | True | Burst length, first 4 enemy bots 5.0 -> 2.5 |
| 0x322C064 | 0x1E221001 | 0x1E201001 | True | Burst length, enemy bots 5+ 4.0 -> 2.0 |
| 0x322E150 | 0x39420668 | 0x52800028 | True | isOptimize site 1/5: AILogic::Update -> CheckStopWalk + RandomJump (loader: only with the Tier 3 H_TICK hook installed, which guards RandomJump) |
| 0x322FDE0 | 0x39420668 | 0x52800028 | True | isOptimize site 2/5: PickAndRoll low-HP hide preference |
| 0x4140D80 | 0x39420668 | 0x52800028 | True | isOptimize site 3/5: SearchState backpedal / turn speed |
| 0x4141040 | 0x39420668 | 0x52800028 | False | isOptimize site 4/5: AttackState blocked-LOS -> Warning 80% |
| 0x41411C4 | 0x39420668 | 0x52800028 | False | isOptimize site 5/5: Warning dwell 1 s -> 2-4 s |
| 0x322E15C | 0x94000009 | 0xD503201F | True | NOP bl CheckStopWalk (keep RandomJump) |

### Tier 2: Tier 1 plus coherent strafing, peeking and retaliation (still word patches only)

Everything in Tier 1, plus real ADAD strafing while shooting. Every AttackState tick, PickAndRoll now strafes left or right 80% of the time (forward/back steps removed, the healthy-bot hide-waypoint branch removed) on 3 m legs at 3.5-4.5 m/s. angularSpeed stays 0 (0x3230130), so RotateToTarget keeps the bot facing the target while it slides. The tick slows from 0.2 s to 0.61 s, so a leg actually develops before the next re-roll: 50% keep going, 50% reverse, 20% stop, giving natural variable-length ADAD. Burst timing is rescaled to the slower tick (bursts of 1.2 s or 0.6 s). Low-HP bots (isOptimize from Tier 1) still prefer hide waypoints, 60%. The Warning cycle becomes a peek cycle: side-step/lean-out goes from 30% to 50% with a properly wall-checked 1 m step, hide goes from 20% to 10%. Bots stop firing and enter Warning on the first tick where line of sight is lost (100%). Bots hit mid-burst by someone else turn on their attacker (80%). OnDamaged also calls PickAndRoll (0x3230D68, 0x323109C), so being shot now triggers a 3 m side-step.

Effort: Low. 15 table entries, no new code.  
Risk: Low-medium. (1) NavMeshAgent acceleration and autoBraking come from the bot prefab and are unknown statically; low acceleration shortens the legs, so tune the speed/tick on device. (2) The slower tick also slows fire on/off decisions and line-of-sight checks to every 0.61 s. The first tick is still governed by Tier 1's reaction delay. (3) The legs play the forward-run animation while sliding sideways (SetPlayerState writes walkDir=(0,1) from rodata 0x12661D0 at 0x322E558); fixing that is Tier 3. (4) Hide waypoints are still just the first NetworkLogic navPoint within 10 m (FindHidePosition 0x322F070), not true cover. (5) Bots may switch targets often in a melee of several bots.

| site | expect | new | enc | change |
|---|---|---|---|---|
| 0x322FFEC | 0x710012FF | 0x71000AFF | True | PickAndRoll: probe left/right only |
| 0x322FDE8 | 0x52800096 | 0x52800116 | True | PickAndRoll: strafe threshold 4 -> 8 |
| 0x322FF98 | 0x1E2F1005 | 0x1E211005 | True | PickAndRoll: strafe leg 1.5 -> 3.0 m |
| 0x322FF30 | 0x1E2E1007 | 0x1E209007 | True | PickAndRoll: SphereCast distance 1.0 -> 2.5 |
| 0x3230110 | 0x1E22D000 | 0x1E219000 | True | PickAndRoll: strafe speed min 5.5 -> 3.5 |
| 0x3230114 | 0x1E235001 | 0x1E225001 | True | PickAndRoll: strafe speed max 6.5 -> 4.5 |
| 0x4140B74 | 0x72A7C988 | 0x72A7E388 | False | AttackState delay 0.2 -> 0.6125 (ctor, OnDamaged path) |
| 0x4140E68 | 0x72A7C988 | 0x72A7E388 | False | AttackState delay 0.2 -> 0.6125 (Search->Attack inline) |
| 0x4141240 | 0x72A7C988 | 0x72A7E388 | False | AttackState delay 0.2 -> 0.6125 (Warning->Attack inline) |
| 0x322F8E0 | 0x1E2C1001 | 0x1E2E1001 | True | fireTime increment 0.5 -> 1.0 per firing tick |
| 0x4141044 | 0x52800109 | 0x52800149 | False | Blocked LOS -> Warning 80% -> 100% (isOptimize path) |
| 0x32305FC | 0x7100081F | 0x7100101F | True | Warnning(): side-step / lean-out 30% -> 50% |
| 0x3230604 | 0x7100101F | 0x7100141F | True | Warnning(): hide waypoint 20% -> 10% |
| 0x32307D4 | 0x1E2C1007 | 0x1E2E1007 | True | Warnning(): side-step probe 0.5 -> 1.0 |
| 0x3230D54 | 0x36000080 | 0xD503201F | True | OnDamaged while firing: always retaliate (80%) |

### Tier 3: new behaviour code via native hooks (C state machines on top of Tier 1+2)

Deliberate peeking: shoot for 1.2-2.5 s (or until reloading), duck to a point where line of sight to the target is blocked, hold 0.8-2 s, step back out to the peek spot with a little lateral jitter, and re-engage after a 0.25-0.4 s reaction delay. Hide moves (PickAndRoll low-HP branch, Warning hide branch) become line-of-sight-aware cover instead of the first waypoint within 10 m. Search becomes last-known-position based instead of tracking the live position through walls. Strafe and backpedal leg animations replace the forward run while sliding. Optionally, a cosmetic vertical hop on RandomJump.

Effort: High. About 300-400 lines of C (peek SM ~150, cover finder ~80, last-seen ~50, walkDir ~40, hop ~30), plus extending the stub generator for skip-original and return values, plus on-device tuning.  
Risk: Medium. OnDamaged calls PickAndRoll (0x3230D68/0x323109C) and can override a cover destination mid-move, so the state machine must tolerate that. Hooking HTProtect-range methods requires the decode guard. A crash in C inside Update takes the match down, so every object pointer needs a null check. The GetWalkDir hook runs for every character every frame, so the bot lookup must be O(1).

| site | expect | new | enc | change |
|---|---|---|---|---|
| 0x4140ECC | 0xFC1D0FE8 | runtime: b <stub within +-128 MiB> | False | HOOK AttackState::Execute entry (peek state machine + last-seen recorder) |
| 0x322F070 | 0xD10283FF | runtime: b <stub within +-128 MiB> | True | HOOK AILogic::FindHidePosition entry (LOS-aware cover) |
| 0x322E5A8 | 0xD102C3FF | runtime: b <stub within +-128 MiB> | True | HOOK AILogic::FindClosetTarget entry (last-known-position search) |
| 0x32A7240 | 0xA9BF4FFE | runtime: b <stub within +-128 MiB> | True | HOOK NetworkCharacter::GetWalkDir entry (strafe/backpedal leg animation) |
| 0x4142594 | 0xA9BE57FE | runtime: b <stub within +-128 MiB> | False | OPTIONAL HOOK RemotePlayerAnimatorControl::PlayerJump entry (cosmetic hop) |

## Verifier corrections (must apply before building)

- Drop the reaction-delay word 0x4140FA0: with OnDamaged re-creating AttackState on 80% of hits while a bot is not
  firing (0x3231074 -> 0x32310B8/0x32310C4), a player who keeps hitting a bot stops it from ever shooting back.
  Move the reaction delay into the Tier 3 hook instead.
- 0x4140D80 is plain text (not encrypted at rest).
- Drop Tier 2's 0x32307D4 (side-step probe): the cast origin is already 0.5 m out, so 1.0 rejects lean-outs near cover.
- 0x3230604 makes the Warning bands 50/10/20/20 (walk-to-target 30% -> 20%), not 'unchanged'.
- No-team modes (3/4/7/8/10/13/14): bots and the player share team 1, so the burst patches 0x322C060/0x322C064 and
  0x3230D54 do nothing there and bots deal the same-team 1.3x damage (0x387F7FC); enemy bots in team modes deal 1.0x.
  A free-for-all damage fix is a separate word (0x387F7FC ldr of 1.3 -> fmov 1.0).
- Acquisition then relies only on the ~enemyLayer Linecast (0x3231AF8): confirm on a device that bots still see a
  player standing in the open at 20-30 m.
- The Search backpedal (0x4140D80) also makes searching bots face away for a whole leg; with the 10 m radius they may
  miss a player ahead. Consider leaving that one isOptimize site stock.
- Tier 2's strafe speeds also slow low-HP retreats and on-hit dodges; under sustained fire bots re-pick a leg per hit.
- Grenade/melee AI fire paths get no spread change; allied bots are nerfed too (no team gate on the AI branch).

## Recommendation

 Ship Tier 1 first. It is 17 one-word table entries with no new code, and it addresses the main complaint (aim far too good) through the plain-text, fully reversible sites: spread 0x387F1D4, rotation 0x4140FC4/0x4140FC8 and reaction 0x4140FA0. On top of that it adds fair awareness (no-LOS acquisitions removed at 0x3231A14/0x3231C7C, 10 m radius at 0x32319F4, chase at 0x322E700), short bursts with more pauses (0x322C060/0x322C064/0x322F940), and the dormant player-like behaviours via all five isOptimize reads plus the CheckStopWalk NOP.
 
 Correction to the Tier 1 table: 0x4140D80 is plain text (above 0x36C6000), so encrypted_at_rest should be false, as the tier's hook_work note says.
 
 Test on device. If bots are too weak, the first knobs are spread 2.5 deg (0x1E209003) and reaction -0.25 s (0x1E3A1000).
 
 Then add Tier 2 (15 more words) for coherent ADAD strafing, the peek-weighted Warning cycle and retaliation. It depends on Tier 1's burst durations and forced isOptimize, so never ship it alone. While testing it, watch the NavMeshAgent acceleration effect on the 3 m legs; tick alternatives are movk 0x72A7D988 (0.4 s) or 0x72A7E988 (0.8 s), with the fireTime increment adjusted to match.
 
 Tier 3 is only worth it after 1+2 are validated. Start with the AttackState::Execute hook (plain text, peek SM plus last-seen recording) and the LOS-aware FindHidePosition hook; these two give the biggest behavioural gain.
 
 Two corrections to the prior research:
 1. The 1.3 damage factor (rodata 0x12642DC, ldr at 0x387F7FC) applies to bots on the player's team. Enemy bots already deal 1.0x, from fmov s2,#1.0 at 0x387F800, selected by fcsel at 0x387F810 when WeaponShoot+0xA0==1, which SetAIParam sets only for team != local team (0x387715C/0x3877174). If a damage nerf is wanted anyway, patch 0x387F800 0x1E2E1002 -> 0x1E2D1002 (0.75x, plain text).
 2. Rodata 0x1264314 (0.8) is shared by the aim spread and PickAndRoll's SphereCast height (0x322FE10). Patch the ldr instruction, never the rodata.
 
 

## embMATCH7 (Bots v2)

Loader code in `hosts/embedded/native/ai_hooks.c` (platform-free parts in `ai_pure.h`, host-tested by
`ai_selftest.c` from `build-boot.sh`). Goal: "hard but fair". Bots should be about a third as lethal as stock (today
about a tenth), through accuracy and turning, not damage multipliers, and they should not track or acquire through walls.
It ran in the embMATCH7 preview on a device (see Status at the top); the effect of each item below on how the bots
play is **expected; to be confirmed on a device**.

### Install groups

The Tier 3 install is split into groups. Each group is installed two-phase (build every trampoline, then flip every
site, with rollback) only after its own hook first words and sentinels read their expected (decoded) values.

| group | hooks | sentinels | marker (off switch) | what it does |
|---|---|---|---|---|
| core | the five embMATCH6 hooks (AttackState::Execute, FindHidePosition, FindClosetTarget, GetWalkDir, RandomJump) | unchanged | `files/cnr_no_t3` (global) | peek state machine, LOS cover, last-seen search, leg directions |
| b1 | none | GetAvatarRecord 0x33BE480 (enc) | none | one-shot `t3: record10=` breadcrumb per level |
| b2 | RotateToTarget 0x3231318 (enc), CheckEnemy 0x32317F4 (enc) | Time.get_deltaTime, Transform.get_rotation, Transform.set_rotation | `files/cnr_no_b2` (install and runtime) | per-bot profiles, no through-wall tracking, per-bot FOV |
| b3 | OnDamaged 0x3230A58 (enc), WeaponShoot::TriggerSpecialSound 0x38787F0, WeaponShoot::TriggerSound 0x3878904 | 9 field-offset words (the game's own loads of DamageEventArgs.Id/Damage, playerId, mEnemyNetworkCharacter, mHandheldPropCtrl, mNetworkCharacter, firePoint, isAIPlayer, SearchState.nextTime) | `files/cnr_no_b3` (install and runtime) | attacker memory, gunshot hearing, Search bots react to both |
| b5 | none | GetHP, GetMaxHP, 4 field/enum words (mPlayerStateManager, FireStatus +0x28, the reload value 3, isReloading) | `files/cnr_no_b5` (install and runtime) | target re-pick, reload rush, low-HP retreat (C in the peek state machine) |
| hns | SendHideNSeekModeAllocRoleRPC 0x331FB3C (slot shape 1: `mov x4, sp` first), the four NetworkCharacter GetHideNSeek* getters, HitBox_Player::TakeDamage 0x320D840, AILogic::FindFarTarget 0x322EA68 (W2; all enc) | 22 (the methods W1 and W2 call and the fields they read; see hide-and-seek.md) | `files/cnr_no_hns` (install and runtime; also W0) | hide and seek W1: bot roles, disguise, death rule, seekers at the draw, mode-7 targeting in H_CHK, AttackState skipped for hiders in H_EXEC; W2: hiding spots, flight, the seekers' sweep (FindClosetTarget in core and FindFarTarget answer a tracked bot's goal; seekers in the blind stock PatrolState look themselves); installed only after core, b2 and b3 ([hide-and-seek.md](hide-and-seek.md)) |

Groups other than core are tried only after core is installed. A group that cannot install logs
`t3: group <name> NOT installed: ...` and leaves core alone. The kill switch is still global: 3 anomalies or
`files/cnr_no_t3` make every hook of every group forward to stock. `files/cnr_no_b2` checked at runtime (every 300
frames) turns group b2 off: its hooks forward to stock and the peek state machine uses the "average" profile. Values b2
already wrote into game objects do not all go back at once: the burst / pause (AILogic +0x70 / +0x74) are put back
once, from H_TICK, to the values found there before the first write (where our value is still in place), but the
AttackState tick (+0x18) is per AttackState object and stays until the bot's next AttackState. The kill switch writes
nothing back: after it, burst / pause stay at the profile values until the bot is initialised again (SetFireParam) and
the tick stays until the next AttackState.
Group b5 is installed only after b3 (`t3: group b5 NOT installed: group b3 not installed` otherwise), and at runtime
its logic runs only while b3 is live too, so `files/cnr_no_b3` also stops B5. Not in this build: B4 (H_FIRE per-bot aim
error), B6 (flank, team call-outs), B3b (switching a Warning bot to Search), the hop (`T3_ENABLE_HOP` 0) and healing.

### B1: global retune (word patches and C constants)

| site | expect (stock) | embMATCH6 | embMATCH7 | meaning |
|---|---|---|---|---|
| 0x387F1D4 | 0xBD431503 | 0x1E211003 (3.0) | 0x1E2F9003 `fmov s3,#1.75` | AI spread cone 1.75 deg |
| 0x4140FC4 | 0x1E231000 | 0x1E211000 (3) | 0x1E239000 `fmov s0,#7` | Attack turn speed min 7 |
| 0x4140FC8 | 0x1E251001 | 0x1E231001 (6) | row deleted (stock 12) | Attack turn speed max 12 |
| 0x322C060 (enc) | 0x1E229000 | 0x1E209000 (2.5) | 0x1E221000 `fmov s0,#4` | burst, enemy bots 1-4 |
| 0x322C064 (enc) | 0x1E221001 | 0x1E201001 (2.0) | 0x1E211001 `fmov s1,#3` | burst, enemy bots 5+ |
| 0x322F940 (enc) | 0x7100081F | 0x7100141F (60%) | 0x71000C1F `cmp w0,#3` | reload pause chance 40% |
| 0x32319F4 (enc) | 0x1E25D001 | 0x1E249001 (10) | 0x1E251001 `fmov s1,#12` | all-round radius 12 m |
| 0x4140E3C | 0x52A84908 | - | 0x52A85188 `mov w8,#70.0` | Search CheckEnemy FOV 50 -> 70 |
| 0x4141214 | 0x52A84908 | - | 0x52A85188 `mov w8,#70.0` | Warning CheckEnemy FOV 50 -> 70 |

C constants: reaction 0.22-0.35 s (cap 0.35), ENGAGE 2.0-3.5 s, HOLD 0.6-1.4 s (cap 3.5 kept). These are the
"average" profile.

### B2: per-bot profiles, H_ROT, H_CHK

Each new table entry gets a profile from a fixed 11-slot pattern (3 rusher, 3 anchor, 1 sniper-ish, 4 average),
restarted on every level reload. A bot whose entry fails validation and is re-inserted gets a profile picked from its
instance id instead. The profile is applied only while group b2 is live.

| profile | turn x | FOV | react s | AttackState tick | burst / pause | engage / hold s | search walk-to-last-seen | other |
|---|---|---|---|---|---|---|---|---|
| rusher | 1.3 | 70 | 0.20-0.30 | 0.5 | 6 / 1.5 | 3-5 / 0.4-0.8 | 6 s | no duck while HP >= 40% of its highest HP; walks x1.15 |
| anchor | 1.0 | 90 | 0.25-0.35 | 0.6125 | 4 / 2.0 | 1.5-2.5 / 1.0-2.0 | 2 s | re-peeks almost the same spot (jitter 0.2 m) |
| sniper-ish | 0.7 | 45 | 0.35-0.50 | 0.6125 | 2 / 2.5 | 1.0-1.5 / 1.0-2.0 | 3 s | walks x0.9 |
| average | 1.0 | 70 | 0.22-0.35 | 0.6125 | 4 / 2.0 | 2.0-3.5 / 0.6-1.4 | 4 s | the B1 baseline |

The spread column of the design (per-bot aim error) needs the H_FIRE hook (B4) and is not applied in this build.

Where each field goes:
- reaction, engage, hold, peek jitter, walk speeds, no-duck rule: the Tier 3 peek state machine (C).
- tick: AttackState.delay (+0x18), written before the stock Execute when it differs (always >= 0.15 s).
- burst / pause: AILogic +0x70 / +0x74, written when the bot enters REACT on a new contact (not at insert: SetFireParam
  runs from a coroutine and could overwrite it). With b2 live this replaces the global burst words for tracked bots.
  The values found before the first write are kept per bot and put back once if b2 is switched off at runtime.
- search: the time H_CLOSE walks straight to the last-seen position (4 s x chase) before it sweeps nearby nav points.
- turn x: H_ROT passes `speed x turn` to the stock RotateToTarget.
- FOV: H_CHK passes the profile FOV as CheckEnemy's angle. Radius 12 m, 40 m and the LOS requirement stay global.

H_ROT, no through-wall tracking: stock RotateToTarget keeps the body yaw on the target's live position, also behind
walls. While a bot is in DUCK/HOLD/PEEK (whatever the age of its last-seen position), or has no line of sight and a
last-seen position younger than 9 s, the hook
turns the body itself (yaw only, same `deltaTime x speed` rate) toward the last-seen position, or in HOLD toward the
corner the target would come round (3 m from the peek spot toward the last-seen position), and skips stock. The hand
pitch keeps its last value meanwhile. With an older last-seen position, or outside AttackState, stock runs.

### B3: awareness (group b3)

H_DMG, attacker memory. The hook reads the attacker's playerId (+0x4) and the damage (+0x8) from the DamageEventArgs
copy the caller passes, looks the attacker up by playerId (+0xCC) in the bot's own enemy list (AILogic+0x30), calls
the stock OnDamaged exactly once, and records a memory only when the stock code actually took HP off (so same-team and
invincible hits leave nothing). The memory is the attacker's position plus an error uniform in a disc of radius
max(1.5 m, 15% of the distance). When the stock code has made the attacker the bot's target (it does so 80% of the time
when the bot is not firing) and the bot does not currently see it, the memory also becomes the last-seen point, so H_ROT
turns toward where the shot came from instead of the attacker's live position, and H_CLOSE searches there. Hits by the
same attacker from about the same place (within max(3 m, 25% of the distance), memory younger than 3 s) keep the first
fuzzed point instead of drawing a new one. While group b3 is live, a bot that dies (through OnDamaged) drops its
memories and its peek phase.

H_SHOT, hearing. Both sound hooks feed one event per weapon per frame (the game calls TriggerSound only when
TriggerSpecialSound returns false, at 4 of its 6 call sites). Knife swings and grenade throws are ignored (by the
return addresses of the melee callers and of GrenadeOneShot / RemoteGrenadeOneShot). The shooter is the weapon's HandheldPropControl.mNetworkCharacter (what the game uses for remote bullets'
team), or, for the local player's weapon, the human in the bot's enemy list. Every tracked bot within 35 m that has the
shooter in its enemy list (this is also the FFA rule: all bots share one team there) and is not in a fight with line of
sight records a heard point: the firePoint position (1.2 m lowered to the feet) moved by 10-20% of the distance in a
random direction. The heard point has hysteresis: while a bot's heard event is younger than 3 s, a shot by another
shooter replaces it only when that shooter is closer than 60% of the current one's distance, and further shots by the
same shooter from within max(3 m, 25% of the distance) of the first one only refresh the event's age (same point, no
new reaction). The hook does one Transform.get_position per shot and only pointer compares otherwise: no allocation,
no Linecast, no il2cpp API.

Consumption (H_TICK, polled every 0.25 s per bot): a bot in SearchState with a new heard or hurt point (event younger
than 3 s) waits 0.2-0.5 s (reaction), then, if it is still in Search and the shooter is still in its live enemy list and
alive, calls SetTarget(shooter) if needed, sets the last-seen point to the fuzzed event position and walks there itself
(SetDestination + SetSpeed with the stock Search speeds 3-4 or 5.5-6.5 m/s, x profile walk speed). It does not touch
SearchState.nextTime: forcing the stock re-route would add the stock 20% roll that sends the bot to WarnningState
(Random(0,10) > 7 at 0x4140C44) to every reaction. The stock re-route that comes on its own schedule (every 1-3 s) asks
FindClosetTarget, and H_CLOSE answers the same last-seen point. A bot re-routes at most once per 1.75 s; a newer point
from the same shooter inside that window only updates the last-seen point quietly.

A target the bot got by ear or by being hit, and has not yet seen, is marked unconfirmed until the peek state machine
sees it (CheckObstacleWithTarget clear). While it is unconfirmed, H_CLOSE never lets stock answer from its live-position
branch (which walks to the target's live position through walls once the last-seen point is older than 9 s); stock
answers from its nav-point branch instead. Warning bots are not switched (B3b, not in this build); Attack bots already
turned via the stock OnDamaged.

### B5: tactics (group b5)

All inside the peek state machine (no new hooks):
- Target re-pick, ENGAGE only, every 0.5 s per bot: score = +100 if it damaged me in the last 3 s, +40 x (1 - HP
  fraction), +30 x (1 - distance/40), +20 for the current target (and -40 while the current target is out of sight),
  -50 when two or more teammate bots are already fighting it. Candidates come from the bot's live enemy list (40 m); only
  the two best that could beat the current target by more than 25 are tested for line of sight, with at most 4
  Linecasts per frame for all bots together. The switch goes through SetTarget; the bot then reacts to the new target
  with its normal reaction delay. HP: bots +0x68 / 100 (what GetHP / GetMaxHP return for them), the human through
  GetHP / GetMaxHP.
- Reload rush, ENGAGE only: when the target starts a reload (human: PlayerStateManager +0x28 == 3; bot: its
  AILogic +0x69), the bot sees it, it is 4-20 m away and the bot has at least 50 HP, the bot walks to 2 m short of the
  target at 5.5 m/s (x profile walk speed) for at most 1.5 s, skipping the duck. The stock AttackState tick keeps
  running, so the bot keeps firing. One rush per reload; it ends early when the reload ends, the bot is close or drops
  below 50 HP.
- Low-HP retreat: below 30 HP (raw +0x68, the stock LowHealth threshold) a bot ducks to cover as soon as it sees its
  target on entering retreat or when hit (no engage timer); after a peek that finds its target it fights for 1.0-1.5 s
  before it ducks again. It holds 3-6 s, does not shorten the hold when hit, peeks only after 2 s without damage (hard
  cap 8 s), and never rushes. Healing stays off.

### Tunables (ai_pure.h)

| name | value | meaning |
|---|---|---|
| AW_HEAR_R | 35 m | hearing radius |
| AW_HEAR_FUZZ0 / 1 | 0.10 / 0.20 | heard position error, fraction of distance |
| AW_HURT_FRAC / AW_HURT_MIN | 0.15 / 1.5 m | attacker memory error radius |
| AW_FRESH | 3 s | events older than this are ignored |
| AW_REACT_MIN / MAX | 0.2 / 0.5 s | Search reaction delay |
| AW_REROUTE_S | 1.75 s | at most one heard/hurt re-route per bot in this window |
| AW_SAME_MIN / AW_SAME_FRAC | 3 m / 0.25 | same shooter within max(3 m, 0.25 x distance) keeps the episode's point |
| AW_CLOSER | 0.6 | another shooter replaces a fresh heard episode only when closer than 0.6 x its distance |
| RP_PERIOD / RP_LC_BUDGET / RP_MARGIN | 0.5 s / 4 per frame / 25 | re-pick cadence, Linecast budget, switch margin |
| RU_DMIN / RU_DMAX / RU_HP / RU_TIME / RU_SPEED | 4 m / 20 m / 50 / 1.5 s / 5.5 m/s | reload rush |
| RT_HP / RT_HOLD_MIN-MAX / RT_QUIET / RT_HOLD_CAP | 30 / 3-6 s / 2 s / 8 s | low-HP retreat |
| RT_ENG_MIN / MAX | 1.0 / 1.5 s | retreating bot's fight after a peek, before it ducks again |

### Breadcrumbs (logcat tag of the loader)

- `t3: hooked AILogic::RotateToTarget ...`, `t3: hooked AILogic::CheckEnemy ...`, `t3: group b2 installed (2 hooks, 3 sentinels)`,
  `t3: group b1 installed (0 hooks, 1 sentinels)`; on failure `t3: group <name> NOT installed: <reason or word>`.
- `t3: profile <name> -> bot <instance id>` once per table insert (`(re-insert)`, `(b2 off: average applied)` suffixes).
- `t3: record10=<n>` once per level. Expected 0, i.e. the game's AI damage factor stays 1.0. Values 1..5 would mean
  bots deal 15-55% damage.
- `t3: stats ...` every 1800 frames now also has `pht=` (seconds in REACT/ENGAGE/DUCK/HOLD/PEEK), `rot=own/total`
  (H_ROT calls that turned the bot themselves), `chk=own/total` (CheckEnemy calls with a profile FOV different from
  the caller's angle), `dmg=memories/OnDamaged calls`, `heard=Search reactions/bot-hearings`, `shot=` (deduped shot
  events), `repick= rush= retreat=` (B5), `pf=` (live entries per profile, rusher/anchor/sniper-ish/average) and `g=` (b2, b3, b5 live as three
  digits).
- `t3: hooked AILogic::OnDamaged ...`, `... WeaponShoot::TriggerSpecialSound ...`, `... WeaponShoot::TriggerSound ...`,
  `t3: group b3 installed (3 hooks, 9 sentinels)`, `t3: group b5 installed (0 hooks, 6 sentinels)`.
- One line each, once per process: `t3: b3 first attacker memory: bot <id> d=<m> fuzz<=<m> last-seen updated|kept`,
  `t3: b3 first heard shot: bot <id> d=<m> (bot|human shooter)`, `t3: b3 first reaction: Search bot <id> turns to a
  damage|gunshot event`, `t3: b5 first re-pick: ...`, `t3: b5 first reload rush: bot <id> d=<m> hp=<n>`,
  `t3: b5 first low-HP retreat: bot <id> hp=<n>`.
- `t3: group b3|b5 disabled by marker ...` when a marker file appears at runtime.

To confirm on a device: the breadcrumbs above, `record10=0`, the time shares in `pht`, that hidden bots stop
tracking through walls (`rot=` own count grows during DUCK/HOLD) and that bots still acquire a player in the open at
20-30 m with LOS-only acquisition and the profile FOVs. Also the player's verdict on difficulty. For B3/B5: that
`dmg=` grows only for real hits by enemies, that a bot shot from behind cover turns toward the fuzzed point instead of
tracking the player through the wall, that `shot=` stays near the real number of shots (dedupe), that bots in Search
walk toward gunfire (`heard=` reactions), that the human's reload shows up as `rush=` (PlayerStateManager +0x28 == 3 is
known only statically), that `retreat=` bots hold longer and still return fire for about a second after a peek, that
Search bots that hear gunfire walk toward it without flipping to Warning more often than stock and without changing
course on every shot, that bots that only heard a player do not home in on the player's live position once the heard
point goes stale, and that frame rate holds with the per-shot hook.
