# 01 Client overview

## Findings

- `com.joydo.minestrikenew` 18.6.0 (versionCode 1362), Unity 2022.3.62f2c1, IL2CPP, arm64-v8a only.
- Shipped as an app bundle: base APK (managed metadata, assets, 1,331 entries) + `config.arm64_v8a` split
  (17 native libraries including `libil2cpp.so`, `libunity.so`, `libNetHTProtect.so`) + fast-follow asset
  pack `ff_late` (53 Addressables bundles, about 93 MB).
- Native libraries are stored deflated, so Android extracts them at install time.
- Application class `com.unity3d.customplayer.CustomApplication` (minimal `onCreate`), launcher
  `com.unity3d.customplayer.StartUpActivity`. Target SDK 36.
- Backend: Riovox platform (router, frontend API, NetworkV2 gateway, storage, resources) and KBEngine.
  Third-party SDKs: AppLovin, Pangle, APM Insight, NetEase HTProtect, Google Play Billing and Asset Delivery.
- An old `main.1282.*.obb` may be left on devices from an earlier version; 18.6.0 does not use an OBB
  (no split-binary assets are referenced and Play does not deliver one).

## Evidence

APK listings; `assets/bin/Data/boot.config`; metadata header (v31); Cpp2IL type list; the decoded
AndroidManifest.

## Confidence

High.
