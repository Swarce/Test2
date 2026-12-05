# Design: patcher (b01)

## Requirements

Turn the player's own copy into an installable APK set that talks to 127.0.0.1, with no game data in our
hands and nothing changed that we do not mean to change. Refuse anything unexpected.

## Decisions

- **Raw zip copy.** Our own small zip reader/writer copies every unchanged entry byte for byte (same
  compressed bytes, same method, same timestamps) instead of recompressing. Smaller risk, faster, and the
  real-game test can compare entries by CRC and size. Zip64, encryption and multi-disk are refused.
- **Alignment without zipalign.** Stored entries (directories included) are aligned to 4 bytes (16 KiB for
  stored `.so`) with the `0xD935` extra record, as zipalign and apksigner do. `zipalign -c -p 4` accepts the
  output (checked in the tests when zipalign is installed).
- **Names are kept exactly.** Entry names must be valid UTF-8 (they always are in APKs); anything else is
  refused rather than re-encoded.
- **In-place literal rewrite.** The new URL is shorter than each original, so it overwrites the original
  bytes and the length field shrinks; offsets stay valid. Exactly one match per literal, no overlap with any
  other literal, version 24–31, or the patcher stops. The known metadata SHA-256 is reported (unknown builds
  are allowed only if the literals match exactly).
- **New `unity_app_guid`** derived from the patched metadata's SHA-256, so Unity re-extracts the metadata
  whenever it changes (research note 07).
- **Asset pack merge**: every bundle listed for a pack must be present and start with `UnityFS`; partial
  packs are refused with advice. Bundles are stored uncompressed like the APK's own.
- **Signing** with `apksigner` (v1+v2+v3) and the player's PKCS#12 key in `~/.config/CNR/`, created with
  `keytool` on first use, readable only by the owner. Losing one of the two key files is an error, not a
  silent new key.
- **Verification** before signing: every entry decompresses with the right CRC and size; no old signature
  files; no router URL left; guid matches; pack config empty. After signing: `apksigner verify`.
- **All or nothing.** Outputs are signed and verified in a staging folder inside `deliver/` and moved into
  place only when everything succeeded; this build's older outputs are removed first.
- **Key continuity.** A warning when an earlier report in `deliver/` names a different certificate, with the
  advice to restore the key rather than uninstall.
- **Report**: input and output hashes, every change, certificate digest, the install command.

## Not done (later builds)

Manifest or DEX changes, the embedded server library (M2), HTProtect handling if the device test needs it.
