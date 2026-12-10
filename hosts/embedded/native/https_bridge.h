// https_bridge.h — the C ABI of libcnrboot's HTTPS bridge (ABI version 1). Our own code.
//
// The embedded server (libcnrsrv.so, NativeAOT) cannot do HTTPS itself: .NET's SslStream on linux-bionic goes through
// the OpenSSL shim that aborts inside the game process. libcnrboot therefore offers a small, dumb HTTPS pipe that runs
// the request through Java's HttpsURLConnection (platform TLS, the system CA store) over JNI. It is used ONLY by the
// live read-only workshop gallery, and only as the inner sender of the server's SendGate (the managed gate stays the
// authority; this bridge adds defence in depth: method, scheme, header allow list, size caps, CR/LF).
//
// Hand-over (checker C1): libcnrboot never gets DllImport'ed. server_thread in boot.c, after dlopen("libcnrsrv.so")
// and before cnr_start, calls dlsym(h, "cnr_set_native_transport") and, if present, passes cnrboot_https_transport().
// An older libcnrsrv without that export simply has no live feature.
//
// The layouts below are frozen (checker C12): the managed side (hosts/embedded/Live/NativeTransport.cs) mirrors them
// and both sides test the sizes and offsets (arm64 / x86-64 LP64):
//   cnr_https_req : abi@0 size@4 method@8 url@16 hdr_names@24 hdr_values@32 hdr_count@40 body@48 body_len@56
//                   connect_ms@60 read_ms@64 max_resp@68, sizeof 72
//   cnr_https_resp: status@0 error@4 body@8 body_len@16 content_type@20 content_encoding@116 location@148, sizeof 408
//   cnr_native_transport_v1: abi@0 size@4 https_request@8 https_free@16 https_state@24, sizeof 32
#ifndef CNR_HTTPS_BRIDGE_H
#define CNR_HTTPS_BRIDGE_H

#include <stddef.h>
#include <stdint.h>

#define CNR_HTTPS_ABI 1

typedef struct {
    uint32_t abi, size;                   // CNR_HTTPS_ABI, sizeof(cnr_https_req)
    const char *method;                   // "GET" | "POST" only
    const char *url;                      // absolute https:// URL, no CR/LF/space/control, <= 2048 bytes
    const char *const *hdr_names;         // only User-Agent, X-Unity-Version, Content-Type (POST only), case-exact
    const char *const *hdr_values;        // printable ASCII, no CR/LF, <= 256 bytes
    uint32_t hdr_count;                   // <= 4 (Accept-Encoding: identity is always added by the bridge)
    const uint8_t *body; uint32_t body_len; // POST only, <= 64 KiB
    uint32_t connect_ms, read_ms;         // clamped to [500, 20000]
    uint32_t max_resp;                    // 1..32 MiB (larger values are clamped to 32 MiB; 0 is refused)
} cnr_https_req;

typedef struct {
    int32_t status;                       // HTTP status, 0 if none
    int32_t error;                        // 0 or a negative CNR_HTTPS_E_*
    uint8_t *body; uint32_t body_len;     // malloc'd by libcnrboot; release with https_free (NULL/0 on error)
    char content_type[96], content_encoding[32], location[256]; // NUL-terminated, truncated, printable ASCII only
} cnr_https_resp;

enum {
    CNR_HTTPS_OK = 0,
    CNR_HTTPS_E_UNAVAILABLE = -1,         // no JavaVM / class setup failed / a CookieHandler is installed
    CNR_HTTPS_E_ARGS = -2,                // the request broke a bridge rule (nothing was sent)
    CNR_HTTPS_E_BUSY = -3,                // already CNR_HTTPS_MAX_INFLIGHT requests in flight
    CNR_HTTPS_E_CONNECT = -4,             // UnknownHost / Connect / NoRouteToHost
    CNR_HTTPS_E_TLS = -5,                 // SSLException and subclasses
    CNR_HTTPS_E_TIMEOUT = -6,             // SocketTimeoutException
    CNR_HTTPS_E_IO = -7,                  // any other IOException (incl. UnknownServiceException: cleartext refused)
    CNR_HTTPS_E_TOO_LARGE = -8,           // declared or read length over max_resp
    CNR_HTTPS_E_JAVA = -9,                // anything else thrown, or an unexpected Java answer
    CNR_HTTPS_E_DISABLED = -10,           // the kill-switch marker <files>/cnr_no_live_workshop exists
};

typedef struct {
    uint32_t abi, size;                   // CNR_HTTPS_ABI, sizeof(cnr_native_transport_v1)
    int32_t (*https_request)(const cnr_https_req *, cnr_https_resp *); // blocking; thread-safe
    void (*https_free)(cnr_https_resp *);                              // idempotent; NULLs body
    int32_t (*https_state)(void);         // 1 ready, 0 not tried yet, -1 unavailable
} cnr_native_transport_v1;

// Exported by libcnrboot (default visibility; checked with llvm-objdump -T in build-boot.sh).
int32_t cnrboot_https_request(const cnr_https_req *req, cnr_https_resp *resp);
void cnrboot_https_free(cnr_https_resp *resp);
int32_t cnrboot_https_state(void);

// Internal to libcnrboot (boot.c): set the files dir (marker path) once, and get the static table to hand over.
void cnrboot_https_init(const char *files_dir);
const cnr_native_transport_v1 *cnrboot_https_transport(void);

#endif
