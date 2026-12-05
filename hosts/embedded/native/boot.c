// libcnrboot.so — the in-APK loader + client-patch engine.
//
// The patcher adds this library to the arm64 split and injects a DT_NEEDED for it into an early-loaded
// library (libmain.so), so the dynamic linker brings it in at process start. Its ELF constructor runs on
// load and spawns two background threads:
//
//   1. the server thread: dlopen("libcnrsrv.so") and call cnr_start() — the NativeAOT in-APK server
//      (device-confirmed in docs/design/embedded-server.md, "Device run 1").
//   2. the patch thread: once libil2cpp.so is mapped (and HTProtect has decoded its code segment),
//      overwrite a small set of client methods, for offline single-player. Each target is a managed method
//      whose il2cpp-compiled body we replace in memory with a two-instruction stub that returns a constant
//      (false for an "IsHide…" gate, true for an "IsShow…" gate; a void method ignores the value and just
//      returns). Two groups:
//        - store visibility: the store shows every item, including hidden/unreleased ones. The game then
//          lists and lets the player buy everything; the embedded KBE server answers each buy with success
//          (see server/Services/Kbe), so the (effectively infinite) currency is spendable.
//        - heartbeat: KBEngine's client sendTick() closes the connection itself when no server heartbeat
//          callback (Client_onAppActiveTickCB) has been seen within the interval. That callback's wire id is
//          baked at runtime and not knowable statically, and the player cannot run a tool to read it, so
//          instead we stub sendTick() to return immediately: the client then never sends ticks and never
//          hits the self-close, so the baseapp connection stays up and the lobby finishes loading. Offline
//          this loses nothing — in the lobby updatePlayerToServer() is already a no-op (spaceID == 0), and
//          our server neither needs nor sends heartbeats.
//
// This is applied only to the player's own copy, offline, single-player — never shipped as a patched binary
// and never used against multiplayer (out of scope). See docs/research/06-integrity.md for the HTProtect CRC
// question this intersects: an in-memory code edit may be noticed by an integrity check; the device run
// (every patch is logged to logcat tag CNRBOOT) tells us whether it holds and which gates remain.
//
// The method RVAs are offsets into libil2cpp.so for THIS build (com.joydo.minestrikenew 18.6.0, arm64),
// recovered from the method map; they are not game code, only addresses. They must be re-derived for any
// other build. No game file, asset, or key lives here or anywhere in the repo.

#include <android/log.h>
#include <dlfcn.h>
#include <errno.h>
#include <pthread.h>
#include <unistd.h>
#include <stdint.h>
#include <string.h>
#include <sys/mman.h>
#include <link.h>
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

// ---- client patches ----------------------------------------------------------------------------
//
// The stub is two instructions: `movz w0, #ret_val; ret`.
//   ret_val 0 => the method returns false (for "IsHide…InStore" gates: nothing is hidden), and is also
//                what we use for a void method (the value is ignored; the point is the immediate `ret`).
//   ret_val 1 => the method returns true  (for "IsShow…InStore" gates: everything is on the shelf).
typedef struct { const char *name; uint64_t rva; int ret_val; } cnr_patch_t;

static const cnr_patch_t PATCHES[] = {
    // --- store visibility: show every item, including hidden/unreleased ones ---
    // Per-weapon store hide flag — the direct "hidden weapons" control. false => show every weapon.
    { "NewUserDataPrefs::IsHideWeaponInStore", 0x3401ADCULL, 0 },
    // Activity/event gating of what appears on the shelf. true => show event/limited items too.
    { "ActivityConfigManager::IsWeaponShowInStore",              0x30C1410ULL, 1 },
    { "ActivityConfigManager::IsItemShowInStore(str,Props,u32)", 0x30C1198ULL, 1 },
    { "ActivityConfigManager::IsItemShowInStore(str)",           0x30C1278ULL, 1 },

    // --- heartbeat: keep the baseapp connection up without the runtime-only onAppActiveTickCB id ---
    // KBEngineApp::sendTick() is void and self-closes the socket on heartbeat-callback timeout. Stub it to
    // `ret` so the client never sends ticks and never self-closes. See the header comment for why this is
    // used instead of the server answering the callback, and why it is lossless offline.
    { "KBEngineApp::sendTick (void)", 0x2DD69BCULL, 0 },
};
#define N_PATCHES ((int)(sizeof(PATCHES) / sizeof(PATCHES[0])))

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

static void *patch_thread(void *_unused) {
    (void)_unused;
    // Wait for libil2cpp.so to be mapped. HTProtect decodes the code segment around load; we additionally
    // settle before writing. The store opens many seconds into the lobby, so there is ample margin.
    for (int i = 0; i < 120 && g_il2cpp_base == 0; i++) {
        dl_iterate_phdr(find_il2cpp_cb, 0);
        if (g_il2cpp_base) break;
        usleep(500 * 1000); // 0.5s
    }
    if (g_il2cpp_base == 0) { LOGE("patch: libil2cpp.so not found; client patches skipped"); return 0; }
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
    LOGI("patch: applied %d/%d client patches", ok, N_PATCHES);
    return 0;
}

__attribute__((constructor))
static void cnr_boot_init(void) {
    LOGI("constructor; pid=%d spawning boot threads", getpid());
    pthread_t t;
    pthread_create(&t, 0, server_thread, 0);
    pthread_create(&t, 0, patch_thread, 0);
}
