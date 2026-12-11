# SDK and ads removal (neutralize, then remove)

Request: "remove all the sdk and ads that's not a dependency". Source analysis: workflow wf_d9287d8d-b9a, five
tracks (ads mediation, analytics/crash/anti-cheat, platform libs, manifest+dex structure and tooling, Unity C#
bridges). Every address below is an RVA in this exact 18.6.0 `libil2cpp.so`; every expect word was read from the
decrypted dump. Nothing from the game is stored in the repo.

## What runs, and from where

- **No Java-side SDK init exists in the game's own code.** `CustomApplication.onCreate`, `StartUpActivity` and
  `CustomUnityPlayerActivity` only build the Unity player and register lifecycle loggers.
- **Process start (before any C#)** runs four ContentProviders. `androidx.startup.InitializationProvider` carries
  `AdsSdkInitializer` (Unity Ads core: sets the app context, launches a coroutine), `WorkManagerInitializer`,
  `ProcessLifecycleInitializer` and `ProfileInstallerInitializer`. The two ironSource lifecycle providers and
  `PicassoProvider` only register callbacks or cache a Context.
- **Everything else starts from C# at the sign-in screen**, through `ToolClass::InitAllSDK` @0x39394AC (static
  run-once). It calls Bugly (dead), `InitTaDataSdk` → `TAData::Init` @0x3204F68 (ThinkingAnalytics), then the
  coroutines `InitAdsSdk(2 s)` → `AdsController::Init` @0x31A6BE8, `InitNetProtectSdk(1 s)` (HTProtect, already
  defanged) and `InitByteDanceSdk(6 s)` (dead).
- **The whole ad stack hangs off `AdsController::Init`.** It runs UMP consent, then `LevelPlay.Init` (app key
  and ad unit ids are in the device logs), then LevelPlay's `AdapterRepository` loads every bundled adapter
  (AdMob, AppLovin, InMobi, ironSource, myTarget, Pangle, Unity Ads, Vungle). Each adapter starts its network SDK.
  `LevelPlayAutoInitializer` does not init in practice because the flag is off, but it is stubbed anyway.
- **ThinkingAnalytics is live, not inert.** Device logs show `Fetched remote config` and `ret code: 0, upload
  message` from its real receiver, with account id, device id and player stats. This breaks the no-tracking rule
  and is the most urgent item. All game call sites funnel through `DataReport::TAReport` @0x31F5AA0. Nothing
  waits on a TA result.
  Stubbing it also removes the `match_process` event that proved the embMATCH1 player path; that is
  intentional, and the loader's `MatchingGame` entry trace now gives the same breadcrumb locally.
- **Dead by constant, no action needed.** `ToolClass::get_IsCNVersion` returns 0 and `get_PublishChannel` returns
  3. That kills Bugly, ByteDance AppLog, CSJ union ads, Quickpass, WeChat and AliPay. None of their Java classes
  are in the dex.
- **Second-order SDKs.** myTracker, ByteDance APM Insight and the AppLovin native crash reporter start only from
  inside their parent ad SDK. They disappear with it.
- **Correction to earlier notes.** `libnms.so` is loaded by Pangle (`PglSupport`), not by HTProtect. The hollow
  stub is harmless and the file goes with Pangle.

## What is load-bearing (never remove)

| Area | Why |
|---|---|
| `libil2cpp`, `libunity`, `libmain`, `lib_burst_generated`, `libcnrsrv`, `libcnrboot` | the game and our server |
| `libhtp2cppdecode.so` + `libhtpseek.so` | HTProtect decode chain, decrypts IL2CPP bodies at runtime |
| CodeStage ObscuredTypes / ObscuredPrefs | the save-data format of every `*DataPrefs`; stubbing corrupts saves |
| `com/unity3d/player`, `com/unity3d/customplayer`, `com/joydo/*` | game shell, native touch, ANR supervisor |
| Play Core asset packs, `gms/tasks`, `gms/common` (+ internal common/base/tasks, dynamic) | Unity's asset-pack wrapper; the ff_late flow is live |
| `androidx.work`, `room`, `sqlite`, `startup`, guava `ListenableFuture` | Play Core's `ExtractionWorker` |
| AndroidX base, kotlin, kotlinx | `CustomUnityPlayerActivity` extends `ComponentActivity` |
| `com/yasirkula`, `com/hippogames`, `com/example/copystring` | share, permissions, notifications, clipboard |
| `NetSecProtect` / `NetSecManager` C# | Photon connect awaits it with a timeout; keep the watchdog defang (task #15) |

Play Games, in-app review and Play Billing are optional features, not dependencies. Play Games is a login
option gated by `IsClosePGSLogin` in our own router's `PlatformConfig`. Billing is reached only via Unity IAP.

## Phase A: neutralize in memory (implemented)

Eleven `EARLY_STUBS` in `boot.c`, all void methods, all expect-checked, applied by the gate thread:

| Method | RVA | Expect |
|---|---|---|
| `AdsController::Init` | 0x31A6BE8 | F81E0FFE |
| `AdsController::ShowInterstisials` | 0x31A7A08 | F81D0FFE |
| `AdsController::ShowInterstitialAdsReally` | 0x31A7C20 | F81E0FFE |
| `AdsController::LoadInterstitial` | 0x31A7200 | F81E0FFE |
| `AdsController::LoadRewardedVideo` | 0x31A7398 | F81E0FFE |
| `AdsController::ShowRewardedVideo` | 0x31A7468 | F81E0FFE |
| `LevelPlay::Init(String,String)` | 0x6C1645C | F81D0FFE |
| `LevelPlayAutoInitializer::Initialize` | 0x6C240B8 | A9BE57FE |
| `TAData::Init` | 0x3204F68 | D101C3FF |
| `DataReport::TAReport` | 0x31F5AA0 | F81D0FFE |
| `HomeWindow::ShowEvaluation` | 0x431D3D0 | A9BE57FE |

Rewarded "watch ad" buttons are deliberately unchanged. `get_isRewardVideoReadyForPlay` @0x31A75B0 null-checks
the ad object at `[this+0x28]`, so it keeps returning false and the game shows "ad not ready", exactly as it does
offline today.

Expected on a device, to be confirmed: eleven new `gate:` lines; no `LevelPlaySDK`, `IntegrationHelper`,
`AppLovinSdk`, `UserMessagingPlatform`, `Ads`, `AdvertisingIdClient` or `ThinkingAnalytics` lines after sign-in;
login, home and single mode unchanged. The Unity Ads `AdsSdkInitializer` and the ironSource providers still run at
process start until Phase B removes them from the manifest.

## Phase A2: rewards without ads, and optional features

Status (2026-12-10): the first item is superseded; the other three are not built.

- **Superseded, not built: grant rewards through the game's own skip path.** The shipped design uses the stock
  coupon skip path instead, answered by the server: every ad ends in `SkipAdsRequest{Coupon}`
  ([online-full.md](online-full.md) §3.5), with no client patch. The original plan: `FreeADSCtrl::RealWatchAds` broadcasts
  `eGameEvent_FreeADSEnter` with `mov w1,wzr` @0x3F7110C (`2A1F03E1`). Changing it to `mov w1,#1` (`52800021`) and
  stubbing `get_isRewardVideoReadyForPlay` to return 1 makes every watch-ad button go `ShowWindow(true)` →
  `AdsIsSuccess(true)` → `OnGetReward`, with no SDK. It must ship together with server handlers for the reward
  requests (`WatchAdsOfGiftpackEvent`, `SpecialBossWatchAds`, `SkipAdsRequest`/`ReceiveAdsRewards` via
  `ReqCommonRequest`, newbie reward, per-`AdsPosEnum` watch rewards). Otherwise the loading overlay from
  `RequestServerResultCtrl` stays up.
- **Not built: server-side switches.** Set `HasIapPurchased=true` and the `CloseAdFreePurchase` back-switch, which also
  suppresses interstitials and the remove-ads upsell. Put `{"IsClosePGSLogin":true,...}` into
  `GetServerAddrResponse.PlatformConfig` (field 3). The review and Bugly key names still need verifying in
  `BackSwitchManager`.
- **Not built: IAP.** Stub `UnityPurchasing::Initialize` @0x6D4D304 (`D10183FF`) or `CRPaymentDirector::InitProduct`
  @0x343DA58 (`D104C3FF`). First check that the store UI does not read product tables built there, then tap a
  purchase on a device to confirm the null-controller path fails cleanly.
- **Not built: Play Games.** Stub `PgsSdkInitializer::IsGooglePlayServicesAvailable` @0x30997B4 → 0 and `InitPgsSDK`
  @0x3098940 → 0.

## Phase B: physical removal (needs tooling)

Order, lowest risk first, re-running a reference-integrity scan after each stage:

1. **Native libs** (plain zip delete, already supported): `libapplovin-native-crash-reporter.so`,
   `libapminsighta.so`, `libapminsightb.so`, `libpglarmor.so`, `libbuffer_pgl.so`, `libfile_lock_pgl.so`,
   `libtt_ugen_layout.so`, `libnms.so`. Each is loaded only by classes inside a removable ad cluster.
2. **Manifest** (needs an AXML element deleter, generalized from `axml_inject.py`). Remove the `AdsSdkInitializer`
   meta-data inside `InitializationProvider` in the same build as the Unity Ads dex, or androidx.startup throws
   `ClassNotFoundException` at launch. Also remove the two ironSource providers, `PicassoProvider`, about 56 ad
   activities, the ad services, the ThinkingAnalytics service and receiver, the AD_ID / ADSERVICES / READ_PHONE_STATE
   / OAID-vendor permissions and the device-id `<queries>`.
3. **Dex**, leaves first: Pangle+bykv+pgl+apm+tiktok → InMobi+Picasso → Vungle → myTarget+myTracker+media3 →
   AppLovin → Unity Ads/services/scar/gatewayprotocol/protobuf → Facebook ads → ironSource/LevelPlay hub → GMA
   ads + UMP + privacysandbox → `cn/thinkingdata`. About 22,000 of 42,800 classes. Needs a dex rewriter. Options:
   smali-dexlib2 from Google Maven, R8/D8 with a keep list, or a pure-Python class_def pruner. None is on the box
   yet; the analysis found dl.google.com reachable. The keep list is the load-bearing table above plus every
   class named in the manifest and in a C# `AndroidJavaClass` literal.
4. **Resources** last and cosmetic: `applovin_*`, `admob_*`, `tt_*`, `assets/iads`, `assets/ad-viewer`.

Kill-lists will be committed data files, one per stage, so every stage stays reversible.
