# Bot behaviour: player-like movement and a fairer aim (design, not built yet)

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
Risk: Low. (1) The aim, rotation and reaction changes stack. If bots become too weak, back off the spread to 2.5 deg (0x1E209003) or the reaction to -0.25 (0x1E3A1000). (2) The reaction-delay path also triggers after a frame hitch longer than 2x the tick (0.4 s), which adds a delay then too. (3) isOptimize visual glitches: the Search backpedal plays the forward-walk animation; jumps are animation-only (no vertical motion; the hitbox may follow the bone animation, unverified). (4) The 10 m radius makes bots slower to notice a flanker, though OnDamaged retaliation (0x323108C..0x32310C4) still works. (5) An Attack<->Warning peek oscillation at cover edges is possible, but is now rate-limited by the 0.5 s reaction delay.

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
| 0x322E150 | 0x39420668 | 0x52800028 | True | isOptimize site 1/5: AILogic::Update -> CheckStopWalk + RandomJump |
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
 
 
