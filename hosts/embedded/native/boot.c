// libcnrboot.so — the in-APK loader + client-patch engine.
//
// The patcher adds this library to the arm64 split and injects a DT_NEEDED for it into an early-loaded
// library (libmain.so), so the dynamic linker brings it in at process start. Its ELF constructor runs on
// load and spawns three background threads (the third, the sign-in gate patch, is described above
// GATE_PATCHES below):
//
//   1. the server thread: dlopen("libcnrsrv.so") and call cnr_start() — the NativeAOT in-APK server
//      (device-confirmed in docs/design/embedded-server.md, "Device run 1").
//   2. the patch thread: once libil2cpp.so is mapped (and HTProtect has decoded its code segment),
//      overwrite a small set of store-visibility methods so the store shows every item, including
//      hidden/unreleased ones, for offline single-player. Each target is a managed method whose il2cpp-compiled
//      body we replace in memory with a two-instruction stub that returns a constant (false for an "IsHide…"
//      gate, true for an "IsShow…" gate). The game then lists and lets the player buy everything; the embedded
//      KBE server answers each buy with success (see server/Services/Kbe), so the (effectively infinite)
//      currency is spendable.
//
// The KBEngine heartbeat (which would otherwise make the client close its own connection at the lobby) is
// handled server-side, not here: the embedded server answers each client tick with onAppActiveTickCB(47). See
// server/Services/Kbe/KbeListener.cs and docs/research/04-kbengine.md.
//
// This is applied only to the player's own copy, offline, single-player — never shipped as a patched binary
// and never used against multiplayer (out of scope). See docs/research/06-integrity.md for the HTProtect CRC
// question this intersects: an in-memory code edit may be noticed by an integrity check; the device run
// (every patch is logged to logcat tag CNRBOOT) tells us whether it holds and which gates remain.
//
// The method RVAs are offsets into libil2cpp.so for THIS build (com.joydo.minestrikenew 18.6.0, arm64),
// recovered from the method map; they are not game code, only addresses. They must be re-derived for any
// other build. No game file, asset, or key lives here or anywhere in the repo.

#define _GNU_SOURCE // process_vm_readv
#include <android/log.h>
#include <dlfcn.h>
#include <errno.h>
#include <stdio.h>
#include <sys/uio.h>
#include <pthread.h>
#include <unistd.h>
#include <stdint.h>
#include <string.h>
#include <sys/mman.h>
#include <link.h>
#include <elf.h>
#include <signal.h>
#include <ucontext.h>
#include <stddef.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <linux/seccomp.h>
#include <linux/filter.h>
#include <linux/audit.h>
#include "stub.h"
#include "https_bridge.h"

#define TAG "CNRBOOT"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO,  TAG, __VA_ARGS__)
#define LOGW(...) __android_log_print(ANDROID_LOG_WARN,  TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, TAG, __VA_ARGS__)

// ---- the in-APK server -------------------------------------------------------------------------
typedef int (*start_t)(const char *, int, int);
typedef int (*set_transport_t)(const cnr_native_transport_v1 *);
typedef void (*game_state_t)(int32_t);
#define CNR_FILES_DIR "/data/data/com.joydo.minestrikenew/files"
// libcnrsrv's cnr_game_state (embLIVE2 F1: workshop presence), or null (an older libcnrsrv, or not loaded yet). Set once
// by the server thread; read by the ChangeGameStateTo handler on the game's main thread.
static game_state_t g_game_state_fn;

static void *server_thread(void *_unused) {
    (void)_unused;
    LOGI("server thread: loading libcnrsrv.so");
    void *h = dlopen("libcnrsrv.so", RTLD_NOW | RTLD_GLOBAL);
    if (!h) { LOGE("dlopen libcnrsrv.so failed: %s", dlerror()); return 0; }
    start_t start = (start_t)dlsym(h, "cnr_start");
    if (!start) { LOGE("dlsym cnr_start failed"); return 0; }
    // HTTPS bridge hand-over (design §L.2.4, checker C1): a function table, before cnr_start, so libcnrsrv never has
    // to DllImport libcnrboot (which has no soname and could be loaded a second time, constructor and all). An older
    // libcnrsrv has no cnr_set_native_transport: no live workshop, nothing else changes. No JNI happens here; the
    // JavaVM is looked up only on the first bridge request (the live gallery, when the player opens it).
    cnrboot_https_init(CNR_FILES_DIR);
    set_transport_t set_transport = (set_transport_t)dlsym(h, "cnr_set_native_transport");
    if (set_transport) {
        int trc = set_transport(cnrboot_https_transport());
        if (trc == 0) LOGI("https: transport handed to libcnrsrv");
        else LOGW("https: libcnrsrv refused the transport (%d)", trc);
    } else LOGI("https: libcnrsrv has no cnr_set_native_transport (no live workshop)");
    game_state_t gs = (game_state_t)dlsym(h, "cnr_game_state");
    if (gs) LOGI("game state: libcnrsrv takes scene changes (workshop presence)");
    else LOGI("game state: libcnrsrv has no cnr_game_state (only workshop requests count as workshop use)");
    int rc = start(CNR_FILES_DIR, 0, 0);
    if (gs && rc == 0) __atomic_store_n(&g_game_state_fn, gs, __ATOMIC_RELEASE);
    LOGI("cnr_start returned %d", rc);
    return 0;
}

// ---- client patch: force store-visibility gates so every item (incl. hidden) shows -------------
//
// The stub is two instructions: `movz w0, #ret_val; ret`.
//   ret_val 0 => the method returns false (for "IsHide…InStore" gates: nothing is hidden).
//   ret_val 1 => the method returns true  (for "IsShow…InStore" gates: everything is on the shelf).
typedef struct { const char *name; uint64_t rva; int ret_val; } cnr_patch_t;

static const cnr_patch_t PATCHES[] = {
    // Per-weapon store hide flag — the direct "hidden weapons" control. false => show every weapon.
    { "NewUserDataPrefs::IsHideWeaponInStore", 0x3401ADCULL, 0 },
    // Activity/event gating of what appears on the shelf. true => show event/limited items too.
    { "ActivityConfigManager::IsWeaponShowInStore",              0x30C1410ULL, 1 },
    { "ActivityConfigManager::IsItemShowInStore(str,Props,u32)", 0x30C1198ULL, 1 },
    { "ActivityConfigManager::IsItemShowInStore(str)",           0x30C1278ULL, 1 },
    // (emb25 tried 14 per-item IsShowStore getter stubs here; device-confirmed ineffective — the store
    // list-builders apply IsShowStore AND one/two activity ShowInStore gates, so items passing the getter are
    // still dropped by the activity gate. Replaced by the WORD_PATCHES "show-all" branches below, which bypass
    // every gate at the list-builder. Getters reverted to avoid blanket price/flag overrides.)
};
#define N_PATCHES ((int)(sizeof(PATCHES) / sizeof(PATCHES[0])))

// --- mid-method word patches: overwrite ONE 32-bit instruction inside a method (not its entry). The shop
// "show everything" fix. Each store list-builder filters the (full, gallery-identical) config item set by
// get_IsShowStore AND one/two activity ShowInStore gates, so stubbing the getters alone was insufficient
// (emb25, device-confirmed): an item passing IsShowStore is still dropped by the activity gate. Instead we
// retarget the IsShowStore skip-branch (a `tbz` that jumps to loop-continue) straight to the item-APPEND
// block, bypassing the getter AND every activity gate in one 4-byte write; the append blocks reload the
// list/item from loop-stable registers (verified on the decoded image), so the redirect is self-contained.
// Applied after settle with an expect check (the decoded "before" word) so a wrong/undecoded build is never
// half-patched. Price + buyability need no patch: a listed item shows its config price via the live cell and
// its buy reaches a reqBuy* RPC the embedded server already answers with success. This bypasses event/time
// gates too (intended for show-everything), so time-limited items always appear.
typedef struct { const char *name; uint64_t rva; uint32_t expect; uint32_t word; } cnr_word_patch_t;

static const cnr_word_patch_t WORD_PATCHES[] = {
    { "StoreWeaponListCtrl::DisplayWeapons show-all",        0x3FC9598ULL, 0x36000880u, 0x1400002Cu }, // -> append 0x3FC9648
    { "StoreArmorListCtrl::DisplayArmors show-all",          0x3FBE54CULL, 0x36000AC0u, 0x14000038u }, // -> append 0x3FBE62C
    { "StoreSkinListCtrl::DisplaySkins show-all",            0x3FC7B60ULL, 0x3607FEE0u, 0x140000D6u }, // -> append 0x3FC7EB8
    { "StoreWeaponSkinListCtrl::DisplayWeaponSkins show-all", 0x3FCA62CULL, 0x3607F8E0u, 0xD503201Fu }, // nop the skip tbz
    // embMATCH7: WarehouseCtrl::CheckWarehouseNewTips(7 GameObjects) 0x3F9875C throws an NRE on the first null tip
    // object (each `cbz xN, throw` at the sites below). It is a listener of event 0x99B, which the STORE's
    // StoreArmorSelector::OnChange_ArmorType also broadcasts (CheckStoreArmorNewTips, bl 0x3764768) BEFORE it calls
    // StoreArmorListCtrl::DisplayArmors (bl 0x37647A0). After the Warehouse window has been opened its listener stays
    // registered with a null tip field, so the throw escapes OnChange_ArmorType and the store armor shelf is never
    // filled (device log 09_12: NRE at CheckWarehouseNewTips <- Broadcast <- StoreArmorSelector.OnChange_ArmorType).
    // Make it null-safe: each null skips only its own SetActive; the last one returns through the shared epilogue
    // at 0x3F987D8 (ldp x20,x19 / ... / add sp / ret). Words decoded with capstone from the recon image.
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 1", 0x3F98800ULL, 0xB4000779u, 0xB40000B9u }, // cbz x25 -> 0x3F98814
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 2", 0x3F98820ULL, 0xB4000678u, 0xB40000B8u }, // cbz x24 -> 0x3F98834
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 3", 0x3F98840ULL, 0xB4000577u, 0xB40000B7u }, // cbz x23 -> 0x3F98854
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 4", 0x3F98860ULL, 0xB4000476u, 0xB40000B6u }, // cbz x22 -> 0x3F98874
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 5", 0x3F98880ULL, 0xB4000375u, 0xB40000B5u }, // cbz x21 -> 0x3F98894
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 6", 0x3F988A0ULL, 0xB4000274u, 0xB40000B4u }, // cbz x20 -> 0x3F988B4
    { "WarehouseCtrl::CheckWarehouseNewTips null-safe tip 7", 0x3F988C0ULL, 0xB4000173u, 0xB4FFF8D3u }, // cbz x19 -> ret path 0x3F987D8
    // (emb27 NOPped InitPrice's `tbz w26,#0,#0x37D9A88` @0x37D99E0 to force the buy button — WRONG: w26 is the
    // "owned" flag and [this+0x48] is the OWNED button, so it made every weapon show "owned". Reverted.)
    //
    // emb28 buy-button for not-for-sale WEAPONS, done correctly (workflow-verified). In InitPrice(bool hasPrice
    // =w25, bool isOwn=w26, ...) the BUY button is mBuyBtn [this+0x60], SetActive(true) at 0x37D9AC4 reachable
    // iff isOwn==false AND hasPrice==true AND tips empty. InitStore_Weapon passes tips=null always, so the ONLY
    // thing suppressing BUY on a not-owned weapon is hasPrice=false (= ActivityConfigManager::IsItemShowPrice,
    // false for not-for-sale/activity-gated items). Force hasPrice=true at the single store site: `mov w22,w0`
    // (store IsItemShowPrice result) -> `movz w22,#1`; w22 feeds hasPrice at both InitPrice call sites (exchange
    // `and w1,w22,#1` @0x37D83EC and price @0x37D8568). isOwn (w26) is untouched, so genuinely-owned weapons
    // keep the OWNED tag (does NOT repeat emb27). Buy taps reach OnClick_BuyBtn -> BuyItem -> StoreBuyConfirm ->
    // reqBuySystemWeapon/reqExchangeSystemWeapon, which the server grants. Weapon-scoped by design (other tabs
    // have their own InitStore_* hasPrice site; extend the same way if they also hide buy). Game.PL region.
    { "InitStore_Weapon force hasPrice (show buy)", 0x37D83A0ULL, 0x2A0003F6u, 0x52800036u },
    // Kill the auto-equip-on-buy burst (the "a slot fills itself on warehouse open" bug). In
    // CommonCtrl::OnBuySystemWeaponResult (0x3F2DEE4) the bought weapon is auto-equipped when arg3 ==
    // GetSystemWeaponMinLv(id): `bl CommonCtrl::AutoEquipWeapon` @0x3F2E14C. Our login replay of
    // onBuySystemWeaponResult(result=200, id, arg3=0) — which exists ONLY to fire the weapon-list refresh event
    // (eServerEvent_SystemWeapon_BuyResult=30, broadcast BEFORE this gate, so the inventory grid still renders) —
    // matches minLv==0 for ~12 of the 18 owned weapons. Each fires AutoEquipWeapon -> an EquipWeaponRequest for
    // the first-free slot computed from the not-yet-updated equipped dict, so all 12 land on the SAME slot and
    // clobber it on every (re)login. NOP the single BL: the refresh event and grid render are untouched; only the
    // auto-equip is removed, for the replay and for genuine purchases alike (buy then equip from inventory).
    // AutoEquipWeapon's two other callers (Sakura2019, WeaponDebrisExchange) are not affected. Raw word verified
    // 0x94000008 (BL +0x20) against libil2cpp.so.
    { "CommonCtrl::OnBuySystemWeaponResult kill auto-equip", 0x3F2E14CULL, 0x94000008u, 0xD503201Fu },
    // (Warehouse name-list redirect REVERTED for embINV8: embINV7 redirected the bl at 0x3FE2858
    // 0x30FF384 -> 0x30FE784, but on-device the inventory Weapon grid stayed empty with "Count: ???" and the
    // symptom was byte-identical before/after — so the name source is NOT the cause. "Count: ???" is the
    // untouched UI-prefab placeholder, meaning WarehouseWindow's weapon-refresh handler received a null/empty
    // list or never ran (five-agent workflow w5v7j6snv, unanimous). The bug is downstream of DisplayWeapons'
    // name list. This build removes the redirect (native source restored) and instead installs a read-only
    // entry-capture hook on DisplayWeapons (install_capture_hook) so the diag can read the ctrl's built list
    // [this+0x38] and settle whether DisplayWeapons runs / builds a list / dispatches null.)
    //
    // Task 17 "buy all" (docs/design/store-buy-all.md). Every expect/new word was re-decoded with capstone from the
    // decoded image; all sites are outside the HTProtect-encrypted range, so the decoded word is the file word.
    // U1: InitPrice(hasPrice=w25, isOwn=w26, ..., tips=x23): BUY [this+0x60] is shown iff !isOwn && hasPrice &&
    // IsNullOrEmpty(tips). NOP the hasPrice test so every not-owned item with empty tips shows BUY (12 InitStore_*
    // callers: weapon, armor, skin, weapon skin, fly effect, monster, character, glider, dive, guard, strategy tool).
    // isOwn is untouched (owned items keep OWNED). Supersedes the weapon-only emb28 word above (kept, harmless).
    { "InitPrice BUY ignores hasPrice (U1)",                 0x37D9A94ULL, 0x36000599u, 0xD503201Fu }, // tbz w25,#0,#0x37d9b44 -> nop
    // W2/W3: InitStore_WeaponSkin. W3 passes tips=null to InitPrice (drops the "NotOwnedWeapon"/level tips that
    // would still hide BUY); W2 skips the IsLimit GO-GET post-block that runs after InitPrice regardless of price.
    { "InitStore_WeaponSkin tips=null (W3)",                 0x37D8CA4ULL, 0xAA1503E6u, 0xAA1F03E6u }, // mov x6,x21 -> mov x6,xzr
    { "InitStore_WeaponSkin skip limited GO-GET (W2)",       0x37D8CB8ULL, 0x37000200u, 0x14000010u }, // tbnz w0,#0,#0x37d8cf8 -> b #0x37d8cf8
    // CH: StoreCharacterCtrl::DisplayCharacterItem show-all: NOP the (IsShowStore && activity) skip so the loop
    // falls into the unchanged append block.
    { "StoreCharacterCtrl::DisplayCharacterItem show-all (CH)", 0x3FC0774ULL, 0x3607FD48u, 0xD503201Fu }, // tbz w8,#0,#0x3fc071c -> nop
    // E1..E5: WeaponConfigurateWindow effect panels hide BUY when EffectWeapon.IsLimit (+0x3C). Branch straight to
    // the not-limited path, which still requires a non-zero price (+0x38). The server already grants utype 71.
    { "WeaponConfigurate MemoryBulletHole BUY on limited (E1)", 0x421174CULL, 0x34000229u, 0x14000011u }, // cbz w9 -> b #0x4211790
    { "WeaponConfigurate MuzzleFlash BUY on limited (E2)",      0x4211CF4ULL, 0x34000229u, 0x14000011u }, // cbz w9 -> b #0x4211d38
    { "WeaponConfigurate GunBodyEffect BUY on limited (E3)",    0x421229CULL, 0x34000229u, 0x14000011u }, // cbz w9 -> b #0x42122e0
    { "WeaponConfigurate Crosshair BUY on limited (E4)",        0x4212E90ULL, 0x34000229u, 0x14000011u }, // cbz w9 -> b #0x4212ed4
    { "SoundPanel ApplyBuyButton BUY on limited (E5)",          0x41FF86CULL, 0x34000C69u, 0x14000063u }, // cbz w9 -> b #0x41ff9f8
};
#define N_WORD_PATCHES ((int)(sizeof(WORD_PATCHES) / sizeof(WORD_PATCHES[0])))

// --- all-or-nothing word groups: several consecutive words that only make sense together (a new method body).
// Applied after WORD_PATCHES with a safe write order, so every intermediate state is a valid program:
//   1. read every word; if any differs from its expect, write nothing (log once);
//   2. write w[0] = stage0, a branch over the whole group to the method's untouched epilogue (the method then
//      returns at once, which is what it does offline today);
//   3. write w[n-1] .. w[1] (unreachable while w[0] branches over them);
//   4. write the real w[0] last: one aligned store switches the new body on.
// A failure in 3 or 4 leaves the staging branch in place (safe, same behaviour as before the patch).
typedef struct { const char *name; const cnr_word_patch_t *w; int n; uint32_t stage0; } cnr_word_group_t;

// Task 17 skin confirm body. StoreBuyConfirmWindow::OnEvent_BuySkin(SkinItemInfo) 0x4535B94 is an empty method
// offline (prologue + IFix check + epilogue), so the skin confirm BUY never sends reqBuySystemSkin. Give it the
// body its siblings have: curSkinItemInfo(+0xA0) = skin; curBuyType(+0x90) = 2 (Skin);
// InitPurchaseInfo(null, props.purchasedType(+0x28), props.price(+0x2C), false, null) with props = skin+0x18.
// On entry the untouched 0x4535B9C/0x4535BA0 set x19 = skin, x20 = this; the body falls into the untouched
// epilogue at 0x4535BDC. Field store + GC write barrier (bl 0x2BC19F4, x0 = &field, x1 = value) is the idiom
// OnEvent_BuyArmor uses. Every word re-decoded with capstone from the decoded image.
static const cnr_word_patch_t SKIN_BUY_BODY[] = {
    { "SB0",  0x4535BA4ULL, 0x528C8F80u, 0x91028280u }, // mov w0,#0x647c          -> add x0,x20,#0xa0
    { "SB1",  0x4535BA8ULL, 0xAA1F03E1u, 0xF9000013u }, // mov x1,xzr              -> str x19,[x0]
    { "SB2",  0x4535BACULL, 0x97E1415Cu, 0xAA1303E1u }, // bl IsPatched            -> mov x1,x19
    { "SB3",  0x4535BB0ULL, 0x36000160u, 0x979A2F91u }, // tbz w0,#0,#0x4535bdc    -> bl 0x2bc19f4 (write barrier)
    { "SB4",  0x4535BB4ULL, 0x528C8F80u, 0x52800048u }, // mov w0,#0x647c          -> mov w8,#2
    { "SB5",  0x4535BB8ULL, 0xAA1F03E1u, 0xB9009288u }, // mov x1,xzr              -> str w8,[x20,#0x90]
    { "SB6",  0x4535BBCULL, 0x97E14139u, 0xF9400E68u }, // bl GetPatch             -> ldr x8,[x19,#0x18]
    { "SB7",  0x4535BC0ULL, 0xB4000140u, 0xB9402902u }, // cbz x0,#0x4535be8       -> ldr w2,[x8,#0x28]
    { "SB8",  0x4535BC4ULL, 0xAA1403E1u, 0xB9402D03u }, // mov x1,x20              -> ldr w3,[x8,#0x2c]
    { "SB9",  0x4535BC8ULL, 0xAA1303E2u, 0xAA1403E0u }, // mov x2,x19              -> mov x0,x20
    { "SB10", 0x4535BCCULL, 0xA9414FF4u, 0xAA1F03E1u }, // ldp x20,x19,[sp,#0x10]  -> mov x1,xzr
    { "SB11", 0x4535BD0ULL, 0xAA1F03E3u, 0x2A1F03E4u }, // mov x3,xzr              -> mov w4,wzr
    { "SB12", 0x4535BD4ULL, 0xF84207FEu, 0xAA1F03E5u }, // ldr x30,[sp],#0x20      -> mov x5,xzr
    { "SB13", 0x4535BD8ULL, 0x17DB892Fu, 0x97FFFF08u }, // b __Gen_Wrap_41         -> bl 0x45357f8 InitPurchaseInfo
};
#define N_SKIN_BUY_BODY ((int)(sizeof(SKIN_BUY_BODY) / sizeof(SKIN_BUY_BODY[0])))

static const cnr_word_group_t WORD_GROUPS[] = {
    { "OnEvent_BuySkin body", SKIN_BUY_BODY, N_SKIN_BUY_BODY, 0x1400000Eu }, // stage0 = b #0x4535bdc (epilogue)
};
#define N_WORD_GROUPS ((int)(sizeof(WORD_GROUPS) / sizeof(WORD_GROUPS[0])))

static uintptr_t g_il2cpp_base;

static int find_il2cpp_cb(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size; (void)data;
    if (info->dlpi_name && strstr(info->dlpi_name, "libil2cpp.so")) {
        g_il2cpp_base = (uintptr_t)info->dlpi_addr;
        return 1; // stop
    }
    return 0;
}

static int write_stub(uintptr_t addr, int ret_val) {
    uint32_t insn[2];
    cnr_encode_return_stub(insn, ret_val);

    long ps = sysconf(_SC_PAGESIZE);
    uintptr_t page = addr & ~((uintptr_t)ps - 1);
    size_t span = (addr + sizeof(insn)) - page;

    // Keep EXEC set the whole time: request R+W+X in one call, write, flush the i-cache, and leave the page
    // executable. We must NOT drop EXEC and restore it: on Android W^X/SELinux a page made writable cannot
    // regain execute in an app domain, so a write(RW)->restore(RX) sequence leaves the page non-executable and
    // the next call into it instruction-aborts (SIGSEGV SEGV_ACCERR). HTProtect decrypts IL2CPP code into these
    // pages at runtime, so this process's domain already permits write+execute here. If R+W+X is refused we do
    // NOT write a half-patch (which would also leave the page wrong) — we fail cleanly and the caller logs it.
    if (mprotect((void *)page, span, PROT_READ | PROT_WRITE | PROT_EXEC) != 0) return -errno;
    memcpy((void *)addr, insn, sizeof(insn));
    __builtin___clear_cache((char *)addr, (char *)addr + sizeof(insn));
    return 0;
}

// ---- client patch: the sign-in "extra files" gate ----------------------------------------------
//
// During sign-in, SignInLoadingWindow's ResouceDownload step calls ResourceCheckManager.ReqDownloadFiles ->
// ExtraFileInitialize -> BytesStorageService.TryInitialize (the player's cloud-saved UGC content). Offline that
// init fails, and the callback goes to ResourceCheckManager.OnExtraFileInitializeError, which reports two
// login_progress steps and broadcasts eGameEvent_MessageEnter with an error box; its button runs
// BackToSignInTypeWindow (exit loading, enter the sign-in screen). That is the "tap, tap, logged in again"
// loop of emb11/emb12: both device logs show the two login_progress events 1 ms apart right before it.
//
// The success path ends (after downloading the player's own files, of which an offline player has none) in
// ResourceCheckManager.OnDownloadSelfShareFilesCompleted, which broadcasts eGameEvent_LoginResouceDownloadCompelete;
// SignInLoadingWindow listens for it and continues (ResouceDownloadCompelete -> CheckTempUGCFile -> ... ->
// SignInCompelete -> home). So we replace the first instruction of OnExtraFileInitializeError with a tail
// branch to OnDownloadSelfShareFilesCompleted: "nothing to download" instead of "error, back to sign-in".
// Both are static, argument-less methods, so the tail call needs no register setup.
//
// Timing: this gate fires ~6 s after launch, before the 8 s settle of the store patches, so it is applied by
// its own thread as soon as both methods' first words read back as their decoded prologues (HTProtect
// decrypts the code segment at runtime; the expected words come from the runtime dump and match the "was"
// words the device logged for the store patches). Reads never fault: see read_word.
typedef struct {
    const char *name;
    uint64_t rva;        // method whose entry we overwrite
    uint32_t expect;     // its decoded first word
    uint64_t target_rva; // where it should go instead
    uint32_t target_expect;
} cnr_branch_patch_t;

static const cnr_branch_patch_t GATE_PATCHES[] = {
    { "ResourceCheckManager::OnExtraFileInitializeError -> OnDownloadSelfShareFilesCompleted",
      0x345FA34ULL, 0xD10143FFu /* sub sp,sp,#0x50 */,
      0x3460B78ULL, 0xA9BF4FFEu /* stp x30,x19,[sp,#-0x10]! */ },
    // (embDBG3 tried forcing OnBattleBtnClick @0x35F70D4 -> MatchingAIBattle to launch the offline bot match.
    // REVERTED in embDBG4: device-confirmed the patch applied cleanly but (a) forcing MatchingAIBattle out of its
    // rookie-guide context is INERT — no offlineMode/OnConnectedToMaster/CreateRoom fires, so the launch depends
    // on runtime LobbyManager/connect state the rookie flow sets up first, not just the static intent the trace
    // found; and (b) OnBattleBtnClick is the normal Battle button that opens the game-mode select menu
    // (ShowModeSelectPanel on the non-rookie path), so hijacking it broke mode selection. The offline-match
    // launch must hook the mode-select -> match flow (or set offlineMode + drive the real room-create sequence)
    // rather than cold-calling MatchingAIBattle; see docs/design/offline-matches.md.)
};
#define N_GATE_PATCHES ((int)(sizeof(GATE_PATCHES) / sizeof(GATE_PATCHES[0])))

// Early return-stubs, applied by the gate thread as soon as each target's first word is readable (so before
// the +8 s store settle). They are all `movz w0,#v ; ret` bodies: every target is void or bool and takes no
// arguments we care about. (emb15 tried PadDownloadService::IsPackInBuild -> true to stop the ff_late Play
// download; wrong method — startDownload([ff_late]) still fired. emb23 stubs QueryAndroidPackState instead,
// the state query the retry loop and the gate actually read; see the ff_late block at the end of this array.)
typedef struct { const char *name; uint64_t rva; uint32_t expect; int ret_val; } cnr_early_stub_t;

static const cnr_early_stub_t EARLY_STUBS[] = {
    // --- Self-quit primitives. Every "silent close to the home screen" in the device logs is the game ending
    // itself (CustomUnityPlayerActivity onDestroy, no crash dialog, no tombstone): Application.Quit() is
    // reached from 17 sites (HTProtect wrapper fail paths, HackDectectingManager/ProcessProtecter,
    // ThinkingAnalytics' unhandled-exception handler, AntiIndulgence auto-quit, ...). Making both overloads a
    // no-op removes that whole class of exits; the player leaves with Home/Back as usual.
    { "UnityEngine.Application::Quit()",      0x6C8FCE0ULL, 0xF81E0FFEu /* str x30,[sp,#-0x20]! */, 0 },
    { "UnityEngine.Application::Quit(Int32)", 0x6C8FCA4ULL, 0xF81E0FFEu, 0 },
    // --- Assembly-CSharp anti-cheat managers (ACTk front-end). Awake/Start never start the detectors, the
    // detection callbacks and their quit helper become no-ops.
    { "HackDectectingManager::Awake",                 0x309AB00ULL, 0xF81D0FFEu, 0 },
    { "HackDectectingManager::Start",                 0x309AC4CULL, 0xA9BF4FFEu, 0 },
    { "HackDectectingManager::OnSpeedHackDetected",   0x309AC90ULL, 0xF81E0FFEu, 0 },
    { "HackDectectingManager::OnWallHackDetected",    0x309AD58ULL, 0xF81E0FFEu, 0 },
    { "HackDectectingManager::OnInjectionDetected",   0x309AE20ULL, 0xF81E0FFEu, 0 },
    { "HackDectectingManager::OnTimeCheatingDetected",0x309AEE8ULL, 0xF81E0FFEu, 0 },
    { "HackDectectingManager::ApplicationQuit",       0x309AFB0ULL, 0xF81E0FFEu, 0 },
    { "ProcessProtecter::OnApplicationPause",         0x309B044ULL, 0xF81E0FFEu, 0 },
    { "ProcessProtecter::CheckProcess",               0x309B0B0ULL, 0xD10283FFu, 0 },
    { "ProcessProtecter::ApplicationQuit",            0x309B3D0ULL, 0xF81E0FFEu, 0 },
    // ThinkingAnalytics installs an AppDomain unhandled-exception handler that calls Application.Quit();
    // never install it (Unity's own handler logs and continues).
    { "ThinkingSDKExceptionHandler::RegisterTaExceptionHandler", 0x3A24580ULL, 0xA9BE57FEu, 0 },
    // Multiplayer "cheat protect" window (its only button is Quit).
    { "MutiplayCheatProtectCtrl::Enter",      0x3FB5E90ULL, 0xF81D0FFEu, 0 },
    { "LoadScenes::MutiplayCheatProtectEnter",0x37A3254ULL, 0xF81E0FFEu, 0 },
    // --- ACTk detectors themselves (belt and braces: their prefab Awake auto-starts them).
    { "InjectionDetector::StartDetectionAutomatically",        0x2CEC40CULL, 0xF81E0FFEu, 0 },
    { "ObscuredCheatingDetector::StartDetectionAutomatically", 0x2CECC50ULL, 0xAA1F03E1u, 0 },
    { "SpeedHackDetector::StartDetectionAutomatically",        0x2CED654ULL, 0xBD404C00u, 0 },
    { "TimeCheatingDetector::StartDetectionAutomatically",     0x2CEF2ACULL, 0xBD406800u, 0 },
    { "WallHackDetector::StartDetectionAutomatically",         0x2CF3C00ULL, 0x2D4D8400u, 0 },
    { "SpeedHackDetector::Update",    0x2CED4D8ULL, 0xF81C0FFEu, 0 },
    { "TimeCheatingDetector::Update", 0x2CEDA2CULL, 0xFC1E0FE8u, 0 },
    { "WallHackDetector::Update",     0x2CF3A80ULL, 0xF81E0FFEu, 0 },
    // --- ff_late / PAD gate methods: DO NOT PATCH NATIVELY. They are HTProtect integrity-protected.
    // Three device builds proved this is a hard wall (all wedged the pre-login "file checking" screen, none
    // reached enter_home, while the stable emb22 — identical loader minus these entries — reaches it in ~6 s):
    //   emb23  PadDownloadService::QueryAndroidPackState @0x2FF8580 -> 0
    //   emb23b HomeState::ShouldWaitLateBeforeLeave        @0x3EAAEC4 -> 0
    //   emb24  PadDownloadService::GetState                @0x2FF84C8 -> 0
    // GetState's only callers are post-home, user-driven (PadModuleGate.EnsureLateThen from the mode buttons,
    // WaitLateAsync from the reconnect managers, BeginModQuickMatch, and ResumeLateFetchIfNeeded<-OnRetryClick);
    // NOTHING in the file-check path (ResourceCheckWindow.OnEnable -> AttachLateQueryAndResume -> the
    // QueryAndroidPackState-direct retry loop; SignInLoadingWindow.ResouceCheck) calls GetState. So GetState->0
    // has zero behavioural effect during the file-check, yet patching it still wedges the file-check — i.e. the
    // byte change itself is detected. NetEase HTProtect CRC-protects the PAD/licensing + flow code (Game.Pad.*,
    // HomeState), and because our late seccomp filter turns its termination syscall into EPERM, the tamper
    // response deadlocks the file-check thread instead of killing the process. The game's own anti-cheat (ACTk /
    // HackDectectingManager) and the store-visibility methods are NOT in HTProtect's protected set, which is why
    // those stubs above apply cleanly. Unblocking ff_late modes therefore needs a non-patch route (make the pack
    // genuinely present to Play Core / an install-time split, or an IFix hot-patch HTProtect sanctions), not a
    // byte-patch here. The harmless QueryAndroidPackState->onError(-15) retry loop is left running, as in emb22.
    //
    // QueryAndroidPackState -> 0: NOT a diagnostic — it is the ff_late GAMEMODE-AVAILABILITY lever. Returning 0
    // (= the pack state the flow treats as "no PAD fetch needed / ready") makes the extra gamemodes available;
    // the real PAD value drives FakeAssetPackService.startDownload([ff_late]) and leaves the modes unavailable.
    // emb-htA/B shipped it and the modes were reachable; emb-htC wrongly dropped it as "just a canary" and the
    // device showed startDownload([ff_late]) + modes unavailable again — so it is restored here. It is now safe:
    // the detector libs are physically hollow stubs, so there is no HTProtect CRC to trip on this (or any)
    // Game.Pad.* byte-patch. (Decoded prologue 0xf81d0ffe; encrypted at rest, applied once decoded ~2 s in.)
    { "QueryAndroidPackState->0 (ff_late gamemode availability)", 0x2FF8580ULL, 0xF81D0FFEu, 0 },
    // --- SDK removal, Phase A: neutralize ads + analytics in memory (docs/design/sdk-removal.md). Every
    // target is void; every expect was read from the decrypted dump. The whole ad stack starts from ONE
    // C# call (ToolClass::InitAllSDK -> InitAdsSdk coroutine -> AdsController::Init: UMP consent ->
    // LevelPlay.Init -> every mediation adapter and ad network), and ThinkingAnalytics from TAData::Init
    // (device logs prove it uploaded events to its real receiver; the no-tracking rule makes this urgent).
    // Rewarded "watch ad" buttons are deliberately untouched: get_isRewardVideoReadyForPlay null-checks the
    // never-created ad object (ldr x0,[x19,#0x28]; cbz) and keeps returning false -> "ad not ready", exactly
    // as offline today. Granting rewards without ads needs the server reward handlers first (Phase A2).
    { "AdsController::Init (UMP consent + LevelPlay.Init + all ad networks)", 0x31A6BE8ULL, 0xF81E0FFEu, 0 },
    { "AdsController::ShowInterstisials",          0x31A7A08ULL, 0xF81D0FFEu, 0 },
    { "AdsController::ShowInterstitialAdsReally",  0x31A7C20ULL, 0xF81E0FFEu, 0 },
    { "AdsController::LoadInterstitial",           0x31A7200ULL, 0xF81E0FFEu, 0 },
    { "AdsController::LoadRewardedVideo",          0x31A7398ULL, 0xF81E0FFEu, 0 },
    { "AdsController::ShowRewardedVideo",          0x31A7468ULL, 0xF81E0FFEu, 0 },
    { "LevelPlay::Init(String,String) (defence in depth)",          0x6C1645CULL, 0xF81D0FFEu, 0 },
    { "LevelPlayAutoInitializer::Initialize (RuntimeInitializeOnLoad)", 0x6C240B8ULL, 0xA9BE57FEu, 0 },
    { "TAData::Init (ThinkingAnalytics start)",    0x3204F68ULL, 0xD101C3FFu, 0 },
    { "DataReport::TAReport (analytics event chokepoint)", 0x31F5AA0ULL, 0xF81D0FFEu, 0 },
    { "HomeWindow::ShowEvaluation (Play in-app review prompt)", 0x431D3D0ULL, 0xA9BE57FEu, 0 },
};
#define N_EARLY_STUBS ((int)(sizeof(EARLY_STUBS) / sizeof(EARLY_STUBS[0])))

// Early MID-METHOD word patches (not entry return-stubs): overwrite one 32-bit instruction inside a method,
// applied EARLY by the gate thread (expect-checked) — for targets that must change before a coroutine reads
// them, which the +8 s patch_thread would miss.
//
// emb-htA managed-watchdog defang: NetSecProtect::init(String,HTPCallback,HTProtectConfig) @0x3D7995C reads the
// HTProtectConfig's InitThreadExit/InitThreadCrash bytes DIRECTLY (confirmed disasm; the get_* property getters
// are dead, 0 xrefs) and stores them into the managed anti-tamper watchdog's static fields:
//   0x3D79B20  ldrb w23,[x22,#0x49]  (InitThreadExit)  -> stored strb w23,[x8]   @0x3D79B50
//   0x3D79B58  ldrb w23,[x22,#0x4a]  (InitThreadCrash) -> stored strb w23,[x8,#1] @0x3D79B78
// Forcing both loads to w23:=0 (movz w23,#0) makes the watchdog read exit=crash=false, i.e. it must not kill or
// crash the process on a detected tamper — while init() itself, its 4x initDecrypt (managed AES string decrypt,
// NOT il2cpp decode), getAndroidConfig and the Java HTProtect bring-up all keep running untouched. Both sites
// are CLEARTEXT at rest (on-disk words equal the decoded words), so the gate thread writes them within ~tens of
// ms of libil2cpp map — far ahead of the ~7 s (sign-in gate + WaitForSeconds(1.0f)) coroutine that reads the
// config, so the watchdog is armed already-defanged. This is the surgical alternative to no-op'ing init (which
// would discard the load-bearing initDecrypt string stores). Decode chain stays isolated and intact.
static const cnr_word_patch_t EARLY_WORD_PATCHES[] = {
    { "NetSecProtect::init InitThreadExit=0 (defang watchdog)",  0x3D79B20ULL, 0x394126D7u, 0x52800017u },
    { "NetSecProtect::init InitThreadCrash=0 (defang watchdog)", 0x3D79B58ULL, 0x39412AD7u, 0x52800017u },
    // Offline bot match (offline-matches P1a, lever L2; runtime trace af8a9081426516c66, every word re-verified
    // against the decrypted dump). The SHIPPED bot deathmatch is entered from the classic lobby's Match button:
    // LobbyMatchCtrl::MatchingJoinRoom(GameMode,bool) @0x3FAB9D8 -> (KillingCompetition only, rookie/low-record
    // gated) sets the static NetworkSceneInfo AI flags, enters LobbyWaitingCtrl, then tail-calls
    // LobbyManager::ConnectOfflineAsync @0x3161188. ConnectOfflineAsync is FRAGILE offline (Disconnect() then await
    // OnDisconnectedFromPhoton: NRE if already offline, hangs forever if the peer is already Disconnected), so we
    // redirect that tail-call to BattleBtnControl::MatchingAIBattle @0x35F71E0, which reaches the same end state
    // (flags + Photon gameVersion + set_offlineMode(true)) from ANY peer state and never dereferences `this`.
    // set_offlineMode(true) then synchronously fires OnConnectedToMaster into the ACTIVE LobbyManager — the real
    // context (the embDBG3 attempt called MatchingAIBattle on the HOME screen, where no LobbyManager was listening,
    // so it was inert) — whose mIsAIBattle branch does CreateRoom(12,"",name,mSearchGameModeTag,AIMapId[..],...) ->
    // CreateRoomAddShadowFileFinshed (synchronous for a system map) -> PhotonNetwork.CreateRoom -> local offline room
    // -> OnJoinedRoom -> battle scene -> NetworkLogic spawns AIPlayerNum(=11) AILogic bots. No server dependency.
    // The two gate patches make EVERY classic-lobby mode tab (mode = the selected mSearchGameModeTag) and EVERY
    // level/record take the AI branch; stock behaviour limits it to KillingCompetition for rookies. Side effects:
    // rookie flags set (rookie tips/report); map is AIMapId[record<3?0:1], not the selected map; bots in modes other
    // than the deathmatch tab are unverified gameplay. Required state: offlineMode false beforehand (true in a fresh
    // session — set_offlineMode(true) is a silent no-op if already true), LobbyManager.mInstance active (it is, in
    // the classic lobby), MapEditModel.isChangingToMultiplayerBuild==false. All three sites are CLEARTEXT at rest (on-disk words equal the
    // decoded words; review wf_6f0e02c9-3ea), so like the NetSecProtect entries the gate thread writes them at tick 0 and
    // the expect check is a build-identity guard. (The branch TARGET MatchingAIBattle IS HTProtect-encrypted at rest but
    // only executes after decode.) Mode-select menu and the
    // ranked BattleWindow path are untouched (ranked = lever L1, later). Also redirected by the same tail-call: the Chaos/Entertainment lobby
    // Match buttons (ChaosModeLobbyWindow::OnPartyMatchBtnClick, EntertainmentModeLobbyMatchingWindow::OnMatchBtnClick)
    // and LobbyManager::ReMatch/OnPhotonCreateRoomFailed/OnPhotonJoinRoomFailed — all become offline bot matches in
    // their own mSearchGameModeTag (acceptable offline; they could not connect anyway). UI path (device-confirmed via the
    // match_process analytics event of embMATCH1): Home "Battle Now" -> BattleModeSelectWindow -> Classic card ->
    // LobbyMatchWindow -> Match -> MatchingGame -> MatchingJoinRoom. The classic-lobby waiting window has NO timeout
    // (LobbyWaitingWindow::Update skips its 15 s Disconnect+popup branch while LobbyMatchCtrl.IsMatch==1; after 15 s it
    // only shows Cancel), so any silent failure in the chain below is an endless spinner. Managed logging is off after
    // boot, which is why the TRACE_TARGETS entry-trace hooks exist. Re-entry and the set_offlineMode fix: see the
    // companion entries below.
    { "LobbyMatchCtrl::MatchingJoinRoom: b ConnectOfflineAsync -> b MatchingAIBattle (offline bot match)",
      0x3FABE70ULL, 0x17C6D4C6u, 0x17D92CDCu },
    { "LobbyMatchCtrl::MatchingJoinRoom: drop gamemode==KillingCompetition gate (AI path for every lobby mode)",
      0x3FABB60ULL, 0x540018A1u, 0xD503201Fu },
    { "LobbyMatchCtrl::MatchingJoinRoom: always take the AI branch (set mIsAIBattle regardless of level/record)",
      0x3FABB6CULL, 0x360001C0u, 0x1400000Eu },
    // embMATCH5: spawn points in NO-TEAM modes (device: mode 3 put everyone outside the map). Bots and the player
    // are team 1 (noteam) in modes 3/4/7/8/10/13/14 (GameModeConfigManager::CheckIsNoteam bitmask 0xCB3). The offline
    // bot maps (33, 1: the only maps with nav assets) have cop (0x8001) and robber (0x8002) birth blocks but NO solo
    // (0x8003) blocks. So:
    //  - AILogic::GetSpawnPosition(Team) 0x322DEB0 handles only cop (index 0) and robber (index 1) and returns
    //    {Vector3.zero, zero} for any other team: all 11 bots appeared at world (0,0,0), and InitPlayerParam's
    //    AddComponent<NavMeshAgent> logged "Failed to create agent because it is not close enough to the NavMesh".
    //  - Player_Base::GetSpawnPoint maps team<2 to SpawnPositionManager.OnlinePlayerSpawn(2) = NoTeam_Spawn, empty on
    //    these maps, so it returned the ctor default spawnPoint (0,3,0): the map corner. Fixed by
    //    install_spawn_fallback (list 2 -> all_Spawn only when empty), so maps WITH solo blocks keep solo spawns.
    // Bots: route every non-cop/robber team to OnlinePlayerSpawn(3) = all_Spawn (every cop/robber/solo/seeker/hider
    // birth point of the loaded map, SpawnPositionManager::Awake; 20 on map 33, 28 on map 1; DetectGround picks a
    // random free point and raycasts to the floor). Direct index 3 rather than 2+fallback, so bots never depend on the
    // trampoline; bots only exist in the offline AI matches on maps 33/1, which have no solo blocks anyway. Cop/robber
    // paths are byte-identical, so mode 2 is unchanged. Teams also moved off (0,0,0): none(0) and 4..12 (seeker/
    // hider/colours/free/human/zombie) - all_Spawn is better than the origin for any of them. Mode 3 stays a
    // free-for-all (CheckIfInOneTeam returns false for mode 3). Bots get this at their first spawn and on respawn:
    // GetSpawnPosition's only caller is AILogic::Respawn (InitPlayerParam calls it before AddComponent<NavMeshAgent>;
    // death Invokes it after 5 s).
    // Both sites are HTProtect-encrypted at rest; the expect words are the decoded ones (polled until decoded).
    // The two AILogic words belong together, but each partial state is also safe: only the mov -> non-cop teams use
    // the cop block (index 0); only the csel -> identical to stock (the old b.ne still diverts every non-cop team,
    // so the csel is reached only with eq). No branch in .text targets 0x322DFB8..0x322DFD8 (review A scan).
    // 0x322DFB8 b.ne 0x322E008 (zero-vector return) -> mov w9,#3 (flags from cmp w8,#2 @0x322DFB4 survive: the
    // adrp/ldr/cbz in between do not write NZCV).
    { "AILogic::GetSpawnPosition: non-cop/robber no longer returns zero (mov w9,#3)",
      0x322DFB8ULL, 0x54000281u, 0x52800069u },
    // 0x322DFD4 mov w1,wzr -> csel w1,wzr,w9,eq: cop (eq) -> 0 as before, every other non-robber team -> 3 (all_Spawn).
    { "AILogic::GetSpawnPosition: csel index cop->0 else->3 (all_Spawn)",
      0x322DFD4ULL, 0x2A1F03E1u, 0x1A8903E1u },
    // The player side (Player_Base::GetSpawnPoint, team<2 -> OnlinePlayerSpawn(2)) is NOT patched here: see
    // install_spawn_fallback, which makes list 2 fall back to all_Spawn only when it is empty.
    // Companion fixes for PhotonNetwork::set_offlineMode(Boolean) @0x2EEF11C. Its head is
    //   0x2EEF19C ldrb w8,[statics,#0x61] (isOfflineMode) ; 0x2EEF1A0 cmp w8,w21 (w21 = value&1)
    //   0x2EEF1A4 b.ne 0x2EEF1B4 (continue) ; 0x2EEF1A8 ldp ; ldp ; ret   <- early return is the FALL-THROUGH
    // and then refuses with LogError("Can't start OFFLINE mode while connected!") when get_connected() is true
    // (0x2EEF1C8 tbz w0,#0 -> 0x2EEF200 = proceed). Stock ConnectOfflineAsync avoided both by Disconnect()-ing first;
    // our redirect to MatchingAIBattle skips that, so set_offlineMode(true) must be re-entrant and non-refusing.
    // embMATCH1 BUG (device-confirmed 2026-12-07, root cause by the wf_255b3e17-259 skeptic): embMATCH1 NOP'd the
    // b.ne at 0x2EEF1A4, which made the early return UNCONDITIONAL — every set_offlineMode call in the game became a
    // no-op, so OnConnectedToMaster was never sent and the classic-lobby spinner (no timeout while
    // LobbyMatchCtrl.IsMatch==1) stayed up forever. Reviews A and B both missed the inversion. Correct fix, one word:
    // cmp w8,w21 -> cmn w8,w21 (adds wzr,w8,w21). Both operands are 0/1, so Z is set only when both are 0 and the
    // stock b.ne then skips the early return unless value==false AND offline mode is already off. Result: value=true
    // always proceeds (re-entry runs the fresh-session path: PeerState!=Disconnected ? peer.Disconnect() : skip ->
    // strb 1 [+0x61] -> ChangeLocalID(-1) -> SendMonoMessage(OnConnectedToMaster)); value=false behaves exactly as
    // stock. One atomic word, no transient state. The refusal skip stays as it was (it was correct). Both sites are
    // HTProtect-ENCRYPTED at rest; the expects are the decoded words and the gate thread polls until they appear.
    // Leaving a room offline clears offlineModeRoom (PhotonNetwork::LeaveRoom @0x2EF3D54 str xzr,[statics,#0x68]),
    // so the offline CreateRoom guard at 0x2EF2954 does not block a second match; confirm on device.
    { "PhotonNetwork::set_offlineMode: cmp->cmn so only (false,false) early-returns (re-entrant offline=true)",
      0x2EEF1A0ULL, 0x6B15011Fu, 0x2B15011Fu },
    { "PhotonNetwork::set_offlineMode: skip the get_connected refusal (let the PeerState path disconnect)",
      0x2EEF1C8ULL, 0x360001C0u, 0x1400000Eu },
    // MapInterface::CheckSystemMapMD5(String) @0x34AFA7C hashes the two files of a system map and, on a mismatch
    // (or an exception), calls CopySystemMapDatas to re-unpack the maps and returns false. All 29 callers treat
    // false as tampering: LobbyManager::OnJoinedRoom (0x315D2D4 tbz) then calls MutiplayCheatProtectCtrl::Enter,
    // which we stub to ret, so a failed check would hang the match silently (likely on the first-ever room join of
    // an install that never went online). Return true after the repair instead: 0x34AFF6C mov w0,wzr -> mov w0,#1
    // (both the mismatch path and the catch path return through it; 0x34AFF84 `and w0,w0,#1` keeps the value).
    { "MapInterface::CheckSystemMapMD5: report success after its own CopySystemMapDatas repair",
      0x34AFF6CULL, 0x2A1F03E0u, 0x52800020u },
    // Never start a LIVE Photon connect (review B of embMATCH2). PhotonCustomExtensions.ConnectUsingSettings
    // (<ConnectUsingSettings>d__46::MoveNext, 32 callers: the classic lobby's LobbyManager.Start/Update retry loop,
    // room lists, HomeWindow.AutoSelectBestServer, the map editor's multiplayer build, ...) awaits
    // NetSecManager.WaitForInitAsync + GetTokenAsync and then, if the token is non-empty, calls
    // PhotonNetwork.ConnectUsingSettings(String) — which switches offline mode OFF (set_offlineMode(false) @0x2EF119C,
    // offlineModeRoom = null) when the peer is Disconnected. If that async is suspended when the player presses Match
    // and resumes afterwards, it tears the offline bot room down mid-load. There is no Photon server offline, so the
    // live connect can never succeed anyway: take the async's own empty-token branch always.
    // 0x3E98F4C tbnz w0,#0,0x3E98F88 (IsNullOrEmpty(token)) -> b 0x3E98F88 (skip the connect, clear the busy flag).
    { "PhotonCustomExtensions.ConnectUsingSettings async: always take the empty-token skip (no live Photon connect)",
      0x3E98F4CULL, 0x370001E0u, 0x1400000Fu },
    // DIAGNOSTIC (embMATCH3, revert once the battle spawns): keep Unity's managed logger on. GameUILogic::Start
    // turns it off ~3 s after boot (Debug.unityLogger.logEnabled = false via ILogger slot 2 @0x355D7DC, the only
    // disable site), so the exception that aborts NetworkLogic::Start in the offline bot battle was swallowed.
    // Logger::set_logEnabled 0x6CC9708 'and w8,w1,#1' -> 'mov w8,#1': every write stores true, and Unity's
    // uncaught-exception path then logs 'E Unity: <Exception>: <msg>' with the managed stack. Outside the
    // HTProtect range, so it lands at tick 0, well before GameUILogic::Start.
    { "DIAG Logger::set_logEnabled: always true (expose swallowed managed exceptions)",
      0x6CC9708ULL, 0x12000028u, 0x52800028u },
    // DIAGNOSTIC: Logger::set_filterLogType 0x6CC971C 'str w1,[x0,#0x1c]' -> 'str wzr,[x0,#0x1c]': any later
    // setter call (BuglyManager::SetupUnityLoggerFilter would set Exception=4, which hides PUN's LogError lines)
    // stores Error(0) instead, so Error and Exception still pass. Not 'ret' (review B of embMATCH3): with the
    // filter left at Log, Bugly's OnLogMessageReceived re-logs every message through Debug.Log.
    { "DIAG Logger::set_filterLogType: store Error (keep LogError + exceptions visible)",
      0x6CC971CULL, 0xB9001C01u, 0xB9001C1Fu },
};
#define N_EARLY_WORD_PATCHES ((int)(sizeof(EARLY_WORD_PATCHES) / sizeof(EARLY_WORD_PATCHES[0])))

// Read one code word without risking a fault on a page HTProtect has not made readable yet.
// 1) process_vm_readv on our own pid: the kernel returns EFAULT instead of faulting.
// 2) If that syscall is refused (seccomp/SELinux), read directly, but only when /proc/self/maps lists the
//    word's mapping as readable. (/proc/self/mem is NOT usable: SELinux denies an app opening it, errno 13,
//    as the emb13 device run showed.)
static int g_vm_readv_ok = 1;

static int mapping_readable(uintptr_t addr) {
    FILE *f = fopen("/proc/self/maps", "re");
    if (!f) return 0;
    char line[512];
    int ok = 0;
    while (fgets(line, sizeof(line), f)) {
        unsigned long lo, hi;
        char perms[8] = {0};
        if (sscanf(line, "%lx-%lx %7s", &lo, &hi, perms) != 3) continue;
        if (addr >= lo && addr + 4 <= hi) { ok = perms[0] == 'r'; break; }
    }
    fclose(f);
    return ok;
}

static int read_word(uintptr_t addr, uint32_t *out) {
    if (g_vm_readv_ok) {
        struct iovec local = { out, sizeof(*out) }, remote = { (void *)addr, sizeof(*out) };
        ssize_t n = process_vm_readv(getpid(), &local, 1, &remote, 1, 0);
        if (n == (ssize_t)sizeof(*out)) return 0;
        if (n < 0 && errno == EFAULT) return -1; // not readable yet: try again later
        LOGW("gate: process_vm_readv unavailable (errno=%d); falling back to maps-checked reads", errno);
        g_vm_readv_ok = 0;
    }
    if (!mapping_readable(addr)) return -1;
    *out = *(volatile uint32_t *)addr;
    return 0;
}

static int write_word(uintptr_t addr, uint32_t insn) {
    long ps = sysconf(_SC_PAGESIZE);
    uintptr_t page = addr & ~((uintptr_t)ps - 1);
    size_t span = (addr + sizeof(insn)) - page;
    // Same rule as write_stub: R+W+X in one call, never drop EXEC.
    if (mprotect((void *)page, span, PROT_READ | PROT_WRITE | PROT_EXEC) != 0) return -errno;
    __atomic_store_n((uint32_t *)addr, insn, __ATOMIC_SEQ_CST); // one aligned word: old or new, never torn
    __builtin___clear_cache((char *)addr, (char *)addr + sizeof(insn));
    return 0;
}

// Set by the inventory fix's OnEnable hook to the last WarehouseWindow 'this' seen (diagnostic breadcrumb only).
static volatile uintptr_t g_wh_onenable;

// Relocate one instruction word from oldpc to newpc, fixing up a PC-relative ADRP. Non-ADRP words are
// position-independent and copied as-is. *ok is cleared if an ADRP fixup would exceed ADRP's +/-4GB range
// (the trampoline must then be allocated nearer the code, see alloc_exec_near).
static uint32_t reloc_word(uint32_t w, uintptr_t oldpc, uintptr_t newpc, int *ok) {
    if ((w & 0x9F000000u) == 0x90000000u) { // ADRP
        int64_t immlo = (w >> 29) & 3, immhi = (w >> 5) & 0x7FFFF;
        int64_t imm = (immhi << 2) | immlo;
        if (imm & (1LL << 20)) imm -= (1LL << 21); // sign-extend 21 bits
        uintptr_t target = (oldpc & ~0xFFFULL) + ((uintptr_t)imm << 12);
        int64_t nimm = (int64_t)(target >> 12) - (int64_t)((newpc & ~0xFFFULL) >> 12);
        if (nimm < -(1LL << 20) || nimm >= (1LL << 20)) { *ok = 0; return w; } // out of ADRP range
        uint32_t nlo = (uint32_t)(nimm & 3), nhi = (uint32_t)((nimm >> 2) & 0x7FFFF);
        return (w & 0x9F00001Fu) | (nlo << 29) | (nhi << 5);
    }
    return w;
}
// Allocate one executable page within ADRP range (+/-4GB) of `near`, so a relocated ADRP still reaches its
// target. Tries fixed hints stepping away from `near`; falls back to an unconstrained mapping (fine for hook
// sites whose relocated words contain no ADRP).
static void *alloc_exec_near(uintptr_t near) {
    long ps = sysconf(_SC_PAGESIZE);
    uintptr_t lo = near > (3ULL << 30) ? near - (3ULL << 30) : (uintptr_t)ps;
    uintptr_t hi = near + (3ULL << 30);
    FILE *f = fopen("/proc/self/maps", "r");
    if (f) {
        char line[256]; uintptr_t prev = 0;
        while (fgets(line, sizeof(line), f)) {
            unsigned long s, e;
            if (sscanf(line, "%lx-%lx", &s, &e) != 2) continue;
            if (prev && s > prev) {                    // free gap [prev, s)
                uintptr_t glo = prev > lo ? prev : lo;
                uintptr_t ghi = s < hi ? s : hi;
                if (ghi >= glo + (uintptr_t)ps) {
                    uintptr_t a = (near >= glo && near + ps <= ghi) ? (near & ~((uintptr_t)ps - 1)) : glo;
                    void *p = mmap((void *)a, 4096, PROT_READ | PROT_WRITE | PROT_EXEC,
                                   MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
                    if (p != MAP_FAILED) {
                        int64_t d = (int64_t)((uintptr_t)p) - (int64_t)near;
                        if (d > -(1LL << 32) && d < (1LL << 32)) { fclose(f); return p; }
                        munmap(p, 4096);
                    }
                }
            }
            prev = e;
        }
        fclose(f);
    }
    void *p = mmap(0, 4096, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    return p == MAP_FAILED ? 0 : p;
}
// Generic entry/point capture hook: at `site_rva` (4 position-independent words), stash register `src` into
// `*gp`, run the 4 original words, return to site+16. `str_insn` is `str x<src>,[x17]` pre-encoded. `expect0`
// is the decoded first word (0 = don't check). Patched at the boot settle window, before any UI call.
// THE FIX: WarehouseWindow::OnEnable runs on open but the base lifecycle never calls the window's
// OnAddListener, so its 0x5A6 weapon-list listener is never registered and the broadcast is dropped (device-
// proven: OnEnable RAN, OnAddListener never ran, OnRemoveListener never ran, broadcast count=18). We hook
// OnEnable's entry and force-call OnAddListener(this) once per window instance (its MethodInfo arg is unused).
// After this the window receives 0x5A6 and renders the owned weapons. Trampoline preserves x0/x1/x30 across the
// call, runs the 4 original (PI) prologue words, returns.
// CORRECTION (embMATCH8b review): the lifecycle does call both. Show = OnEnable then OnAddListener; Hide =
// OnRemoveListener then OnDisable. The embINV trace saw neither because OnEnable threw (CheckWarehouseNewTips) and
// aborted Show. With that fixed this hook registers a second copy; install_warehouse_unlisten removes it on OnDisable.
static volatile uintptr_t g_wh_forced_inst;   // last WarehouseWindow we force-registered (guards against re-add)
static void install_force_onaddlistener_hook(uintptr_t base) {
    uintptr_t site = base + 0x4550978ULL;              // WarehouseWindow::OnEnable
    uint32_t orig[4];
    for (int i = 0; i < 4; i++)
        if (read_word(site + 4 * i, &orig[i]) != 0) { LOGW("forcehook: site not readable @%p", (void *)site); return; }
    if (orig[0] != 0xA9BC67FEu) { LOGW("forcehook: word0 %08x != expect A9BC67FE; skipped", orig[0]); return; }
    uint32_t *tr = (uint32_t *)alloc_exec_near(site);
    if (!tr) { LOGW("forcehook: alloc failed"); return; }
    uintptr_t g_oe = (uintptr_t)&g_wh_onenable, g_fi = (uintptr_t)&g_wh_forced_inst;
    uintptr_t onaddl = base + 0x454F4A0ULL, ret = site + 16;
    static const uint32_t code[] = {
        0x580002D1u, // 0x00 ldr x17,#0x58   -> &g_wh_onenable
        0xF9000220u, // 0x04 str x0,[x17]     (diag: g_wh_onenable = this)
        0xD10083FFu, // 0x08 sub sp,sp,#0x20
        0xA90007E0u, // 0x0c stp x0,x1,[sp]
        0xF9000BFEu, // 0x10 str x30,[sp,#0x10]
        0x58000271u, // 0x14 ldr x17,#0x4c   -> &g_wh_forced_inst
        0xF9400230u, // 0x18 ldr x16,[x17]
        0xEB00021Fu, // 0x1c cmp x16,x0
        0x540000A0u, // 0x20 b.eq #0x14       (already forced -> skip to 0x34)
        0xF9000220u, // 0x24 str x0,[x17]     (g_wh_forced_inst = this)
        0xD2800001u, // 0x28 mov x1,#0        (MethodInfo = 0; x0 already = this)
        0x580001F0u, // 0x2c ldr x16,#0x3c   -> OnAddListener addr
        0xD63F0200u, // 0x30 blr x16          (OnAddListener(this,0))
        0xF9400BFEu, // 0x34 ldr x30,[sp,#0x10]
        0xA94007E0u, // 0x38 ldp x0,x1,[sp]
        0x910083FFu, // 0x3c add sp,sp,#0x20
        0, 0, 0, 0,  // 0x40..0x4c orig0..3 (filled below)
        0x58000111u, // 0x50 ldr x17,#0x20   -> ret
        0xD61F0220u, // 0x54 br x17
    };
    for (int i = 0; i < 22; i++) tr[i] = code[i];
    int ok = 1;
    for (int i = 0; i < 4; i++) tr[16 + i] = reloc_word(orig[i], site + 4 * i, (uintptr_t)&tr[16 + i], &ok);
    if (!ok) { LOGW("forcehook: ADRP out of range; skipped"); munmap(tr, 4096); return; }
    memcpy(&tr[22], &g_oe, 8); memcpy(&tr[24], &g_fi, 8); memcpy(&tr[26], &onaddl, 8); memcpy(&tr[28], &ret, 8);
    __builtin___clear_cache((char *)tr, (char *)tr + 0x78);
    uintptr_t tra = (uintptr_t)tr; uint32_t lo = (uint32_t)tra, hi = (uint32_t)(tra >> 32);
    if (write_word(site + 8, lo) != 0 || write_word(site + 12, hi) != 0 ||
        write_word(site + 4, 0xD61F0220u) != 0 || write_word(site + 0, 0x58000051u) != 0) {
        LOGW("forcehook: site patch failed"); return;
    }
    LOGI("forcehook: WarehouseWindow::OnEnable -> force OnAddListener @%p (tramp %p)", (void *)site, (void *)tr);
}
// ---- diagnostics: entry-trace hooks (embMATCH2) --------------------------------------------------
// The game turns managed logging off after boot, so the offline-match chain is invisible on device. Each
// TRACE_TARGETS entry gets ONE word patched: its first instruction becomes `b stub`, where `stub` is a private
// page within +-128 MiB holding
//   0x00 ldr x17,=ctx ; 0x04 ldr x16,=cnr_trace_common ; 0x08 br x16 ; 0x0c nop
//   0x10 <displaced first instruction> ; 0x14 ldr x16,=site+4 ; 0x18 br x16 ; 0x1c nop
//   0x20 ctx (8) ; 0x28 &cnr_trace_common (8) ; 0x30 site+4 (8)
// x16/x17 are the AAPCS64 intra-procedure-call scratch registers: a caller may not expect them preserved
// across a call, so using them at a function entry is invisible to it (linker veneers do the same).
// cnr_trace_common saves x0-x15, x17, x18, x29, x30, NZCV and q0-q7, calls cnr_trace_log (the site's optional
// handler on every hit, then a log line for the first TRACE_MAX hits per site), restores everything and branches to
// ctx->resume (stub+0x10), which runs the displaced instruction and returns to site+4, or to the address the
// handler returned. Every target's first word is a position-independent frame push
// (str/stp x30 or sub sp), checked here again: anything PC-relative is refused. The expect word doubles as the
// decode guard (sites may be HTProtect-encrypted at rest) and the build guard, exactly like EARLY_WORD_PATCHES.
// The two MutiplayCheatProtect entries are EARLY_STUBS (movz w0,#0 ; ret): their expect is the stub's first
// word, so they are hooked only after the stub is in place and the displaced word is that movz.
// Logging goes through __android_log_print, which takes only liblog's own lock; we never hook liblog.
#define TRACE_MAX 40
// Per-target flags (embMATCH3):
//  TF_ARMER  hitting this site (NetworkLogic::Start) arms the TF_ARM sites and resets their hit counters, so
//            each battle start gets a fresh TRACE_MAX budget for them;
//  TF_ARM    log only after the first NetworkLogic::Start (never disarmed; budget reset at each Start);
//  TF_EXC    x0 is an Il2CppException*: log its class name and message;
//  TF_STR0   x0 is an il2cpp object, usually a String: log the text (or the class name if not a String).
// All object reads go through process_vm_readv (safe_read), so a bad pointer only prints '?'.
#define TF_ARMER 1u
#define TF_ARM   2u
#define TF_EXC   4u
#define TF_STR0  8u
// Optional per-site handler (navmesh loader step, mapsel.c): called on EVERY hit, before the TRACE_MAX budget and the
// TF_ARM check, with the hooked method's x0..x4. It returns 0 to resume the method, or another address to resume at
// instead (cnr_ret_stub: return to the caller without running the method; x30 is intact at the entry).
typedef uintptr_t (*cnr_trace_handler_t)(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4);
typedef struct { const char *name; uint64_t rva; uint32_t expect; uint32_t flags; cnr_trace_handler_t handler; } cnr_trace_target_t;
#ifndef CNR_MINIMAL
static uintptr_t ms_h_join(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_press(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_navload(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_initai(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_createroom(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static void mapsel_battle_start(void);
#define MS_H(f) f
#else
#define MS_H(f) 0
#endif
// GameStateManager::ChangeGameStateTo(this, GameStateType state): x1 is the new state. Every hit hands it to libcnrsrv
// (workshop presence, embLIVE2 F1) once the server has started: no allocation, no lock, no logging here. Always resumes
// the method. Not part of CNR_MINIMAL's map-selection set: it is needed in every build.
static uintptr_t gs_h_state(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a0; (void)a2; (void)a3; (void)a4;
    game_state_t fn = __atomic_load_n(&g_game_state_fn, __ATOMIC_ACQUIRE);
    if (fn) fn((int32_t)a1);
    return 0;
}
// clientapp::OnApplicationPause(this, bool pause): w1 is the flag. Pausing changes no GameStateType, so the app going to
// the background is handed to libcnrsrv as the pseudo-state -1 (paused: outside the workshop) and coming back as -2
// (resumed: the last scene counts again); embLIVE2 review R1. Same rules as gs_h_state; always resumes the method.
static uintptr_t gs_h_pause(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a0; (void)a2; (void)a3; (void)a4;
    game_state_t fn = __atomic_load_n(&g_game_state_fn, __ATOMIC_ACQUIRE);
    if (fn) fn((a1 & 0xFFu) ? -1 : -2);
    return 0;
}
static const cnr_trace_target_t TRACE_TARGETS[] = {
    { "LobbyMatchWindow::MatchingGame",               0x43FE914ULL, 0xF81D0FFEu, 0, 0 },
    { "LobbyMatchCtrl::MatchingJoinRoom",             0x3FAB9D8ULL, 0xF81C0FFEu, 0, MS_H(ms_h_join) },
    // navmesh loader step: the create-room map selection for the next MatchingJoinRoom (mapsel.c, clear site)
    { "LobbyCreateRoomWindow::PressMathingButton",    0x43F8504ULL, 0xA9BE57FEu, 0, MS_H(ms_h_press) },
    { "BattleBtnControl::MatchingAIBattle",           0x35F71E0ULL, 0xA9BE57FEu, 0, 0 },
    { "PhotonNetwork::set_offlineMode",               0x2EEF11CULL, 0xA9BE57FEu, 0, 0 },
    { "PhotonNetwork::Disconnect",                    0x2EEBCB8ULL, 0xF81E0FFEu, 0, 0 },
    { "PhotonNetwork::LeaveRoom",                     0x2EF3C8CULL, 0xD10103FFu, 0, 0 },
    { "LobbyManager::OnConnectedToMaster",            0x315E234ULL, 0xD10243FFu, 0, 0 },
    { "LobbyManager::CreateRoom",                     0x315E608ULL, 0xD10503FFu, 0, MS_H(ms_h_createroom) },
    { "LobbyManager::CreateRoomAddShadowFileFinshed", 0x3160364ULL, 0xD101C3FFu, 0, 0 },
    { "PhotonNetwork::CreateRoom(s,opt,lobby)",       0x2EF2B34ULL, 0xA9BD5FFEu, 0, 0 },
    { "PhotonNetwork::CreateRoom(s,opt,lobby,exp)",   0x2EF2894ULL, 0xF81C0FFEu, 0, 0 },
    { "PhotonNetwork::EnterOfflineRoom",              0x2EF2BA4ULL, 0xF81C0FFEu, 0, 0 },
    { "LobbyManager::OnJoinedRoom",                   0x315CD74ULL, 0xF81B0FFEu, 0, 0 },
    { "MapInterface::CheckSystemMapMD5",              0x34AFA7CULL, 0xF81B0FFEu, 0, 0 },
    { "LobbyWaitingCtrl::Enter",                      0x3FAEA54ULL, 0xF81E0FFEu, 0, 0 },
    { "LobbyWaitingCtrl::Exit",                       0x3FAEDE0ULL, 0xF81E0FFEu, 0, 0 },
    { "GameStateManager::ChangeGameStateTo",          0x3EA9AF4ULL, 0xF81C0FFEu, 0, gs_h_state },
    { "clientapp::OnApplicationPause",                0x3022E78ULL, 0xA9BE57FEu, 0, gs_h_pause },
    { "NetworkLogic::Start",                          0x33096E0ULL, 0xA9BD5FFEu, TF_ARMER, 0 },
    { "PhotonNetwork::ConnectUsingSettings(String)",  0x2EF0DECULL, 0xD10143FFu, 0, 0 },
    { "PhotonCustomExtensions::ConnectUsingSettings", 0x3E985DCULL, 0xD10303FFu, 0, 0 },
    { "LobbyManager::OnDisconnectedFromPhoton",       0x3161254ULL, 0xF81E0FFEu, 0, 0 },
    { "LobbyManager::ReMatch",                        0x315FA98ULL, 0xF81E0FFEu, 0, 0 },
    { "MutiplayCheatProtectCtrl::Enter (stubbed)",    0x3FB5E90ULL, 0x52800000u, 0, 0 },
    { "LoadScenes::MutiplayCheatProtectEnter (stubbed)", 0x37A3254ULL, 0x52800000u, 0, 0 },
    // embMATCH3: the battle-scene spawn chain inside NetworkLogic::Start, in call order. The last one that fires
    // before the managed exception names the failing step (il2cpp shares one throw call per function, so the
    // helper lr alone only names the function). All but SetMode (which runs before Start, in ChangeScenseTo*) are
    // TF_ARM: several are shared with the lobby (GetCurEquippedSkin, set_team, AddOrUpdateCustomFlag), so they
    // stay silent until a battle starts and get a fresh budget at every NetworkLogic::Start (reviews A+B).
    { "NetworkSceneInfo::SetMode",                    0x333F830ULL, 0xF81E0FFEu, 0, 0 },
    { "NetworkLogic::InitPlayer",                     0x3309AE4ULL, 0xD102C3FFu, TF_ARM, 0 },
    { "SkinConfigManager::GetCurEquippedSkin",        0x30E6A0CULL, 0xF81E0FFEu, TF_ARM, 0 },
    { "GameRPCManager::ModeTeamAllocate",             0x350EB0CULL, 0xD100C3FFu, TF_ARM, 0 },
    { "PhotonNetwork::Instantiate",                   0x2EF52E8ULL, 0xD10283FFu, TF_ARM | TF_STR0, 0 },
    { "NetworkLogic::AddLocalPlayerComponent",        0x330C7F4ULL, 0xFC170FEEu, TF_ARM, 0 },
    { "PlayerLogic::set_team",                        0x326BC8CULL, 0xF81E0FFEu, TF_ARM, 0 },
    { "NetworkLogic::OnChangedWeapon",                0x330A644ULL, 0xA9BE57FEu, TF_ARM, 0 },
    { "NetworkLogic::LoadNavMeshScenes",              0x330A77CULL, 0xD102C3FFu, TF_ARM, MS_H(ms_h_navload) },
    { "NavMesh::AddNavMeshData",                      0x6C68CECULL, 0xA9BE57FEu, TF_ARM, 0 },
    { "NetworkLogic::InitAllAIPlayer",                0x330B204ULL, 0xFC1D0FE8u, TF_ARM, MS_H(ms_h_initai) },
    { "NetworkLogic::InitAIPlayer",                   0x330B2E8ULL, 0xD10203FFu, TF_ARM, 0 },
    { "PhotonNetwork::InstantiateSceneObject",        0x2EF58B8ULL, 0xD10303FFu, TF_ARM | TF_STR0, 0 },
    { "CommonCtrl::ReqUpdateAvatarRecord",            0x3F427ACULL, 0xF81D0FFEu, TF_ARM, 0 },
    { "CommonCtrl::AddOrUpdateCustomFlag",            0x3F3C2B4ULL, 0xA9BE57FEu, TF_ARM, 0 },
    { "NetworkLogic::DelayMutiplayPlayerJoined",      0x330AED8ULL, 0xF81E0FFEu, TF_ARM, 0 },
    { "NetworkLogic.<DelayMutiplayPlayerJoined>::MoveNext", 0x3338AF8ULL, 0xF81E0FFEu, TF_ARM, 0 },
    // Generic sinks, armed by NetworkLogic::Start. For the three il2cpp throw helpers lr-4 is the managed
    // faulting call site. The NRE/IOOR helpers take no arguments (x0 is junk). For vm::Exception::Raise the lr
    // points inside the helper that called it, not at managed code; it also misses rethrows.
    { "il2cpp raise NullReferenceException",          0x2BC1CECULL, 0xF81F0FFEu, TF_ARM, 0 },
    { "il2cpp raise IndexOutOfRangeException",        0x2BC1CF4ULL, 0xF81F0FFEu, TF_ARM, 0 },
    { "il2cpp_codegen_raise_exception",               0x2BC1BB8ULL, 0xF81F0FFEu, TF_ARM | TF_EXC, 0 },
    { "il2cpp vm::Exception::Raise",                  0x2C3E0A0ULL, 0xA9BF4FFEu, TF_ARM | TF_EXC, 0 },
    { "Debug::LogError(Object)",                      0x6C983B8ULL, 0xA9BE57FEu, TF_ARM | TF_STR0, 0 },
    { "ObsoleteResources::LoadAsset",                 0x48DB7F4ULL, 0xF81D0FFEu, TF_ARM | TF_STR0, 0 },
};
#define N_TRACE_TARGETS ((int)(sizeof(TRACE_TARGETS) / sizeof(TRACE_TARGETS[0])))

typedef struct { const char *name; uint32_t hits; uintptr_t resume; uint32_t flags; cnr_trace_handler_t handler; } cnr_trace_ctx_t;
static cnr_trace_ctx_t g_trace_ctx[N_TRACE_TARGETS];
static volatile int g_trace_armed;

// Copy len bytes from addr without risking a fault (process_vm_readv on our own pid). 0 on success.
static int safe_read(uintptr_t addr, void *out, size_t len) {
    if (addr < 0x10000) return -1;
    struct iovec local = { out, len }, remote = { (void *)addr, len };
    return process_vm_readv(getpid(), &local, 1, &remote, 1, 0) == (ssize_t)len ? 0 : -1;
}

// il2cpp class name of an object: *(*(obj)+0x10). Writes "?" on any failure.
static void trace_class_name(uintptr_t obj, char *buf, size_t cap) {
    uintptr_t klass = 0, np = 0;
    snprintf(buf, cap, "?");
    if (safe_read(obj, &klass, 8) || safe_read(klass + 0x10, &np, 8)) return;
    char tmp[64] = {0};
    for (size_t i = 0; i + 1 < sizeof(tmp); i++) {
        if (safe_read(np + i, &tmp[i], 1) || tmp[i] == 0) { tmp[i] = 0; break; }
        if ((unsigned char)tmp[i] < 0x20 || (unsigned char)tmp[i] > 0x7e) tmp[i] = '.';
    }
    snprintf(buf, cap, "%s", tmp);
}

// Il2CppString (length int32 @+0x10, UTF-16 @+0x14) to printable ASCII, at most cap-1 chars. "?" on failure.
static void trace_string(uintptr_t str, char *buf, size_t cap) {
    int32_t len = 0;
    snprintf(buf, cap, str ? "?" : "null");
    if (!str || safe_read(str + 0x10, &len, 4) || len < 0 || len > 4096) return;
    size_t n = (size_t)len < cap - 1 ? (size_t)len : cap - 1;
    uint16_t w[256];
    if (n > 256) n = 256;
    if (n && safe_read(str + 0x14, w, n * 2)) return;
    for (size_t i = 0; i < n; i++) buf[i] = (w[i] >= 0x20 && w[i] < 0x7f) ? (char)w[i] : '.';
    buf[n] = 0;
}

#ifndef CNR_MINIMAL
#include "mapsel.c"
#endif

// Called only from cnr_trace_common: x0 = ctx, x1..x4 = the hooked method's x0..x3, x5 = its caller (x30),
// x6 = the hooked method's x4. Returns the resume address.
__attribute__((visibility("hidden"), used))
uintptr_t cnr_trace_log(cnr_trace_ctx_t *c, uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t lr, uintptr_t a4) {
    if (c->flags & TF_ARMER) {
        // A battle scene started: arm the generic sinks with a fresh budget for this battle.
        for (int i = 0; i < N_TRACE_TARGETS; i++)
            if (g_trace_ctx[i].flags & TF_ARM) __atomic_store_n(&g_trace_ctx[i].hits, 0, __ATOMIC_RELAXED);
        __atomic_store_n(&g_trace_armed, 1, __ATOMIC_RELEASE);
#ifndef CNR_MINIMAL
        mapsel_battle_start();
#endif
    }
    uintptr_t resume = c->resume;
    if (c->handler) {   // every hit, before the arm check and the TRACE_MAX budget
        uintptr_t alt = c->handler(a0, a1, a2, a3, a4);
        if (alt) resume = alt;
    }
    if ((c->flags & TF_ARM) && !__atomic_load_n(&g_trace_armed, __ATOMIC_ACQUIRE)) return resume;
    uint32_t n = __atomic_add_fetch(&c->hits, 1, __ATOMIC_RELAXED);
    if (n <= TRACE_MAX && (c->flags & (TF_EXC | TF_STR0))) {
        char cls[64], txt[200];
        trace_class_name(a0, cls, sizeof(cls));
        if (c->flags & TF_EXC) {
            uintptr_t msg = 0;
            if (safe_read(a0 + 0x18, &msg, 8)) msg = 0; // Il2CppException.message
            trace_string(msg, txt, sizeof(txt));
        } else if (strcmp(cls, "String") == 0) {
            trace_string(a0, txt, sizeof(txt));
        } else {
            snprintf(txt, sizeof(txt), "-");
        }
        LOGI("trace: %s #%u obj=%s \"%s\"", c->name, n, cls, txt);
    }
    if (n <= TRACE_MAX) {
        // lr = the hooked method's caller (the stub enters with b and leaves with br, so x30 is untouched);
        // printed as an libil2cpp RVA when it falls inside the library, so it maps straight onto out/rva.tsv.
        uintptr_t b = g_il2cpp_base;
        unsigned long long lrv = (b && lr >= b && lr - b < 0x10000000ULL) ? (unsigned long long)(lr - b) : (unsigned long long)lr;
        LOGI("trace: %s #%u x0=%p x1=%p x2=%p x3=%p lr=%s%llx tid=%d", c->name, n, (void *)a0, (void *)a1,
             (void *)a2, (void *)a3, (b && lr >= b && lr - b < 0x10000000ULL) ? "rva:" : "0x", lrv, (int)gettid());
    }
    return resume;
}

#if defined(__aarch64__)
__asm__(
    ".text\n"
    ".balign 16\n"
    ".globl cnr_trace_common\n"
    ".hidden cnr_trace_common\n"
    ".type cnr_trace_common,%function\n"
    "cnr_trace_common:\n"
    "    sub  sp, sp, #0x140\n"
    "    stp  x0, x1, [sp, #0x00]\n"
    "    stp  x2, x3, [sp, #0x10]\n"
    "    stp  x4, x5, [sp, #0x20]\n"
    "    stp  x6, x7, [sp, #0x30]\n"
    "    stp  x8, x9, [sp, #0x40]\n"
    "    stp  x10, x11, [sp, #0x50]\n"
    "    stp  x12, x13, [sp, #0x60]\n"
    "    stp  x14, x15, [sp, #0x70]\n"
    "    stp  x17, x18, [sp, #0x80]\n"
    "    stp  x29, x30, [sp, #0x90]\n"
    "    mrs  x9, nzcv\n"
    "    str  x9, [sp, #0xa0]\n"
    "    stp  q0, q1, [sp, #0xb0]\n"
    "    stp  q2, q3, [sp, #0xd0]\n"
    "    stp  q4, q5, [sp, #0xf0]\n"
    "    stp  q6, q7, [sp, #0x110]\n"
    "    add  x29, sp, #0x90\n"
    "    mov  x6, x4\n"
    "    mov  x5, x30\n"
    "    mov  x4, x3\n"
    "    mov  x3, x2\n"
    "    mov  x2, x1\n"
    "    mov  x1, x0\n"
    "    mov  x0, x17\n"
    "    bl   cnr_trace_log\n"
    "    mov  x16, x0\n"
    "    ldp  q6, q7, [sp, #0x110]\n"
    "    ldp  q4, q5, [sp, #0xf0]\n"
    "    ldp  q2, q3, [sp, #0xd0]\n"
    "    ldp  q0, q1, [sp, #0xb0]\n"
    "    ldr  x9, [sp, #0xa0]\n"
    "    msr  nzcv, x9\n"
    "    ldp  x29, x30, [sp, #0x90]\n"
    "    ldp  x17, x18, [sp, #0x80]\n"
    "    ldp  x14, x15, [sp, #0x70]\n"
    "    ldp  x12, x13, [sp, #0x60]\n"
    "    ldp  x10, x11, [sp, #0x50]\n"
    "    ldp  x8, x9, [sp, #0x40]\n"
    "    ldp  x6, x7, [sp, #0x30]\n"
    "    ldp  x4, x5, [sp, #0x20]\n"
    "    ldp  x2, x3, [sp, #0x10]\n"
    "    ldp  x0, x1, [sp, #0x00]\n"
    "    add  sp, sp, #0x140\n"
    "    br   x16\n"
    ".size cnr_trace_common, .-cnr_trace_common\n");
#endif
extern char cnr_trace_common[];

// 1 if a displaced first word cannot run from another address (PC-relative): refuse the site.
static int trace_word_pc_relative(uint32_t w) {
    if ((w & 0x1F000000u) == 0x10000000u) return 1; // ADR / ADRP
    if ((w & 0x7C000000u) == 0x14000000u) return 1; // B / BL
    if ((w & 0xFF000010u) == 0x54000000u) return 1; // B.cond
    if ((w & 0x7E000000u) == 0x34000000u) return 1; // CBZ / CBNZ
    if ((w & 0x7E000000u) == 0x36000000u) return 1; // TBZ / TBNZ
    if ((w & 0x3B000000u) == 0x18000000u) return 1; // LDR / LDRSW / PRFM (literal)
    return 0;
}

// One RWX page whose start is within B range (+-128 MiB, with margin) of `site`; 0 if none is free.
static void *alloc_exec_b_range(uintptr_t site) {
    long ps = sysconf(_SC_PAGESIZE);
    const uintptr_t R = 120ULL << 20;
    uintptr_t lo = site > R ? site - R : (uintptr_t)ps, hi = site + R;
    FILE *f = fopen("/proc/self/maps", "re");
    if (!f) return 0;
    char line[256]; uintptr_t prev = 0; void *got = 0;
    while (!got && fgets(line, sizeof(line), f)) {
        unsigned long s, e;
        if (sscanf(line, "%lx-%lx", &s, &e) != 2) continue;
        if (prev && s > prev) {
            uintptr_t glo = prev > lo ? prev : lo, ghi = s < hi ? s : hi;
            if (ghi >= glo + (uintptr_t)ps) {
                // take the end of the gap nearest the site
                uintptr_t a = (glo > site) ? glo : ((ghi - (uintptr_t)ps) & ~((uintptr_t)ps - 1));
                if (a < glo) a = glo;
                void *p = mmap((void *)a, (size_t)ps, PROT_READ | PROT_WRITE | PROT_EXEC,
                               MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
                if (p != MAP_FAILED) {
                    int64_t d = (int64_t)(uintptr_t)p - (int64_t)site;
                    if (d > -(1LL << 27) + 4096 && d < (1LL << 27) - 4096) got = p;
                    else munmap(p, (size_t)ps);
                }
            }
        }
        prev = e;
    }
    fclose(f);
    return got;
}

// Install one hook. Returns 1 installed, -1 refused (terminal), 0 not ready yet (retry next tick).
static int install_trace(uintptr_t base, int i) {
    const cnr_trace_target_t *t = &TRACE_TARGETS[i];
    uintptr_t site = base + t->rva;
    uint32_t w0 = 0;
    if (read_word(site, &w0) != 0 || w0 != t->expect) return 0;
    if (trace_word_pc_relative(w0)) { LOGW("trace: %s first word %08x is PC-relative; refused", t->name, w0); return -1; }
    uint32_t *st = (uint32_t *)alloc_exec_b_range(site);
    if (!st) { LOGW("trace: %s no page within branch range; refused", t->name); return -1; }
    cnr_trace_ctx_t *c = &g_trace_ctx[i];
    c->name = t->name; c->hits = 0; c->resume = (uintptr_t)&st[4]; c->flags = t->flags; c->handler = t->handler;
    st[0] = 0x58000111u; // ldr x17, #0x20
    st[1] = 0x58000130u; // ldr x16, #0x28
    st[2] = 0xD61F0200u; // br  x16
    st[3] = 0xD503201Fu; // nop
    st[4] = w0;          // displaced first instruction (position-independent, checked above)
    st[5] = 0x580000F0u; // ldr x16, #0x30
    st[6] = 0xD61F0200u; // br  x16
    st[7] = 0xD503201Fu; // nop
    uintptr_t ctx = (uintptr_t)c, common = (uintptr_t)cnr_trace_common, ret = site + 4;
    memcpy(&st[8], &ctx, 8); memcpy(&st[10], &common, 8); memcpy(&st[12], &ret, 8);
    __builtin___clear_cache((char *)st, (char *)&st[14]);
    int64_t d = (int64_t)(uintptr_t)st - (int64_t)site;
    uint32_t b = 0x14000000u | (uint32_t)((d >> 2) & 0x03FFFFFFu);
    int rc = write_word(site, b);
    if (rc != 0) { LOGW("trace: %s site write failed (errno=%d)", t->name, -rc); munmap(st, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    LOGI("trace: hooked %s @%p (was %08x, stub %p)", t->name, (void *)site, w0, (void *)st);
    return 1;
}

// (embDBG..embDBG4: a developer debug-menu injector lived here — it attached the game's leftover AIBattleTest
// OnGUI harness at runtime via the il2cpp C API, driven by a main-thread HomeWindow::OnEnable hook. It was
// DEVICE-PROVEN to attach and render ("dbgmenu: attached"), which validates the il2cpp runtime-injection
// capability (dlopen-handle resolution of il2cpp_* exports + object_new/.ctor/AddComponent via
// il2cpp_runtime_invoke on the Unity main thread). REMOVED at the user's request once it proved a dead end for
// LAUNCHING (AIBattleTest's button calls LobbyManager::CreateRoom raw, inert offline). The full implementation
// is preserved in git history (commits 115eebc / 6e8b2c6) and the approach is documented in
// docs/design/offline-matches.md, to be restored if we need to drive managed calls — e.g. the offline-match
// launch via il2cpp (set static NetworkSceneInfo.mIsAIBattle + call PhotonNetwork.set_offlineMode) once the full
// runtime launch sequence is understood.)

static void install_fix_hooks(uintptr_t base) {
    // The inventory fix: force WarehouseWindow::OnAddListener from OnEnable so the window registers its 0x5A6
    // weapon-list listener (the base lifecycle never calls it; device-confirmed). Diagnostic capture hooks that
    // pinned this down (DisplayWeapons entry/dispatch, the handler, the subscribe/controller/lifecycle probes)
    // were removed once the root cause was proven.
    install_force_onaddlistener_hook(base);
}

// ---- embMATCH5: empty NoTeam spawn list falls back to all_Spawn ----------------------------------------
// SpawnPositionManager::OnlinePlayerSpawn(idx) 0x32FC8E0 dispatches idx 1..8 through a byte jump table; idx 2's
// case at 0x32FCCC8 is `ldr x1,[x19,#0x70] (NoTeam_Spawn) ; cbnz x1,common ; (null -> NRE throw @0x32FCCD0)`, and
// common @0x32FCC88 is `ldr w8,[x1,#0x18] (List._size) ; cmp w8,#1 ; b.lt return-cached-spawnPoint ; DetectGround`.
// On maps without solo (0x8003) birth blocks the list is empty, so every team<2 player (Player_Base::GetSpawnPoint,
// inherited by Player_Classic and the boss/abyss/guild/match classes) got the cached default (0,3,0), the map
// corner. The other list-2 caller is Player_Mutation::GetSpawnPoint (team jump table at 0x32854E4): its list-2
// teams get the same fallback (all_Spawn instead of the corner). HideNSeek (4/5/6) and Peace (3) do not use list 2.
// We replace the case's first word with `b tramp`:
//   tramp+00 ldr x1,[x19,#0x70]      NoTeam_Spawn
//   tramp+04 cbz x1,+0x14            null  -> all_Spawn (stock would throw an NRE)
//   tramp+08 ldr w8,[x1,#0x18]       _size
//   tramp+0c cmp w8,#1
//   tramp+10 b.lt +8                 empty -> all_Spawn
//   tramp+14 b common (0x32FCC88)    non-empty NoTeam list: exactly the stock path
//   tramp+18 b case3  (0x32FCCD4)    stock idx-3 case: ldr x1,[x19,#0xa0] (all_Spawn) ; cbnz common ; else NRE
// If all_Spawn is empty as well, common returns the cached spawnPoint as before (no loop: case3 never comes back
// here). Only direct B branches (page within +-120 MiB), so no scratch register is used; w8 and NZCV are dead at
// the case entry (common reloads w8 and compares again). Maps that have solo blocks are unchanged. (If NoTeam_Spawn
// were empty and all_Spawn null, case3 would throw an NRE where stock returned the cached point; the .ctor
// allocates both lists, so this cannot happen.) All three words are HTProtect-encrypted at rest: install only once
// all of them read their decoded values.
#ifndef CNR_MINIMAL
#define SPAWN_CASE2_RVA   0x32FCCC8ULL
#define SPAWN_COMMON_RVA  0x32FCC88ULL
#define SPAWN_CASE3_RVA   0x32FCCD4ULL
static uint32_t enc_b(uintptr_t from, uintptr_t to) {
    int64_t d = (int64_t)to - (int64_t)from;
    if ((d & 3) || d < -(1LL << 27) || d >= (1LL << 27)) return 0;
    return 0x14000000u | (uint32_t)((d >> 2) & 0x03FFFFFFu);
}
// 1 installed, 0 not decoded yet (retry), -1 refused (terminal).
static int install_spawn_fallback(uintptr_t base) {
    uintptr_t site = base + SPAWN_CASE2_RVA, common = base + SPAWN_COMMON_RVA, case3 = base + SPAWN_CASE3_RVA;
    uint32_t w0 = 0, wc = 0, w3 = 0;
    if (read_word(site, &w0) != 0 || read_word(common, &wc) != 0 || read_word(case3, &w3) != 0) return 0;
    if (w0 != 0xF9403A61u || wc != 0xB9401828u || w3 != 0xF9405261u) return 0;
    uint32_t *t = (uint32_t *)alloc_exec_b_range(site);
    if (!t) { LOGW("spawnfb: no page within branch range; refused"); return -1; }
    uint32_t bc = enc_b((uintptr_t)&t[5], common), b3 = enc_b((uintptr_t)&t[6], case3);
    uint32_t bs = enc_b(site, (uintptr_t)t);
    if (!bc || !b3 || !bs) { LOGW("spawnfb: branch out of range; refused"); munmap(t, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    t[0] = 0xF9403A61u; // ldr x1,[x19,#0x70]
    t[1] = 0xB40000A1u; // cbz x1,+0x14
    t[2] = 0xB9401828u; // ldr w8,[x1,#0x18]
    t[3] = 0x7100051Fu; // cmp w8,#1
    t[4] = 0x5400004Bu; // b.lt +8
    t[5] = bc;          // b common
    t[6] = b3;          // b case3
    __builtin___clear_cache((char *)t, (char *)&t[7]);
    int rc = write_word(site, bs);
    if (rc != 0) { LOGW("spawnfb: site write failed (errno=%d)", -rc); munmap(t, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    LOGI("spawnfb: OnlinePlayerSpawn(2) empty NoTeam_Spawn -> all_Spawn @%p (tramp %p)", (void *)site, (void *)t);
    return 1;
}

// embMATCH7: the Warehouse window is destroyed when the player leaves the inventory, but its listener for event
// 0x99B (WarehouseWindow::CheckWarehouseNewTips 0x4550EF4) stays registered. The store broadcasts 0x99B from
// StoreArmorSelector::OnChange_ArmorType (0x3764768) BEFORE DisplayArmors (0x37647A0); the dead window then calls
// GameObject.SetActive on its destroyed tip objects, which throws a NullReferenceException in a player build and
// aborts the store's armor shelf (device logs 09_12-09-03 and 09_12-09-26: inventory armor tab -> store armor tab).
// Guard the listener: if this window's native object is gone (UnityEngine.Object.m_CachedPtr at +0x10 == 0), return.
//   tramp: ldr x16,[x0,#0x10] ; cbz x16,+12 ; sub sp,sp,#0x30 (displaced) ; b site+4 ; ret
#define WH_TIPS_RVA 0x4550EF4ULL
static int install_warehouse_tips_guard(uintptr_t base) {
    uintptr_t site = base + WH_TIPS_RVA;
    uint32_t w0 = 0;
    if (read_word(site, &w0) != 0) return 0;
    if (w0 != 0xD100C3FFu) { LOGW("whguard: WarehouseWindow::CheckWarehouseNewTips word %08x != d100c3ff; refused", w0); return -1; }
    uint32_t *t = (uint32_t *)alloc_exec_b_range(site);
    if (!t) { LOGW("whguard: no page within branch range; refused"); return -1; }
    uint32_t back = enc_b((uintptr_t)&t[3], site + 4), bs = enc_b(site, (uintptr_t)t);
    if (!back || !bs) { LOGW("whguard: branch out of range; refused"); munmap(t, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    t[0] = 0xF9400810u; // ldr x16,[x0,#0x10]   (m_CachedPtr)
    t[1] = 0xB4000070u; // cbz x16,+12 -> t[4]
    t[2] = 0xD100C3FFu; // sub sp,sp,#0x30      (displaced first word)
    t[3] = back;        // b site+4
    t[4] = 0xD65F03C0u; // ret                  (destroyed window: ignore the event)
    __builtin___clear_cache((char *)t, (char *)&t[5]);
    int rc = write_word(site, bs);
    if (rc != 0) { LOGW("whguard: site write failed (errno=%d)", -rc); munmap(t, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    LOGI("whguard: WarehouseWindow::CheckWarehouseNewTips ignores a destroyed window @%p (tramp %p)", (void *)site, (void *)t);
    return 1;
}

// embMATCH8b: balance the embINV forcehook. Stock BaseWindow::Show (0x406E98C) calls OnEnable (vtable +0x1d8) and then
// tail-calls OnAddListener (+0x1b8); BaseWindow::Hide (0x40659C0) calls OnRemoveListener (+0x1c8) and then OnDisable
// (+0x1e8) (vtable slots read from the metadata, review wf_809b7dc8-2d7). The embINV symptom ("OnAddListener never runs")
// was OnEnable throwing in CheckWarehouseNewTips, which aborted Show before its tail call. With that fixed (null-safe
// words + whguard) Show registers the 26 listeners itself AND the forcehook registers them again; Hide's stock removal
// takes one copy (Delegate.Remove removes one occurrence) and the other stayed on the destroyed window, so store
// broadcasts threw NREs (CheckWarehouseNewTips, UIWrapContent.CacheScrollView; logs 09_12-09-26, 09_12-10-18).
// OnAddListener 0x454F4A0 and OnRemoveListener 0x454FF0C register the same 26 (event, delegate type, method, target)
// pairs (verified), so in OnDisable, right after the stock removal, we remove the forcehook's copy for the instance it
// registered and clear g_wh_forced_inst. Balanced either way: 2 adds/2 removes when OnEnable completes; if OnEnable
// throws again it is 1/1 plus a no-op removal (EventCenter only LogErrors, never throws, for a missing listener).
// Known cost (follow-up): while the window is open each WarehouseWindow handler runs twice per broadcast.
//   tramp: ldr x17,=&g_wh_forced_inst ; ldr x16,[x17] ; cmp x16,x0 ; b.ne orig ; str xzr,[x17]
//          save x0/x1/x30 ; mov x1,#0 ; blr OnRemoveListener ; restore
//   orig:  stp x30,x21,[sp,#-0x20]! (displaced) ; ldr x16,=site+4 ; br x16
#define WH_ONDISABLE_RVA 0x45510C0ULL
#define WH_ONREMOVE_RVA  0x454FF0CULL
static int install_warehouse_unlisten(uintptr_t base) {
    uintptr_t site = base + WH_ONDISABLE_RVA;
    uint32_t w0 = 0;
    if (read_word(site, &w0) != 0) return 0;
    if (w0 != 0xA9BE57FEu) { LOGW("whunlisten: WarehouseWindow::OnDisable word %08x != a9be57fe; refused", w0); return -1; }
    uint32_t *t = (uint32_t *)alloc_exec_b_range(site);
    if (!t) { LOGW("whunlisten: no page within branch range; refused"); return -1; }
    uint32_t bs = enc_b(site, (uintptr_t)t);
    if (!bs) { LOGW("whunlisten: branch out of range; refused"); munmap(t, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    static const uint32_t code[] = {
        0x58000231u, // 0x00 ldr x17,#0x44  -> &g_wh_forced_inst
        0xF9400230u, // 0x04 ldr x16,[x17]
        0xEB00021Fu, // 0x08 cmp x16,x0
        0x54000161u, // 0x0c b.ne #0x38      (not the instance we force-registered: stock path only)
        0xF900023Fu, // 0x10 str xzr,[x17]   (the next OnEnable registers again)
        0xD10083FFu, // 0x14 sub sp,sp,#0x20
        0xA90007E0u, // 0x18 stp x0,x1,[sp]
        0xF9000BFEu, // 0x1c str x30,[sp,#0x10]
        0xD2800001u, // 0x20 mov x1,#0       (MethodInfo; x0 = this)
        0x58000150u, // 0x24 ldr x16,#0x4c  -> OnRemoveListener
        0xD63F0200u, // 0x28 blr x16
        0xF9400BFEu, // 0x2c ldr x30,[sp,#0x10]
        0xA94007E0u, // 0x30 ldp x0,x1,[sp]
        0x910083FFu, // 0x34 add sp,sp,#0x20
        0xA9BE57FEu, // 0x38 stp x30,x21,[sp,#-0x20]!  (displaced first word)
        0x580000D0u, // 0x3c ldr x16,#0x54  -> site+4
        0xD61F0200u, // 0x40 br x16
    };
    for (int i = 0; i < 17; i++) t[i] = code[i];
    uintptr_t fi = (uintptr_t)&g_wh_forced_inst, rm = base + WH_ONREMOVE_RVA, back = site + 4;
    memcpy(&t[17], &fi, 8); memcpy(&t[19], &rm, 8); memcpy(&t[21], &back, 8);
    __builtin___clear_cache((char *)t, (char *)&t[23]);
    int rc = write_word(site, bs);
    if (rc != 0) { LOGW("whunlisten: site write failed (errno=%d)", -rc); munmap(t, (size_t)sysconf(_SC_PAGESIZE)); return -1; }
    LOGI("whunlisten: WarehouseWindow::OnDisable removes the forced listeners @%p (tramp %p)", (void *)site, (void *)t);
    return 1;
}

// embMATCH6: Tier 3 bot behaviour (peek state machine, LOS cover, last-seen search, strafe/backpedal legs) plus
// the Tier 1/2 AI word patches. See ai_hooks.c and docs/design/ai-behaviour.md.
#include "ai_hooks.c"
#endif

static void *gate_thread(void *_unused) {
    (void)_unused;
    for (int i = 0; i < 2000 && g_il2cpp_base == 0; i++) { // up to ~20 s
        dl_iterate_phdr(find_il2cpp_cb, 0);
        if (g_il2cpp_base) break;
        usleep(10 * 1000);
    }
    if (g_il2cpp_base == 0) { LOGE("gate: libil2cpp.so not found; sign-in/ff_late gate patches skipped"); return 0; }
#ifndef CNR_MINIMAL
    mapsel_load_marker(); // which maps have nav assets in the installed base.apk (assets/cnr/nav_ready.txt)
#endif

    int bdone[N_GATE_PATCHES]; memset(bdone, 0, sizeof(bdone));
    int sdone[N_EARLY_STUBS]; memset(sdone, 0, sizeof(sdone));
    int wdone[N_EARLY_WORD_PATCHES]; memset(wdone, 0, sizeof(wdone));
    int tdone[N_TRACE_TARGETS]; memset(tdone, 0, sizeof(tdone));
    int fbdone = 0;
    int whdone = 0;
    int wudone = 0;
    int aiw = 1, t3done = 0;
#ifdef CNR_MINIMAL
    int left = N_GATE_PATCHES; // minimal: only the sign-in gate branch; no anti-cheat/ff_late stubs
#else
    int left = N_GATE_PATCHES + N_EARLY_STUBS + N_EARLY_WORD_PATCHES + N_TRACE_TARGETS + 1 + 1 + 1 + 2; // +1 spawn fallback, +1 warehouse tips guard, +1 warehouse unlisten, +2 AI words/T3 hooks
#endif
    for (int tick = 0; tick < 3000 && left > 0; tick++) { // poll every 10 ms, up to ~30 s
        for (int i = 0; i < N_GATE_PATCHES; i++) {
            if (bdone[i]) continue;
            const cnr_branch_patch_t *p = &GATE_PATCHES[i];
            uintptr_t at = g_il2cpp_base + p->rva, to = g_il2cpp_base + p->target_rva;
            uint32_t w = 0, tw = 0;
            if (read_word(at, &w) != 0 || read_word(to, &tw) != 0) continue;
            if (w != p->expect || tw != p->target_expect) continue; // not decoded yet (or a different build)
            uint32_t insn = cnr_encode_branch(at, to);
            if (insn == 0) { LOGE("gate: %s not encodable", p->name); bdone[i] = 1; left--; continue; }
            int rc = write_word(at, insn);
            if (rc == 0) LOGI("gate: %s @%p b=%08x (was %08x) after %d ms", p->name, (void *)at, insn, w, tick * 10);
            else         LOGW("gate: %s @%p FAILED (mprotect errno=%d)", p->name, (void *)at, -rc);
            bdone[i] = 1; left--;
        }
#ifndef CNR_MINIMAL
        for (int i = 0; i < N_EARLY_STUBS; i++) {
            if (sdone[i]) continue;
            const cnr_early_stub_t *p = &EARLY_STUBS[i];
            uintptr_t at = g_il2cpp_base + p->rva;
            uint32_t w = 0;
            if (read_word(at, &w) != 0) continue;
            if (w != p->expect) continue; // not decoded yet (or a different build)
            int rc = write_stub(at, p->ret_val); // movz w0,#ret_val ; ret
            if (rc == 0) LOGI("gate: %s @%p ret=%d (was %08x) after %d ms", p->name, (void *)at, p->ret_val, w, tick * 10);
            else         LOGW("gate: %s @%p FAILED (mprotect errno=%d)", p->name, (void *)at, -rc);
            sdone[i] = 1; left--;
        }
        for (int i = 0; i < N_EARLY_WORD_PATCHES; i++) {
            if (wdone[i]) continue;
            const cnr_word_patch_t *p = &EARLY_WORD_PATCHES[i];
            uintptr_t at = g_il2cpp_base + p->rva;
            uint32_t w = 0;
            if (read_word(at, &w) != 0) continue;
            if (w != p->expect) continue; // not decoded yet (or a different build)
            int rc = write_word(at, p->word);
            if (rc == 0) LOGI("gate: %s @%p %08x -> %08x after %d ms", p->name, (void *)at, w, p->word, tick * 10);
            else         LOGW("gate: %s @%p FAILED (mprotect errno=%d)", p->name, (void *)at, -rc);
            wdone[i] = 1; left--;
        }
        if (!fbdone && install_spawn_fallback(g_il2cpp_base) != 0) { fbdone = 1; left--; }
        if (!whdone && install_warehouse_tips_guard(g_il2cpp_base) != 0) { whdone = 1; left--; }
        if (!wudone && install_warehouse_unlisten(g_il2cpp_base) != 0) { wudone = 1; left--; }
        if (aiw && apply_ai_word_patches(g_il2cpp_base) == 0) { aiw = 0; left--; }
        if (!t3done && install_ai_hooks(g_il2cpp_base) != 0) { t3done = 1; left--; }
        // Entry-trace hooks go last in the tick, so a stub/word patch at the same site is already in place.
        for (int i = 0; i < N_TRACE_TARGETS; i++) {
            if (tdone[i]) continue;
            if (install_trace(g_il2cpp_base, i) != 0) { tdone[i] = 1; left--; }
        }
#endif
        if (left > 0) usleep(10 * 1000);
    }
    for (int i = 0; i < N_GATE_PATCHES; i++) {
        if (bdone[i]) continue;
        uint32_t w = 0, tw = 0;
        read_word(g_il2cpp_base + GATE_PATCHES[i].rva, &w);
        read_word(g_il2cpp_base + GATE_PATCHES[i].target_rva, &tw);
        LOGW("gate: %s NOT applied: first words %08x/%08x, expected %08x/%08x",
             GATE_PATCHES[i].name, w, tw, GATE_PATCHES[i].expect, GATE_PATCHES[i].target_expect);
    }
#ifndef CNR_MINIMAL
    for (int i = 0; i < N_EARLY_STUBS; i++) {
        if (sdone[i]) continue;
        uint32_t w = 0;
        read_word(g_il2cpp_base + EARLY_STUBS[i].rva, &w);
        LOGW("gate: %s NOT applied: first word %08x, expected %08x",
             EARLY_STUBS[i].name, w, EARLY_STUBS[i].expect);
    }
    for (int i = 0; i < N_EARLY_WORD_PATCHES; i++) {
        if (wdone[i]) continue;
        uint32_t w = 0;
        read_word(g_il2cpp_base + EARLY_WORD_PATCHES[i].rva, &w);
        LOGW("gate: %s NOT applied: word %08x, expected %08x",
             EARLY_WORD_PATCHES[i].name, w, EARLY_WORD_PATCHES[i].expect);
    }
    for (int i = 0; i < N_TRACE_TARGETS; i++) {
        if (tdone[i]) continue;
        uint32_t w = 0;
        read_word(g_il2cpp_base + TRACE_TARGETS[i].rva, &w);
        LOGW("trace: %s NOT hooked: first word %08x, expected %08x", TRACE_TARGETS[i].name, w, TRACE_TARGETS[i].expect);
    }
    if (!wudone) LOGW("whunlisten: NOT applied (WarehouseWindow::OnDisable not readable)");
    if (!whdone) LOGW("whguard: NOT applied (WarehouseWindow::CheckWarehouseNewTips not readable)");
    if (!fbdone) {
        uint32_t w = 0, wc = 0, w3 = 0;
        read_word(g_il2cpp_base + SPAWN_CASE2_RVA, &w);
        read_word(g_il2cpp_base + SPAWN_COMMON_RVA, &wc);
        read_word(g_il2cpp_base + SPAWN_CASE3_RVA, &w3);
        LOGW("spawnfb: NOT applied: words %08x/%08x/%08x, expected F9403A61/B9401828/F9405261", w, wc, w3);
    }
    if (aiw) ai_words_log_pending(g_il2cpp_base);
    if (!t3done) t3_log_pending(g_il2cpp_base);
#endif
    (void)sdone; (void)wdone; (void)tdone; (void)fbdone; (void)aiw; (void)t3done;
    return 0;
}

// Breadcrumb per WORD_GROUPS entry, readable from a debugger / tombstone: 0 = not tried, 1 = skipped (expect
// mismatch or unreadable; nothing written), 2 = staged (stage0 written, body not switched on), 3 = applied,
// 4 = already applied (every word was already the new word).
static volatile int g_word_group_state[N_WORD_GROUPS];

// Apply one all-or-nothing group with the safe write order described at cnr_word_group_t. Returns 1 if the new
// body is live (applied now or already), 0 otherwise.
static int apply_word_group(uintptr_t base, int gi) {
    const cnr_word_group_t *g = &WORD_GROUPS[gi];
    int n_new = 0;
    for (int i = 0; i < g->n; i++) {
        uintptr_t at = base + g->w[i].rva;
        uint32_t w = 0;
        if (read_word(at, &w) != 0) {
            LOGW("showall-group: %s skipped (word %d %s @%p not readable)", g->name, i, g->w[i].name, (void *)at);
            g_word_group_state[gi] = 1;
            return 0;
        }
        if (w == g->w[i].word) { n_new++; continue; }
        if (w != g->w[i].expect) {
            LOGW("showall-group: %s skipped (word %d %s @%p %08x != %08x)", g->name, i, g->w[i].name, (void *)at,
                 w, g->w[i].expect);
            g_word_group_state[gi] = 1;
            return 0;
        }
    }
    if (n_new == g->n) {
        LOGI("showall-group: %s already applied (%d/%d)", g->name, g->n, g->n);
        g_word_group_state[gi] = 4;
        return 1;
    }
    if (n_new != 0) { // a mix of old and new words: never ours (we only write after a full expect match)
        LOGW("showall-group: %s skipped (%d/%d words already new; mixed state)", g->name, n_new, g->n);
        g_word_group_state[gi] = 1;
        return 0;
    }
    uintptr_t at0 = base + g->w[0].rva;
    int rc = write_word(at0, g->stage0);
    if (rc != 0) {
        LOGW("showall-group: %s FAILED staging @%p (mprotect errno=%d); nothing written", g->name, (void *)at0, -rc);
        g_word_group_state[gi] = 1;
        return 0;
    }
    g_word_group_state[gi] = 2;
    LOGI("showall-group: %s staged @%p %08x -> %08x", g->name, (void *)at0, g->w[0].expect, g->stage0);
    for (int i = g->n - 1; i >= 1; i--) {
        uintptr_t at = base + g->w[i].rva;
        rc = write_word(at, g->w[i].word);
        if (rc != 0) {
            LOGW("showall-group: %s FAILED at word %d %s @%p (mprotect errno=%d); staging branch left in place",
                 g->name, i, g->w[i].name, (void *)at, -rc);
            return 0;
        }
    }
    rc = write_word(at0, g->w[0].word);
    if (rc != 0) {
        LOGW("showall-group: %s FAILED at word 0 %s @%p (mprotect errno=%d); staging branch left in place",
             g->name, g->w[0].name, (void *)at0, -rc);
        return 0;
    }
    g_word_group_state[gi] = 3;
    LOGI("showall-group: %s %d/%d applied (@%p..%p)", g->name, g->n, g->n, (void *)at0,
         (void *)(base + g->w[g->n - 1].rva));
    return 1;
}

static void *patch_thread(void *_unused) {
    (void)_unused;
    // Wait for libil2cpp.so to be mapped. HTProtect decodes the code segment around load; we additionally
    // settle before writing. The store opens many seconds into the lobby, so there is ample margin.
    for (int i = 0; i < 120 && g_il2cpp_base == 0; i++) {
        dl_iterate_phdr(find_il2cpp_cb, 0);
        if (g_il2cpp_base) break;
        usleep(500 * 1000); // 0.5s
    }
    if (g_il2cpp_base == 0) { LOGE("patch: libil2cpp.so not found; store patch skipped"); return 0; }
    LOGI("patch: libil2cpp.so base=%p; settling before applying %d patches", (void *)g_il2cpp_base, N_PATCHES);
    sleep(8); // let HTProtect finish decoding the code segment

    int ok = 0;
    for (int i = 0; i < N_PATCHES; i++) {
        uintptr_t addr = g_il2cpp_base + PATCHES[i].rva;
        uint32_t before = *(volatile uint32_t *)addr; // first word, for the log
        int rc = write_stub(addr, PATCHES[i].ret_val);
        if (rc == 0) {
            LOGI("patch: %s @%p ret=%d (was %08x)", PATCHES[i].name, (void *)addr, PATCHES[i].ret_val, before);
            ok++;
        } else {
            LOGW("patch: %s @%p FAILED (mprotect errno=%d)", PATCHES[i].name, (void *)addr, -rc);
        }
    }
    LOGI("patch: applied %d/%d store-visibility patches", ok, N_PATCHES);

    // Shop "show everything": retarget each store list-builder's IsShowStore skip-branch to the item-append
    // block (one 32-bit word each), with an expect check so we only write when the decoded "before" word
    // matches. The list-builders run when the store opens (well after this settle), so the write is in place.
    int wok = 0;
    for (int i = 0; i < N_WORD_PATCHES; i++) {
        uintptr_t at = g_il2cpp_base + WORD_PATCHES[i].rva;
        uint32_t w;
        if (read_word(at, &w) != 0) { LOGW("showall: %s @%p not readable yet", WORD_PATCHES[i].name, (void *)at); continue; }
        if (w != WORD_PATCHES[i].expect) {
            LOGW("showall: %s @%p word %08x != expect %08x; skipped", WORD_PATCHES[i].name, (void *)at, w, WORD_PATCHES[i].expect);
            continue;
        }
        int rc = write_word(at, WORD_PATCHES[i].word);
        if (rc == 0) { LOGI("showall: %s @%p %08x -> %08x", WORD_PATCHES[i].name, (void *)at, w, WORD_PATCHES[i].word); wok++; }
        else LOGW("showall: %s @%p FAILED (mprotect errno=%d)", WORD_PATCHES[i].name, (void *)at, -rc);
    }
    LOGI("showall: applied %d/%d store-list show-all patches", wok, N_WORD_PATCHES);
    int gok = 0;
    for (int i = 0; i < N_WORD_GROUPS; i++) gok += apply_word_group(g_il2cpp_base, i);
    LOGI("showall-group: %d/%d word groups live", gok, N_WORD_GROUPS);
    install_fix_hooks(g_il2cpp_base); // install the inventory fix (force WarehouseWindow::OnAddListener)
    return 0;
}

// ---- native anti-kill: seccomp trap of the raw termination syscalls ----------------------------
//
// emb18 proved the death is an UNCATCHABLE, raw-syscall termination: the guard heartbeat ran to t=30 s, touch
// events continued, the process then vanished with NO crash signal (our SIGSEGV/ABRT/... handlers stayed
// silent => not a native crash) and NO `guard: swallowed` (=> not via the libc GOT we hooked). That is the
// protection stack issuing exit_group()/kill(self,SIGKILL)/tgkill via `svc` directly, below libc. GOT hooking
// and signal handlers cannot see that; a seccomp-BPF filter can. We install one (applied to every thread via
// TSYNC) that traps the terminators and raises SIGSYS to the calling thread, where our handler turns the kill
// into a no-op (sets x0=0 and returns, so the syscall "succeeds" having done nothing).
//
// Surgical so we do not break the Android runtime: exit/exit_group are trapped unconditionally (a playing app
// never calls them), but kill/tkill/tgkill are trapped ONLY when the signal is SIGKILL(9) or SIGABRT(6).
// ART uses tgkill with SIGRTMIN+/SIGQUIT for GC and thread suspension and thread dumps — those are NOT in the
// trap set, so they pass straight through and the runtime keeps working.
static volatile int g_sigsys_logged;

static void sigsys_handler(int sig, siginfo_t *si, void *uc_) {
    (void)sig;
    ucontext_t *uc = (ucontext_t *)uc_;
    int nr = si->si_syscall;
    unsigned long a0 = uc->uc_mcontext.regs[0], a1 = uc->uc_mcontext.regs[1], a2 = uc->uc_mcontext.regs[2];
    unsigned long pc = (unsigned long)si->si_call_addr;
    if (g_sigsys_logged < 24) {
        g_sigsys_logged++;
        Dl_info di;
        const char *lib = "?"; unsigned long off = 0;
        if (pc && dladdr((void *)pc, &di) && di.dli_fname) { lib = di.dli_fname; off = pc - (uintptr_t)di.dli_fbase; }
        LOGW("guard: TRAPPED+swallowed kill syscall nr=%d args=%lu,%lu,%lu from %s+0x%lx", nr, a0, a1, a2, lib, off);
    }
    // Neutralise: pretend the syscall returned 0. The kernel aborted it (RET_TRAP) and advanced PC past the
    // svc, so on return the caller simply sees success and keeps running instead of dying.
    uc->uc_mcontext.regs[0] = 0;
}

static void install_antikill_seccomp(void) {
    struct sigaction sa; memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = sigsys_handler; sa.sa_flags = SA_SIGINFO | SA_ONSTACK; sigemptyset(&sa.sa_mask);
    if (sigaction(SIGSYS, &sa, 0) != 0) { LOGE("antikill: sigaction(SIGSYS) failed errno=%d", errno); return; }

    // seccomp_data offsets: nr@0, arch@4, args[1]@24, args[2]@32 (low word first, little-endian).
    // IMPORTANT: __NR_exit (93) is PER-THREAD exit (bionic's thread pool calls it on every thread teardown) —
    // trapping it crashes startup. Only __NR_exit_group (94) ends the process. We use RET_ERRNO (EPERM), not
    // RET_TRAP: the kill syscall simply returns an error with NO signal, so a protector thread that blocks
    // SIGSYS cannot be hard-killed by our own filter, and no SIGSYS handler is needed. The caller sees the
    // kill "fail" and keeps running. exit_group is blocked unconditionally (a running app never calls it);
    // kill/tkill/tgkill only for SIGKILL(9)/SIGABRT(6) so ART's GC/suspension/dump signals pass through.
    #define OFF_NR   (offsetof(struct seccomp_data, nr))
    #define OFF_ARCH (offsetof(struct seccomp_data, arch))
    #define OFF_A1   (offsetof(struct seccomp_data, args[1]))
    #define OFF_A2   (offsetof(struct seccomp_data, args[2]))
    #define RET_DENY (SECCOMP_RET_ERRNO | (EPERM & SECCOMP_RET_DATA))
    struct sock_filter filter[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, OFF_ARCH),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_AARCH64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),              // I2 other arch -> allow
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, OFF_NR),               // I3
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_exit_group, 12, 0), // I4 -> DENY(I17)
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_kill,        3, 0), // I5 -> KILLCHK(I9)
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_tkill,       2, 0), // I6 -> KILLCHK
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_tgkill,      5, 0), // I7 -> TGCHK(I13)
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),              // I8 default allow
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, OFF_A1),               // I9 KILLCHK: sig = args[1]
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 9, 6, 0),             // I10 SIGKILL -> DENY
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 6, 5, 0),             // I11 SIGABRT -> DENY
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),              // I12 allow
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, OFF_A2),               // I13 TGCHK: sig = args[2]
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 9, 2, 0),             // I14 SIGKILL -> DENY
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 6, 1, 0),             // I15 SIGABRT -> DENY
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),              // I16 allow
        BPF_STMT(BPF_RET | BPF_K, RET_DENY),                      // I17 DENY (EPERM, no signal)
    };
    struct sock_fprog prog = { .len = (unsigned short)(sizeof(filter) / sizeof(filter[0])), .filter = filter };

    prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0); // app already sets this; harmless to repeat
    long rc = syscall(__NR_seccomp, SECCOMP_SET_MODE_FILTER, SECCOMP_FILTER_FLAG_TSYNC, &prog);
    if (rc != 0) { // fall back to prctl (current thread + descendants only)
        LOGW("antikill: seccomp(TSYNC) failed errno=%d; trying prctl", errno);
        rc = prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &prog, 0, 0);
    }
    if (rc == 0) LOGI("antikill: seccomp filter installed (exit_group + kill-family SIGKILL/SIGABRT -> EPERM)");
    else         LOGE("antikill: seccomp install failed errno=%d (app runs unprotected)", errno);
}

// ---- crash reporter (diagnostic) ---------------------------------------------------------------
//
// The device capture is uid-filtered to the app, so a native SIGSEGV leaves NO visible trace (the tombstone
// is written by debuggerd/tombstoned under another uid, and am_kill/am_proc_died come from system_server).
// That means every "instant vanish, no onDestroy" could be either a native anti-tamper kill OR an ordinary
// native crash (e.g. tapping a store item whose asset is in the still-unresolved ff_late pack). We install
// our own handlers for the catchable fatal signals and log the signal, fault address, PC/LR and the library
// each lies in (dladdr) to tag CNRBOOT — which the player's app-scoped capture DOES record — then chain to
// the previous handler so the process dies exactly as it would have. If a run ends with a CNRBOOT CRASH line
// => native crash (we get the site); if it ends with no such line and no `guard: swallowed` => the kill is a
// raw syscall (seccomp fallback). This is diagnostic only; it changes no game behaviour.
static struct sigaction g_old_sa[65];
static volatile int g_in_crash;

static void hexcat(char *buf, size_t *o, size_t cap, const char *label, unsigned long v) {
    static const char H[] = "0123456789abcdef";
    for (const char *p = label; *p && *o < cap - 1; p++) buf[(*o)++] = *p;
    if (*o < cap - 3) { buf[(*o)++]='0'; buf[(*o)++]='x'; }
    char tmp[16]; int n=0; if (!v) tmp[n++]='0'; while (v && n<16){ tmp[n++]=H[v&0xf]; v>>=4; }
    while (n>0 && *o<cap-1) buf[(*o)++]=tmp[--n];
    if (*o<cap-1) buf[(*o)++]=' ';
}

static void crash_handler(int sig, siginfo_t *si, void *uc_) {
    char buf[256]; size_t o=0;
    const char *t="CRASH "; for (const char *p=t;*p;p++) buf[o++]=*p;
    hexcat(buf,&o,sizeof buf,"sig=",(unsigned long)sig);
    hexcat(buf,&o,sizeof buf,"code=",(unsigned long)si->si_code);
    hexcat(buf,&o,sizeof buf,"fault=",(unsigned long)si->si_addr);
    unsigned long pc=0, lr=0, sp=0;
    ucontext_t *uc=(ucontext_t*)uc_;
    if (uc){ pc=uc->uc_mcontext.pc; lr=uc->uc_mcontext.regs[30]; sp=uc->uc_mcontext.sp; }
    hexcat(buf,&o,sizeof buf,"pc=",pc);
    hexcat(buf,&o,sizeof buf,"lr=",lr);
    hexcat(buf,&o,sizeof buf,"sp=",sp);
    buf[o]=0;
    __android_log_write(ANDROID_LOG_ERROR, TAG, buf);
    if (!g_in_crash) { // dladdr is not async-signal-safe; attempt once, guarded
        g_in_crash=1;
        Dl_info di;
        if (pc && dladdr((void*)pc,&di) && di.dli_fname)
            LOGE("CRASH pc in %s +0x%lx", di.dli_fname, (unsigned long)(pc-(uintptr_t)di.dli_fbase));
        if (lr && dladdr((void*)lr,&di) && di.dli_fname)
            LOGE("CRASH lr in %s +0x%lx", di.dli_fname, (unsigned long)(lr-(uintptr_t)di.dli_fbase));
    }
    // chain to the previous handler so death is unchanged
    struct sigaction *old = (sig>=0 && sig<65) ? &g_old_sa[sig] : 0;
    if (old && (old->sa_flags & SA_SIGINFO) && old->sa_sigaction) old->sa_sigaction(sig,si,uc_);
    else if (old && old->sa_handler && old->sa_handler!=SIG_DFL && old->sa_handler!=SIG_IGN) old->sa_handler(sig);
    else { sigaction(sig, old, 0); /* restore default; returning re-executes faulting insn -> natural death */ }
}

static void install_crash_reporter(void) {
    int sigs[]={SIGSEGV,SIGBUS,SIGILL,SIGABRT,SIGFPE,SIGTRAP};
    struct sigaction sa; memset(&sa,0,sizeof sa);
    sa.sa_sigaction=crash_handler; sa.sa_flags=SA_SIGINFO|SA_ONSTACK; sigemptyset(&sa.sa_mask);
    for (unsigned i=0;i<sizeof(sigs)/sizeof(sigs[0]);i++) sigaction(sigs[i], &sa, &g_old_sa[sigs[i]]);
    LOGI("crash reporter installed (SIGSEGV/BUS/ILL/ABRT/FPE/TRAP)");
}

// ---- native anti-enforcement: neutralise the protection stack's process-kill primitives ---------
//
// With every C# self-exit path stubbed (Application.Quit + the ACTk managers), the emb16 device run still
// vanished to the home screen instantly, mid-interaction, with NO onDestroy/onPause, NO crash dialog, and NO
// tombstone/DEBUG/signal line anywhere in logcat (user-confirmed: "instantly vanished", while browsing store
// items; a real SIGSEGV would leave a tombstone). That is the signature of a *native* silent kill from the
// NetEase protection stack (libNetHTProtect.so + helpers, loaded ~7 s in): a CRC/maps/dlopen scan noticing our
// injected library or in-memory edits and calling _exit()/kill()/abort() straight from native code, below the
// managed layer.
//
// We cannot remove HTProtect (libil2cpp.so's first DT_NEEDED is libhtp2cppdecode.so — it decrypts the game's
// own code at runtime). The root-free way to keep decryption while killing *enforcement* is to intercept the
// kill primitives in-process, and to do it ONLY for the protection libraries: we rewrite each protection
// library's own GOT (its imported-function pointer table) so its calls to kill/tgkill/pthread_kill/raise/
// abort/exit/_exit/_Exit/ptrace land in our no-op shims. Every other module keeps the real libc, so normal
// process shutdown is untouched — this is surgical, not a global override. (A protector that invokes these via
// a raw `svc` syscall instead of the PLT would bypass GOT hooking; if the device log shows it still dies, the
// next step is a seccomp SIGSYS trap. GOT hooking is the cheaper first move and catches the common libc path.)
static const char *const GUARD_LIBS[] = {
    "libNetHTProtect.so", "libhtp2cppdecode.so", "libhtpseek.so", "libhtpcrash.so",
    "libpglarmor.so", "libnms.so", "libapminsighta.so", "libanogs.so", "libmsaoaidsec.so",
};
#define N_GUARD_LIBS ((int)(sizeof(GUARD_LIBS) / sizeof(GUARD_LIBS[0])))

static int (*g_real_kill)(pid_t, int);
static int (*g_real_tgkill)(int, int, int);
static long (*g_real_prctl)(int, unsigned long, unsigned long, unsigned long, unsigned long);

// Self-directed lethal signals are the kill; swallow them. Signals to other processes pass through.
static int shim_kill(pid_t pid, int sig) {
    if (pid == getpid() || pid == 0 || pid == -getpid()) { LOGW("guard: swallowed kill(self,%d)", sig); return 0; }
    return g_real_kill ? g_real_kill(pid, sig) : 0;
}
static int shim_tgkill(int tgid, int tid, int sig) {
    if (tgid == getpid()) { LOGW("guard: swallowed tgkill(self,%d,%d)", tid, sig); return 0; }
    return g_real_tgkill ? g_real_tgkill(tgid, tid, sig) : 0;
}
static int shim_pthread_kill(pthread_t th, int sig) { (void)th; LOGW("guard: swallowed pthread_kill(%d)", sig); return 0; }
static int shim_raise(int sig) { LOGW("guard: swallowed raise(%d)", sig); return 0; }
static void shim_abort(void) { LOGW("guard: swallowed abort()"); /* return, do not terminate */ }
static void shim_exit(int code) { LOGW("guard: swallowed exit(%d)", code); }
static long shim_ptrace(int req, pid_t pid, void *a, void *d) { (void)req;(void)pid;(void)a;(void)d; return 0; }
static long shim_prctl(int option, unsigned long a2, unsigned long a3, unsigned long a4, unsigned long a5) {
    if (option == PR_GET_SECCOMP) return 0; // pretend "no seccomp" to anti-sandbox checks
    return g_real_prctl ? g_real_prctl(option, a2, a3, a4, a5) : 0;
}

// Name -> shim. Only functions a protector would use to end the process (or defeat a debugger).
static void *guard_shim_for(const char *name) {
    if (!strcmp(name, "kill"))          return (void *)shim_kill;
    if (!strcmp(name, "tgkill"))        return (void *)shim_tgkill;
    if (!strcmp(name, "pthread_kill"))  return (void *)shim_pthread_kill;
    if (!strcmp(name, "raise"))         return (void *)shim_raise;
    if (!strcmp(name, "abort"))         return (void *)shim_abort;
    if (!strcmp(name, "exit"))          return (void *)shim_exit;
    if (!strcmp(name, "_exit"))         return (void *)shim_exit;
    if (!strcmp(name, "_Exit"))         return (void *)shim_exit;
    if (!strcmp(name, "ptrace"))        return (void *)shim_ptrace;
    if (!strcmp(name, "prctl"))         return (void *)shim_prctl;
    return 0;
}

// Overwrite one GOT slot (pointer-sized) with EXEC preserved like write_word, under W^X.
static int write_ptr(uintptr_t slot, uintptr_t val) {
    long ps = sysconf(_SC_PAGESIZE);
    uintptr_t page = slot & ~((uintptr_t)ps - 1);
    size_t span = (slot + sizeof(uintptr_t)) - page;
    if (mprotect((void *)page, span, PROT_READ | PROT_WRITE) != 0) return -errno;
    __atomic_store_n((uintptr_t *)slot, val, __ATOMIC_SEQ_CST);
    return 0;
}

// Walk one loaded library's RELA relocations and repoint JUMP_SLOT/GLOB_DAT entries whose symbol is one of
// our targets. d_ptr values may be absolute or load-biased depending on the linker; normalise both ways.
static int guard_hook_one(struct dl_phdr_info *info) {
    uintptr_t base = (uintptr_t)info->dlpi_addr;
    const ElfW(Dyn) *dyn = 0;
    for (int i = 0; i < info->dlpi_phnum; i++)
        if (info->dlpi_phdr[i].p_type == PT_DYNAMIC)
            dyn = (const ElfW(Dyn) *)(base + info->dlpi_phdr[i].p_vaddr);
    if (!dyn) return 0;

    const ElfW(Sym) *symtab = 0; const char *strtab = 0;
    const ElfW(Rela) *jmprel = 0, *rela = 0; size_t jmprelsz = 0, relasz = 0;
    for (const ElfW(Dyn) *d = dyn; d->d_tag != DT_NULL; d++) {
        uintptr_t v = (uintptr_t)d->d_un.d_ptr;
        uintptr_t abs = (v && v < base) ? base + v : v; // normalise to absolute
        switch (d->d_tag) {
            case DT_SYMTAB:   symtab = (const ElfW(Sym) *)abs; break;
            case DT_STRTAB:   strtab = (const char *)abs; break;
            case DT_JMPREL:   jmprel = (const ElfW(Rela) *)abs; break;
            case DT_PLTRELSZ: jmprelsz = d->d_un.d_val; break;
            case DT_RELA:     rela = (const ElfW(Rela) *)abs; break;
            case DT_RELASZ:   relasz = d->d_un.d_val; break;
        }
    }
    if (!symtab || !strtab) return 0;

    int hooked = 0;
    const ElfW(Rela) *tables[2] = { jmprel, rela }; size_t sizes[2] = { jmprelsz, relasz };
    for (int t = 0; t < 2; t++) {
        const ElfW(Rela) *r = tables[t]; if (!r) continue;
        size_t n = sizes[t] / sizeof(ElfW(Rela));
        for (size_t i = 0; i < n; i++) {
            unsigned type = ELF64_R_TYPE(r[i].r_info);
            if (type != R_AARCH64_JUMP_SLOT && type != R_AARCH64_GLOB_DAT) continue;
            unsigned long si = ELF64_R_SYM(r[i].r_info);
            const char *name = strtab + symtab[si].st_name;
            void *shim = guard_shim_for(name);
            if (!shim) continue;
            uintptr_t slot = base + r[i].r_offset;
            if (*(uintptr_t *)slot == (uintptr_t)shim) continue; // already ours
            if (write_ptr(slot, (uintptr_t)shim) == 0) hooked++;
        }
    }
    return hooked;
}

static int guard_cb(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size; (void)data;
    if (!info->dlpi_name) return 0;
    for (int i = 0; i < N_GUARD_LIBS; i++) {
        if (strstr(info->dlpi_name, GUARD_LIBS[i])) {
            int h = guard_hook_one(info);
            if (h) LOGI("guard: hooked %d kill-primitive(s) in %s", h, GUARD_LIBS[i]);
            break;
        }
    }
    return 0;
}

__attribute__((unused)) static void *guard_thread(void *_unused) {
    (void)_unused;
    g_real_kill   = (int (*)(pid_t, int))dlsym(RTLD_DEFAULT, "kill");
    g_real_tgkill = (int (*)(int, int, int))dlsym(RTLD_DEFAULT, "tgkill");
    g_real_prctl  = (long (*)(int, unsigned long, unsigned long, unsigned long, unsigned long))dlsym(RTLD_DEFAULT, "prctl");
    LOGI("guard: watching for protection libs to neutralise their kill primitives");
    // Protection libs load progressively (NetHTProtect ~7 s, nms/pglarmor/apminsight ~9 s). Re-scan for ~40 s;
    // the pass is idempotent and also re-applies if a protector restores its own GOT.
    for (int tick = 0; tick < 400; tick++) {
        dl_iterate_phdr(guard_cb, 0);
        if (tick % 30 == 0) LOGI("guard: alive t=%ds", tick/10);
        usleep(100 * 1000);
    }
    return 0;
}

// Install the anti-kill seccomp filter LATE. At t=0 (emb20) HTProtect saw it during its init and wedged the
// file-check screen; the game reaches the hall ~10 s in, so we wait for libil2cpp (Unity up) and a short
// margin, then arm the filter — past HTProtect's init-time seccomp check but before the ~20 s raw-syscall
// kill that trails the ff_late give-up. The prctl(PR_GET_SECCOMP) GOT shim additionally hides it from any
// later re-check made through libc.
__attribute__((unused)) static void *antikill_thread(void *_unused) {
    (void)_unused;
    for (int i = 0; i < 3000 && g_il2cpp_base == 0; i++) { dl_iterate_phdr(find_il2cpp_cb, 0); if (g_il2cpp_base) break; usleep(10 * 1000); }
    usleep(5000 * 1000); // ~5 s after Unity is up => comfortably past HTProtect init, before the kill
    LOGI("antikill: arming seccomp now (delayed past HTProtect init)");
    install_antikill_seccomp();
    return 0;
}

__attribute__((constructor))
static void cnr_boot_init(void) {
    LOGI("constructor; pid=%d spawning boot threads", getpid());
    install_crash_reporter();
    pthread_t t;
#ifdef CNR_MINIMAL
    LOGI("MINIMAL build: server + sign-in gate only (no seccomp/guard/store/anti-cheat patches)");
    pthread_create(&t, 0, server_thread, 0);
    pthread_create(&t, 0, gate_thread, 0);
#else
    // Anti-kill cleanup (emb-htC): the NetEase detector libs (libNetHTProtect/libhtpcrash/libnms) are now
    // replaced by inert hollow stubs in the APK, so there is no native CRC/anti-debug and no native kill to
    // catch. The seccomp exit-trap (antikill_thread) and the GOT kill-primitive guard (guard_thread) are
    // therefore redundant and removed from the boot path — they were the "work around it" layer the removal
    // supersedes. The managed-watchdog defang stays (EARLY_WORD_PATCHES) as a cheap, source-level belt. The two
    // thread bodies are kept (marked unused) so the mechanism is a one-line re-enable if a device ever shows a
    // residual kill. Decode chain (libhtp2cppdecode/libhtpseek) is untouched.
    pthread_create(&t, 0, server_thread, 0);
    pthread_create(&t, 0, patch_thread, 0);
    pthread_create(&t, 0, gate_thread, 0);
#endif
}
