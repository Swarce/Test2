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

#define TAG "CNRBOOT"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO,  TAG, __VA_ARGS__)
#define LOGW(...) __android_log_print(ANDROID_LOG_WARN,  TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, TAG, __VA_ARGS__)

// ---- the in-APK server -------------------------------------------------------------------------
typedef int (*start_t)(const char *, int, int);

static void *server_thread(void *_unused) {
    (void)_unused;
    LOGI("server thread: loading libcnrsrv.so");
    void *h = dlopen("libcnrsrv.so", RTLD_NOW | RTLD_GLOBAL);
    if (!h) { LOGE("dlopen libcnrsrv.so failed: %s", dlerror()); return 0; }
    start_t start = (start_t)dlsym(h, "cnr_start");
    if (!start) { LOGE("dlsym cnr_start failed"); return 0; }
    int rc = start("/data/data/com.joydo.minestrikenew/files", 0, 0);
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
    // (Warehouse name-list redirect REVERTED for embINV8: embINV7 redirected the bl at 0x3FE2858
    // 0x30FF384 -> 0x30FE784, but on-device the inventory Weapon grid stayed empty with "Count: ???" and the
    // symptom was byte-identical before/after — so the name source is NOT the cause. "Count: ???" is the
    // untouched UI-prefab placeholder, meaning WarehouseWindow's weapon-refresh handler received a null/empty
    // list or never ran (five-agent workflow w5v7j6snv, unanimous). The bug is downstream of DisplayWeapons'
    // name list. This build removes the redirect (native source restored) and instead installs a read-only
    // entry-capture hook on DisplayWeapons (install_capture_hook) so the diag can read the ctrl's built list
    // [this+0x38] and settle whether DisplayWeapons runs / builds a list / dispatches null.)
};
#define N_WORD_PATCHES ((int)(sizeof(WORD_PATCHES) / sizeof(WORD_PATCHES[0])))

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

// Read one 8-byte pointer safely (same EFAULT-tolerant path as read_word). Returns -1 if unreadable.
static int read_ptr(uintptr_t addr, uintptr_t *out) {
    if (g_vm_readv_ok) {
        struct iovec local = { out, sizeof(*out) }, remote = { (void *)addr, sizeof(*out) };
        ssize_t n = process_vm_readv(getpid(), &local, 1, &remote, 1, 0);
        if (n == (ssize_t)sizeof(*out)) return 0;
        if (n < 0 && errno == EFAULT) return -1;
        g_vm_readv_ok = 0;
    }
    if (!mapping_readable(addr)) return -1;
    *out = *(volatile uintptr_t *)addr;
    return 0;
}

// --- capture hook: grab WarehouseWeaponListCtrl 'this' so the diag can read its built list ----------
// The inventory Weapon grid is fed by WarehouseWeaponListCtrl::DisplayWeapons(WeaponType,Boolean) @0x3FE25CC,
// which builds List<WeaponDatas> into [this+0x38] and broadcasts it (event 0x5A6) to WarehouseWindow. The grid
// is empty + "Count: ???" (the untouched UI-prefab placeholder), which means the window handler received a
// null/empty list OR DisplayWeapons never ran. To settle it WITHOUT a debugger, we inline-hook the method's
// entry to stash x0 (=this) into a global; the read-only diag then inspects [this+0x38] (list) / +0x68
// (isCollectionPage) / +0x6c (curWeaponType). The hook does NOTHING but store a pointer (no managed calls, no
// logging in the hot path). The 4-word prologue (sub sp; stp x29,x30; stp x28,x27; stp x26,x25) is all
// position-independent, so it is copied verbatim into the trampoline. Patched once at the boot settle window,
// long before any UI loads DisplayWeapons, so the 16-byte site rewrite is never torn by a concurrent call.
static volatile uintptr_t g_wh_ctrl;          // DisplayWeapons ENTRY: 'this' (x0) — proves the method runs
static volatile uintptr_t g_wh_disp_list;     // DisplayWeapons DISPATCH (0x3FE2FE4): broadcast list (x19) — proves
                                              // the 0x5A6 event is actually raised (vs a silent throw in phase-2)
static volatile uintptr_t g_wh_window;        // WarehouseWindow::OnRefreshList_Weapon ENTRY (window 'this')
static volatile uintptr_t g_wh_subscribed;    // WarehouseWindow::OnAddListener ENTRY ('this') — proves the window
                                              // actually runs its listener registration (incl. the 0x5A6 one)
static volatile uintptr_t g_wc_list;          // WarehouseWeaponController::OnRefreshList_Weapon ENTRY (list arg) —
                                              // the OTHER candidate 0x5A6 receiver; proves who the broadcast reaches
static volatile uintptr_t g_wh_onenable;      // WarehouseWindow::OnEnable ENTRY ('this') — does the window enable on open?
static volatile uintptr_t g_wh_removed;       // WarehouseWindow::OnRemoveListener ENTRY ('this') — is 0x5A6 being stripped?
#define WH_DISPLAYWEAPONS_RVA 0x3FE25CCULL
#define WH_DISPATCH_RVA       0x3FE2FE4ULL
#define WH_ONREFRESH_RVA      0x4553D5CULL  // one past the prologue adrp (all 4 words here are position-independent)
#define WH_ONADDLISTENER_RVA  0x454F4A0ULL  // WarehouseWindow::OnAddListener (natural entry; adrp relocated)
#define WC_ONREFRESH_RVA      0x37374F8ULL  // WarehouseWeaponController::OnRefreshList_Weapon (natural entry)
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
static void install_capture_hook(uintptr_t base, uintptr_t site_rva, uint32_t expect0, uint32_t str_insn,
                                 volatile uintptr_t *gp, const char *tag) {
    uintptr_t site = base + site_rva;
    uint32_t orig[4];
    for (int i = 0; i < 4; i++) {
        if (read_word(site + 4 * i, &orig[i]) != 0) { LOGW("caphook[%s]: site not readable yet @%p", tag, (void *)site); return; }
    }
    if (expect0 && orig[0] != expect0) { LOGW("caphook[%s]: word0 %08x != expect %08x; skipped", tag, orig[0], expect0); return; }
    uint32_t *tr = (uint32_t *)alloc_exec_near(site);
    if (!tr) { LOGW("caphook[%s]: alloc failed", tag); return; }
    uintptr_t ret = site + 16, gptr = (uintptr_t)gp;
    tr[0] = 0x58000151u;            // ldr x17, #0x28  -> gptr (slots 10/11)
    tr[1] = str_insn;               // str x<src>, [x17]
    // Relocate the 4 original words (slots 2..5), fixing up any PC-relative ADRP for its new location.
    int ok = 1;
    for (int i = 0; i < 4; i++)
        tr[2 + i] = reloc_word(orig[i], site + 4 * i, (uintptr_t)&tr[2 + i], &ok);
    if (!ok) { LOGW("caphook[%s]: ADRP out of range @%p; skipped", tag, (void *)site); munmap(tr, 4096); return; }
    tr[6] = 0x58000051u;            // ldr x17, #8     -> ret (slots 8/9)
    tr[7] = 0xD61F0220u;            // br x17
    memcpy(&tr[8], &ret, 8);
    memcpy(&tr[10], &gptr, 8);
    __builtin___clear_cache((char *)tr, (char *)tr + 48);
    uintptr_t tra = (uintptr_t)tr;
    uint32_t lo = (uint32_t)tra, hi = (uint32_t)(tra >> 32);
    if (write_word(site + 8, lo) != 0 || write_word(site + 12, hi) != 0 ||
        write_word(site + 4, 0xD61F0220u) != 0 || write_word(site + 0, 0x58000051u) != 0) {
        LOGW("caphook[%s]: site patch failed", tag); return;
    }
    LOGI("caphook[%s]: hooked @%p -> tramp %p", tag, (void *)site, (void *)tr);
}
// THE FIX: WarehouseWindow::OnEnable runs on open but the base lifecycle never calls the window's
// OnAddListener, so its 0x5A6 weapon-list listener is never registered and the broadcast is dropped (device-
// proven: OnEnable RAN, OnAddListener never ran, OnRemoveListener never ran, broadcast count=18). We hook
// OnEnable's entry and force-call OnAddListener(this) once per window instance (its MethodInfo arg is unused;
// OnRemoveListener never fires so one registration sticks). After this the window receives 0x5A6 and renders the
// owned weapons. Trampoline preserves x0/x1/x30 across the call, runs the 4 original (PI) prologue words, returns.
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
static void install_capture_hooks(uintptr_t base) {
    // Entry: store x0 (this) -> g_wh_ctrl. str x0,[x17] = 0xF9000220. expect sub sp,sp,#0xc0 = 0xD10303FF.
    install_capture_hook(base, WH_DISPLAYWEAPONS_RVA, 0xD10303FFu, 0xF9000220u, &g_wh_ctrl, "entry");
    // Dispatch: store x19 (broadcast list) -> g_wh_disp_list. str x19,[x17] = 0xF9000233. expect movz w0,#0x5a6
    // = 0x5280B4C0. If this global is set after opening the inventory, the 0x5A6 event IS raised (phase-2 did not
    // throw); if it stays null while entry fired, DisplayWeapons returns before dispatch (silent phase-2 throw).
    install_capture_hook(base, WH_DISPATCH_RVA, 0x5280B4C0u, 0xF9000233u, &g_wh_disp_list, "dispatch");
    // Handler: WarehouseWindow::OnRefreshList_Weapon(this, PropsType, list). Hook one word past its prologue adrp
    // (0x4553D5C, ldrb w8,[x22,#0xf49]) where x0 is still 'this' and the 4 words are position-independent. If
    // g_wh_window is set after opening the inventory, the 0x5A6 listener IS invoked (=> fault is inside the
    // handler); if it stays null while g_wh_disp_list is set, the broadcast found NO listener (OnAddListener/
    // OnEnable didn't register for the open window) => fix is the subscription, not DisplayWeapons.
    install_capture_hook(base, WH_ONREFRESH_RVA, 0x397D26C8u, 0xF9000220u, &g_wh_window, "handler");
    // Does WarehouseWindow actually register its listeners (incl. 0x5A6)? store x0 (this) -> g_wh_subscribed.
    install_capture_hook(base, WH_ONADDLISTENER_RVA, 0xF81D0FFEu, 0xF9000220u, &g_wh_subscribed, "subscribe");
    // The OTHER candidate 0x5A6 receiver: WarehouseWeaponController::OnRefreshList_Weapon. store x2 (list) -> g_wc_list.
    install_capture_hook(base, WC_ONREFRESH_RVA, 0xA9BD5FFEu, 0xF9000222u, &g_wc_list, "wc-handler");
    // FIX: force the window's OnAddListener (registers its 0x5A6 weapon-list listener) from OnEnable.
    install_force_onaddlistener_hook(base);
    // Keep watching OnRemoveListener: it must stay not-run for the single forced registration to persist.
    install_capture_hook(base, 0x454FF0CULL, 0xF81D0FFEu, 0xF9000220u, &g_wh_removed, "onremove");
}

// --- inventory diagnostic (read-only): why is the warehouse empty? ---------------------------------
// Static analysis kept being wrong, and the device cannot run Frida, so we read the live il2cpp objects
// straight from our own process (pointer reads only — no managed calls, no thread attach, EFAULT-safe) and
// log two counts to logcat so a normal capture answers it:
//   (A) OWNED map: NewUserDataPrefs singleton -> AvatarData -> systemWeapons Dictionary count. If 0, the
//       server's onConnectInitSuccessNew(datas) is NOT landing in the map (KBE/parse issue). If >0, the data
//       is there and the warehouse display is the problem.
//   (B) CATALOG: IWeaponIOAccess singleton -> warehouse weapon-list Dictionary count. If 0, InitWeaponDataList
//       built nothing (catalog problem); if ~615, the catalog is fine.
// Deref chains are taken verbatim from GetWeaponExtraData @0x33CD404 and GetWarehouseWeaponNameListWithType
// @0x347E2C4. il2cpp Dictionary<K,V>: count is an int a little past the header; we log a window of int32s so
// the exact field is unambiguous from the log. Static-field page bases (0x72f0000 / 0x72f3000) are il2cpp RVAs.
static void diag_dump_dict(const char *tag, uintptr_t dict) {
    uint32_t w[10]; for (int i = 0; i < 10; i++) w[i] = 0xFFFFFFFFu;
    for (int i = 0; i < 10; i++) read_word(dict + 0x10 + 4 * i, &w[i]); // header is 0x10; fields follow
    LOGI("DIAG %s dict=%p ints[0x10..0x38]= %u %u %u %u %u %u %u %u %u %u", tag, (void *)dict,
         w[0], w[1], w[2], w[3], w[4], w[5], w[6], w[7], w[8], w[9]);
}
static void *diag_thread(void *_unused) {
    (void)_unused;
    for (int i = 0; i < 600 && g_il2cpp_base == 0; i++) { dl_iterate_phdr(find_il2cpp_cb, 0); if (g_il2cpp_base) break; usleep(100 * 1000); }
    if (!g_il2cpp_base) return 0;
    int owned_logged = 0, cat_logged = 0;
    // Run long enough to catch a late inventory-open: ~40 ticks x 3s = ~2 min. owned/catalog are logged once
    // (guarded); the warehouse-ctrl probe (C) logs every tick so whenever the user opens the Weapon tab it is seen.
    for (int tick = 0; tick < 40; tick++) {
        sleep(3); // first read ~13 s in, then every 3 s — covers login, reaching home, and opening the inventory
        // (A) OWNED: slot(base+0x72f0858) -> SF -> *SF=prefs -> +0xb8 -> +0x30 = AvatarData -> +0x10 = systemWeapons
        uintptr_t sf = 0, prefs = 0, f = 0, avatar = 0, sysw = 0;
        if (!owned_logged && read_ptr(g_il2cpp_base + 0x72f0858, &sf) == 0 && sf &&
            read_ptr(sf, &prefs) == 0 && prefs &&
            read_ptr(prefs + 0xb8, &f) == 0 && f &&
            read_ptr(f + 0x30, &avatar) == 0) {
            if (!avatar) { LOGI("DIAG owned: AvatarData not set yet (tick %d)", tick); }
            else if (read_ptr(avatar + 0x10, &sysw) == 0 && sysw) {
                // AvatarData+0x10 = MapField<uint,WeaponExtraData> (NOT a raw Dictionary): its real
                // backing Dictionary is a POINTER at MapField+0x10 (confirmed: GetWeaponExtraData's
                // TryGetValue @0x4db00b4 does `ldr x0,[x0,#0x10]` before touching the dict). So the
                // count lives at (*(MapField+0x10))+0x20, not MapField+0x20. Dump both to be sure.
                diag_dump_dict("owned-mapfield", sysw);
                uintptr_t inner = 0;
                if (read_ptr(sysw + 0x10, &inner) == 0 && inner)
                    diag_dump_dict("owned-innerdict", inner);
                else
                    LOGI("DIAG owned: MapField inner dict null (MapField=%p)", (void *)sysw);
                owned_logged = 1;
            } else { LOGI("DIAG owned: systemWeapons MapField null (AvatarData=%p)", (void *)avatar); }
        } else if (!owned_logged && (tick % 5) == 0) { LOGI("DIAG owned: not ready (tick %d)", tick); }
        // (B) CATALOG: slot(base+0x72f37b0) -> SF2 -> *SF2=holder -> +0xb8 -> +0x18 = catalog dict
        uintptr_t sf2 = 0, holder = 0, g = 0, cat = 0;
        if (!cat_logged && read_ptr(g_il2cpp_base + 0x72f37b0, &sf2) == 0 && sf2 &&
            read_ptr(sf2, &holder) == 0 && holder &&
            read_ptr(holder + 0xb8, &g) == 0 && g &&
            read_ptr(g + 0x18, &cat) == 0 && cat) {
            diag_dump_dict("warehouse-catalog", cat);
            cat_logged = 1;
        } else if (!cat_logged && (tick % 5) == 0) { LOGI("DIAG catalog: not built yet (tick %d)", tick); }
        // (C) WAREHOUSE CTRL (captured by the entry hook on DisplayWeapons): is it called, with what args, and
        // does it build a non-empty list? ctrl+0x38 = List<WeaponDatas> (dispatched to the window); +0x68 =
        // isCollectionPage (bool); +0x6c = curWeaponType. Keeps logging every tick so a late inventory-open is
        // caught. list null -> DisplayWeapons threw before building / never ran; list count 0 vs N disambiguates.
        uintptr_t ctrl = g_wh_ctrl, list = 0; uint32_t isColl = 0xFFFFFFFF, wtype = 0xFFFFFFFF, lcount = 0xFFFFFFFF;
        if (ctrl) {
            read_word(ctrl + 0x68, &isColl); read_word(ctrl + 0x6c, &wtype);
            if (read_ptr(ctrl + 0x38, &list) == 0 && list) read_word(list + 0x18, &lcount);
            LOGI("DIAG wh-ctrl=%p isCollection=%u curType=%u list=%p listCount=%d (tick %d)",
                 (void *)ctrl, isColl, wtype, (void *)list, (int)lcount, tick);
        } else { LOGI("DIAG wh-ctrl: DisplayWeapons not called yet (tick %d)", tick); }
        // (D) DISPATCH reached? g_wh_disp_list set by the 0x3FE2FE4 hook = the 0x5A6 broadcast list. If entry
        // fired (ctrl set) but this stays null, DisplayWeapons returns before the broadcast (silent phase-2
        // throw on the All path) => fix is in DisplayWeapons. If this is set, the event IS raised but the
        // WarehouseWindow handler never rendered it (no throw seen) => the fault is event delivery / subscription.
        uintptr_t dl = g_wh_disp_list; uint32_t dcount = 0xFFFFFFFF;
        if (dl) { read_word(dl + 0x18, &dcount); LOGI("DIAG wh-dispatch list=%p count=%d (tick %d)", (void *)dl, (int)dcount, tick); }
        else { LOGI("DIAG wh-dispatch: 0x5A6 broadcast NOT reached yet (tick %d)", tick); }
        // (E) HANDLER invoked? g_wh_window set by the OnRefreshList_Weapon hook. set => the 0x5A6 listener fires
        // (fault inside the handler); null while dispatch set => broadcast found no listener (subscription bug).
        uintptr_t win = g_wh_window;
        if (win) LOGI("DIAG wh-handler=%p OnRefreshList_Weapon INVOKED (tick %d)", (void *)win, tick);
        else LOGI("DIAG wh-handler: OnRefreshList_Weapon NOT invoked yet (tick %d)", tick);
        // (F) subscription + alternate receiver
        LOGI("DIAG wh-subscribe=%p (OnAddListener %s) | wc-handler list=%p (%s) (tick %d)",
             (void *)g_wh_subscribed, g_wh_subscribed ? "RAN" : "not-run",
             (void *)g_wc_list, g_wc_list ? "INVOKED" : "not-invoked", tick);
        LOGI("DIAG wh-lifecycle: OnEnable %s (%p) | OnRemoveListener %s (%p) (tick %d)",
             g_wh_onenable ? "RAN" : "not-run", (void *)g_wh_onenable,
             g_wh_removed ? "RAN" : "not-run", (void *)g_wh_removed, tick);
    }
    LOGI("DIAG: done (owned_logged=%d cat_logged=%d)", owned_logged, cat_logged);
    return 0;
}

static void *gate_thread(void *_unused) {
    (void)_unused;
    for (int i = 0; i < 2000 && g_il2cpp_base == 0; i++) { // up to ~20 s
        dl_iterate_phdr(find_il2cpp_cb, 0);
        if (g_il2cpp_base) break;
        usleep(10 * 1000);
    }
    if (g_il2cpp_base == 0) { LOGE("gate: libil2cpp.so not found; sign-in/ff_late gate patches skipped"); return 0; }

    int bdone[N_GATE_PATCHES]; memset(bdone, 0, sizeof(bdone));
    int sdone[N_EARLY_STUBS]; memset(sdone, 0, sizeof(sdone));
    int wdone[N_EARLY_WORD_PATCHES]; memset(wdone, 0, sizeof(wdone));
#ifdef CNR_MINIMAL
    int left = N_GATE_PATCHES; // minimal: only the sign-in gate branch; no anti-cheat/ff_late stubs
#else
    int left = N_GATE_PATCHES + N_EARLY_STUBS + N_EARLY_WORD_PATCHES;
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
#endif
    (void)sdone; (void)wdone;
    return 0;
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
    install_capture_hooks(g_il2cpp_base); // probe: capture DisplayWeapons entry + dispatch (remove once resolved)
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
    pthread_create(&t, 0, diag_thread, 0); // read-only inventory diagnostic -> logcat (remove once resolved)
#endif
}
