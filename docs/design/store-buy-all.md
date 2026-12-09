# Store "buy all": skins, BP-only and limited items (task 17)

Goal: every not-owned store item whose cell has no tip text can be bought offline with the in-game currency,
including skins (whose confirm window did nothing), battle-pass-only and event-limited items (which showed GO-GET
instead of BUY). Exceptions: monster items flagged by an activity keep their tip and stay locked, and the families
with no store path (icon frames, chat bubbles, sprays, inlay cards, background frames, honor medals, homeland items,
monster skins) and texture packages are not covered. No real payment is involved; the embedded server ignores the
price. Everything below is **expected; to be confirmed on a device**.

Two halves, which must ship together (the loader makes BUY visible; without the server half, the new CommonRequest
buys would hang on the spinner until timeout):

- **Server** (done first): the CommonRequest buy handlers, persistence and the login fields. See the "Store
  CommonRequests (task 17)" paragraph in [infrastructure-map.md](infrastructure-map.md).
- **Loader** (`hosts/embedded/native/boot.c`): nine single-word patches plus one 14-word method body, below.

All addresses are RVAs into `libil2cpp.so` of this exact build (18.6.0, arm64). They are addresses and instruction
encodings for our own patcher, not game code. Every "before" and "after" word was re-decoded with capstone from the
decoded image; all sites lie outside the HTProtect-encrypted range, so the decoded word is the file word.

## Why BUY was missing

- `StoreDetailBtnInfoController::InitPrice` shows BUY only if the item is not owned **and** `hasPrice` **and** the
  `tips` text is empty. The callers set `hasPrice` from `ActivityConfigManager::IsItemShowPrice`, which is false for
  items carrying a `BattlePassVip` / `BattleLimited` / `Season_` flag, or from `!IsLimit` (character and survival tabs).
  With `hasPrice` false, the cell shows GO-GET, which routes to the battle pass window (never active offline).
- `StoreBuyConfirmWindow::OnEvent_BuySkin` is an empty method in this build (prologue, IFix check, epilogue), so the
  confirm window never set up a skin purchase and `reqBuySystemSkin` was never sent.
- Weapon skins also get a "weapon not owned" / level tip (which hides BUY) and an IsLimit GO-GET block that runs after
  InitPrice. The character tab hides config-hidden characters. Weapon effects hide BUY when `IsLimit`.

## Single-word patches (`WORD_PATCHES`, applied once after the settle, with an expect check)

| id | site | rva | expect | new |
|---|---|---|---|---|
| U1 | InitPrice: BUY ignores hasPrice | 0x37D9A94 | 36000599 `tbz w25,#0,..9b44` | d503201f `nop` |
| W3 | InitStore_WeaponSkin: tips = null | 0x37D8CA4 | aa1503e6 `mov x6,x21` | aa1f03e6 `mov x6,xzr` |
| W2 | InitStore_WeaponSkin: skip limited GO-GET | 0x37D8CB8 | 37000200 `tbnz w0,#0,..8cf8` | 14000010 `b ..8cf8` |
| CH | StoreCharacterCtrl::DisplayCharacterItem show-all | 0x3FC0774 | 3607fd48 `tbz w8,#0,..071c` | d503201f `nop` |
| E1 | WeaponConfigurate MemoryBulletHole | 0x421174C | 34000229 `cbz w9,..1790` | 14000011 `b ..1790` |
| E2 | WeaponConfigurate MuzzleFlash | 0x4211CF4 | 34000229 `cbz w9,..1d38` | 14000011 `b ..1d38` |
| E3 | WeaponConfigurate GunBodyEffect | 0x421229C | 34000229 `cbz w9,..22e0` | 14000011 `b ..22e0` |
| E4 | WeaponConfigurate Crosshair | 0x4212E90 | 34000229 `cbz w9,..2ed4` | 14000011 `b ..2ed4` |
| E5 | SoundPanel ApplyBuyButton | 0x41FF86C | 34000c69 `cbz w9,..f9f8` | 14000063 `b ..f9f8` |

- U1 covers all 12 `InitStore_*` callers (weapon, armor, skin, weapon skin, fly effect, monster, character, glider,
  dive effect, guard, strategy tool). The owned flag is untouched, so owned items keep the OWNED tag. A non-empty tip
  still hides BUY (W3 exists for that reason on weapon skins). The older weapon-only emb28 word (0x37D83A0) stays and is
  harmless with U1.
- E1..E5 jump to the not-limited path, which still requires a non-zero price. The server already grants utype 71.

## The skin confirm body (`WORD_GROUPS`, all-or-nothing)

`OnEvent_BuySkin(SkinItemInfo)` 0x4535B94 gets the body its siblings have: `curSkinItemInfo (+0xA0) = skin`,
`curBuyType (+0x90) = 2` (Skin), then `InitPurchaseInfo(null, props.purchasedType (+0x28), props.price (+0x2C), false,
null)` with `props = skin+0x18`. The untouched instructions at 0x4535B9C/0x4535BA0 already hold `x19 = skin`,
`x20 = this`; the body falls into the untouched epilogue at 0x4535BDC. The field store is followed by the GC write
barrier call (0x2BC19F4, `x0 = &field`, `x1 = value`), the same idiom `OnEvent_BuyArmor` uses. The IFix wrapper call
is dropped (no hotfix is loaded offline).

The 14 words SB0..SB13 (0x4535BA4..0x4535BD8, one page) are the `SKIN_BUY_BODY` table in boot.c. A 14-word body cannot
be written atomically, so `apply_word_group` uses an order in which every intermediate state is a valid program:

1. Read all 14 words. If any is unreadable or differs from its expect, write nothing and log `skipped`.
   (If all 14 are already the new words, log `already applied`; a mix of old and new is refused.)
2. Write the staging word SB0 = **`1400000e` = `b 0x4535BDC`** (branch to the epilogue). The method now
   returns at once, which is what it does offline today.
3. Write SB13 down to SB1. They are unreachable while SB0 branches over them.
4. Write the real SB0 (`91028280`, `add x0,x20,#0xa0`). This single aligned store switches the body on.

A write failure in step 3 or 4 leaves the staging branch in place: the method stays a no-op, as before the patch.
Breadcrumb: `g_word_group_state[i]` (0 not tried, 1 skipped, 2 staged, 3 applied, 4 already applied).

## Logcat (tag CNRBOOT)

```
showall: InitPrice BUY ignores hasPrice (U1) @0x... 36000599 -> d503201f
showall: InitStore_WeaponSkin tips=null (W3) @0x... aa1503e6 -> aa1f03e6
showall: ... (W2) ... -> 14000010   (CH) ... -> d503201f   (E1..E4) ... -> 14000011   (E5) ... -> 14000063
showall: applied 22/22 store-list show-all patches
showall-group: OnEvent_BuySkin body staged @0x... 528c8f80 -> 1400000e
showall-group: OnEvent_BuySkin body 14/14 applied (@0x...5ba4..0x...5bd8)
showall-group: 1/1 word groups live
```

Any `skipped` or `FAILED` line means a different game build or a write failure; nothing (or only the harmless staging
branch) was written for that entry.

## Risks and limits (expected; to be confirmed on a device)

- Every touched method begins with an IFix check; a loaded hotfix would bypass the patches. None is expected offline.
- The skin confirm window shows price and currency but no name, and keeps the previous icon (cosmetic).
- The new `OnEvent_BuySkin` body reads `systemSkinProps` (+0x18) and then +0x28/+0x2C inline, without the custom-skin
  branch and null check that `SkinItemInfo::get_PurchaseType`/`get_Price` have. A custom (non-system) skin, or any skin
  with null props, reaching it would fault natively (SIGSEGV at address 0x28) and kill the game; it would **not**
  raise a managed exception. The store lists only system skins, so this is not expected to be reachable (inferred).
  Making it safe would mean calling the two getters, which needs a larger frame (a re-laid-out body).
- U1 shows BUY on every not-owned item with empty tips, including fly effects, monsters and survival props; their buys
  need the server half. Flagged monster items keep a non-empty tip and stay locked (not widened on purpose).
- W3 lets a weapon skin be bought without owning the weapon; it can still only be equipped once the weapon is owned.
- Items with price 0 show BUY with an empty price; the server ignores the price.
- The word patches apply once after the settle (about 8 s after libil2cpp is mapped). A store opened before that keeps
  the old cells until it is reopened.

## Device checklist

1. Logcat after boot: the lines above, no `skipped` / `FAILED`.
2. Skin tab, a BattleLimited or event skin: BUY visible, confirm shows a price, BUY -> server log
   `reqBuySystemSkin(...) -> result=200`; the window closes and the skin shows Owned.
3. Character tab: hidden characters listed; a BP character: BUY -> `BuyCharacterItemRequest` -> Owned in-session.
4. Armor BattleLimited: BUY -> `reqBuySystemArmor`. Weapon skin BattleLimited, weapon not owned: BUY (no tip, no GO-GET)
   -> `reqActiveSystemWeaponSkin`.
5. Fly effect BP: BUY -> `ActiveFlyEffectRequest` then `EquipFlyEffectRequest`. Glider / dive / guard / strategy tool
   limited: BUY -> `UnlockOrUpgradeSurvivalPropsRequest`.
6. Monster item with an empty tip (fresh account, at most 3 equipped): BUY -> `BuyMutationMonsterRequest(itemId=..) ->
   Success +owned`, then `ModifyEquippedMutationMonsterRequest(itemIds=[..]) -> Success`; the loading overlay closes
   at once (no ~31 s wait). Flagged monster items still show their tip and no BUY.
7. Weapon effect limited (WeaponConfigurate and the sound panel): BUY -> `reqBuyWeaponEffect`.
8. Relog: everything above still Owned (and the monster still equipped); no `(unhandled)` lines for any of the
   methods above.
