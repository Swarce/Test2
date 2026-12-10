// https_pure.h — the platform-free part of libcnrboot's HTTPS bridge (design DESIGN_ugc_official §L.2, checker LC.2).
//
// Everything here is plain C with no JNI, no Android header and no I/O, so build-boot.sh compiles and runs it on the
// build host (https_selftest.c) before the arm64 library is built:
//   * request validation: ABI/size, method, URL (https only; the one loopback exception), header allow list,
//     printable values, body rules, timeout clamps, response cap;
//   * the cap-checked response buffer;
//   * the Java exception class -> error code table (first match wins; subclasses listed before their parents);
//   * the in-flight bound (a counting semaphore that never waits: the 5th concurrent request gets E_BUSY);
//   * the kill-switch marker paths;
//   * the request driver over an abstract cnr_http_ops table. https_bridge.c supplies the JNI implementation
//     (HttpsURLConnection); the self-test supplies a scripted fake. The driver never follows a redirect, never reads
//     more than cap + 1 bytes and always pairs begin/end and open/finish.
// Our own code; no game data.
#ifndef CNR_HTTPS_PURE_H
#define CNR_HTTPS_PURE_H

#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "https_bridge.h"

#define CNR_HTTPS_MAX_URL 2048u
#define CNR_HTTPS_MAX_HDR_VALUE 256u
#define CNR_HTTPS_MAX_HDRS 4u
#define CNR_HTTPS_MAX_BODY (64u * 1024u)
#define CNR_HTTPS_MIN_TIMEOUT_MS 500u
#define CNR_HTTPS_MAX_TIMEOUT_MS 20000u
#define CNR_HTTPS_MAX_RESP (32u * 1024u * 1024u)
#define CNR_HTTPS_CHUNK (64u * 1024u)
#define CNR_HTTPS_MAX_INFLIGHT 4
#define CNR_HTTPS_ECHO_PATH "/cnr/bridge-echo"
#define CNR_HTTPS_MARKER_NAME "cnr_no_live_workshop"

enum { CNR_URL_REFUSED = 0, CNR_URL_HTTPS = 1, CNR_URL_LOOPBACK_ECHO = 2 };

static inline uint32_t cnr_https_clamp_ms(uint32_t ms) {
    return ms < CNR_HTTPS_MIN_TIMEOUT_MS ? CNR_HTTPS_MIN_TIMEOUT_MS
         : ms > CNR_HTTPS_MAX_TIMEOUT_MS ? CNR_HTTPS_MAX_TIMEOUT_MS : ms;
}

// A port: 1..65535, decimal, no sign, no leading zero. Returns the number of characters consumed, 0 if invalid.
static inline size_t cnr_https_port(const char *s, size_t max) {
    size_t n = 0; uint32_t v = 0;
    while (n < max && n < 6 && s[n] >= '0' && s[n] <= '9') { v = v * 10u + (uint32_t)(s[n] - '0'); n++; }
    if (n == 0 || n > 5 || s[0] == '0' || v < 1 || v > 65535) return 0;
    return n;
}

// URL rules. https://host[:port]/path with host = lower-case LDH labels / dotted digits (the managed gate has already
// normalised it), no user info, no fragment, nothing outside 0x21..0x7E. The ONLY plain-http URL accepted is the
// loopback self-check http://127.0.0.1:<port>/cnr/bridge-echo (checker C2: on the device it is expected to fail with
// UnknownServiceException, which proves the JNI path without any network).
static inline int cnr_https_url_kind(const char *url) {
    if (!url) return CNR_URL_REFUSED;
    size_t len = strnlen(url, CNR_HTTPS_MAX_URL + 1);
    if (len == 0 || len > CNR_HTTPS_MAX_URL) return CNR_URL_REFUSED;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)url[i];
        if (c < 0x21 || c > 0x7E || c == '#' || c == '\\') return CNR_URL_REFUSED;
    }
    static const char echo_pfx[] = "http://127.0.0.1:";
    if (strncmp(url, echo_pfx, sizeof echo_pfx - 1) == 0) {
        const char *p = url + sizeof echo_pfx - 1;
        size_t pn = cnr_https_port(p, len - (sizeof echo_pfx - 1));
        if (pn == 0) return CNR_URL_REFUSED;
        return strcmp(p + pn, CNR_HTTPS_ECHO_PATH) == 0 ? CNR_URL_LOOPBACK_ECHO : CNR_URL_REFUSED;
    }
    static const char pfx[] = "https://";
    if (strncmp(url, pfx, sizeof pfx - 1) != 0) return CNR_URL_REFUSED;
    const char *h = url + sizeof pfx - 1;
    size_t hn = 0;
    while (h[hn] && h[hn] != ':' && h[hn] != '/') {
        char c = h[hn];
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.')) return CNR_URL_REFUSED;
        hn++;
    }
    if (hn == 0 || h[0] == '.' || h[0] == '-' || h[hn - 1] == '.' || h[hn - 1] == '-') return CNR_URL_REFUSED;
    for (size_t i = 1; i < hn; i++) if (h[i] == '.' && h[i - 1] == '.') return CNR_URL_REFUSED;
    const char *rest = h + hn;
    if (*rest == ':') {
        size_t pn = cnr_https_port(rest + 1, strlen(rest + 1));
        if (pn == 0) return CNR_URL_REFUSED;
        rest += 1 + pn;
    }
    if (*rest != '/') return CNR_URL_REFUSED;
    return CNR_URL_HTTPS;
}

static inline int cnr_https_printable(const char *s, size_t max, size_t *out_len) {
    if (!s) return 0;
    size_t n = strnlen(s, max + 1);
    if (n == 0 || n > max) return 0;
    for (size_t i = 0; i < n; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20 || c > 0x7E) return 0; // also refuses CR, LF, TAB and every non-ASCII byte
    }
    if (out_len) *out_len = n;
    return 1;
}

static const char *const CNR_HTTPS_ALLOWED_HEADERS[] = { "User-Agent", "X-Unity-Version", "Content-Type" };
#define CNR_HTTPS_N_ALLOWED ((int)(sizeof CNR_HTTPS_ALLOWED_HEADERS / sizeof CNR_HTTPS_ALLOWED_HEADERS[0]))

// The validated, clamped view of a request the driver works from.
typedef struct {
    int kind;                 // CNR_URL_HTTPS or CNR_URL_LOOPBACK_ECHO
    int post;
    const cnr_https_req *req;
    uint32_t connect_ms, read_ms, max_resp;
} cnr_https_view;

// All bridge rules on one request. 0 = valid (view filled), else CNR_HTTPS_E_ARGS. Nothing is sent for an invalid one.
static inline int32_t cnr_https_check(const cnr_https_req *r, cnr_https_view *v) {
    if (!r || !v) return CNR_HTTPS_E_ARGS;
    if (r->abi != CNR_HTTPS_ABI || r->size < (uint32_t)sizeof(cnr_https_req)) return CNR_HTTPS_E_ARGS;
    if (!r->method) return CNR_HTTPS_E_ARGS;
    int post;
    if (strcmp(r->method, "GET") == 0) post = 0;
    else if (strcmp(r->method, "POST") == 0) post = 1;
    else return CNR_HTTPS_E_ARGS;
    int kind = cnr_https_url_kind(r->url);
    if (kind == CNR_URL_REFUSED) return CNR_HTTPS_E_ARGS;
    if (kind == CNR_URL_LOOPBACK_ECHO && post) return CNR_HTTPS_E_ARGS;
    if (r->hdr_count > CNR_HTTPS_MAX_HDRS) return CNR_HTTPS_E_ARGS;
    if (r->hdr_count > 0 && (!r->hdr_names || !r->hdr_values)) return CNR_HTTPS_E_ARGS;
    int seen[CNR_HTTPS_N_ALLOWED] = { 0 };
    for (uint32_t i = 0; i < r->hdr_count; i++) {
        const char *n = r->hdr_names[i];
        if (!n) return CNR_HTTPS_E_ARGS;
        int which = -1;
        for (int k = 0; k < CNR_HTTPS_N_ALLOWED; k++) if (strcmp(n, CNR_HTTPS_ALLOWED_HEADERS[k]) == 0) which = k;
        if (which < 0 || seen[which]) return CNR_HTTPS_E_ARGS;     // not allowed (case-exact), or a duplicate
        if (which == 2 && !post) return CNR_HTTPS_E_ARGS;          // Content-Type only on POST
        seen[which] = 1;
        if (!cnr_https_printable(r->hdr_values[i], CNR_HTTPS_MAX_HDR_VALUE, 0)) return CNR_HTTPS_E_ARGS;
    }
    if (!post && (r->body || r->body_len)) return CNR_HTTPS_E_ARGS;
    if (post && (r->body_len > CNR_HTTPS_MAX_BODY || (r->body_len > 0 && !r->body))) return CNR_HTTPS_E_ARGS;
    if (r->max_resp == 0) return CNR_HTTPS_E_ARGS;
    v->kind = kind;
    v->post = post;
    v->req = r;
    v->connect_ms = cnr_https_clamp_ms(r->connect_ms);
    v->read_ms = cnr_https_clamp_ms(r->read_ms);
    v->max_resp = r->max_resp > CNR_HTTPS_MAX_RESP ? CNR_HTTPS_MAX_RESP : r->max_resp;
    return CNR_HTTPS_OK;
}

// Copy a response header value: printable ASCII only (anything else becomes '?'), truncated, always NUL-terminated.
static inline void cnr_https_copy_header(char *dst, size_t cap, const char *src) {
    if (!dst || cap == 0) return;
    size_t i = 0;
    if (src) for (; src[i] && i + 1 < cap; i++) {
        unsigned char c = (unsigned char)src[i];
        dst[i] = (c >= 0x20 && c <= 0x7E) ? (char)c : '?';
    }
    dst[i] = 0;
}

// ---- the cap-checked response buffer ------------------------------------------------------------
typedef struct { uint8_t *p; uint32_t len, alloc; } cnr_https_buf;

// Append n bytes; the total may never exceed limit (<= CNR_HTTPS_MAX_RESP). E_TOO_LARGE past the limit; E_IO when
// memory runs out. Growth doubles from 64 KiB and is clamped to limit, so it cannot overflow.
static inline int32_t cnr_https_buf_append(cnr_https_buf *b, const uint8_t *data, uint32_t n, uint32_t limit) {
    if (n == 0) return CNR_HTTPS_OK;
    if (limit > CNR_HTTPS_MAX_RESP) limit = CNR_HTTPS_MAX_RESP;
    if (n > limit || b->len > limit - n) return CNR_HTTPS_E_TOO_LARGE;
    uint32_t need = b->len + n;
    if (need > b->alloc) {
        uint32_t a = b->alloc ? b->alloc : CNR_HTTPS_CHUNK;
        while (a < need) a = (a > limit / 2) ? limit : a * 2;
        if (a > limit) a = limit;
        if (a < need) a = need;
        uint8_t *np = (uint8_t *)realloc(b->p, a);
        if (!np) return CNR_HTTPS_E_IO;
        b->p = np; b->alloc = a;
    }
    memcpy(b->p + b->len, data, n);
    b->len = need;
    return CNR_HTTPS_OK;
}

static inline void cnr_https_buf_free(cnr_https_buf *b) { free(b->p); b->p = 0; b->len = b->alloc = 0; }

// ---- Java exception class -> error code (design §L.2.5) --------------------------------------
// Ordered: the first class the thrown object is an instance of decides. Subclasses come before their parents
// (SocketTimeoutException and SSLException and the connect family are all IOExceptions).
typedef struct { const char *jni_class; int32_t code; } cnr_https_exc_map;
static const cnr_https_exc_map CNR_HTTPS_EXC_MAP[] = {
    { "java/net/SocketTimeoutException", CNR_HTTPS_E_TIMEOUT },
    { "javax/net/ssl/SSLException", CNR_HTTPS_E_TLS },
    { "java/net/UnknownHostException", CNR_HTTPS_E_CONNECT },
    { "java/net/ConnectException", CNR_HTTPS_E_CONNECT },
    { "java/net/NoRouteToHostException", CNR_HTTPS_E_CONNECT },
    { "java/io/IOException", CNR_HTTPS_E_IO },
};
#define CNR_HTTPS_N_EXC ((int)(sizeof CNR_HTTPS_EXC_MAP / sizeof CNR_HTTPS_EXC_MAP[0]))

// is_instance(ctx, i) answers "is the thrown object an instance of CNR_HTTPS_EXC_MAP[i].jni_class?".
static inline int32_t cnr_https_map_exception(int (*is_instance)(void *ctx, int idx), void *ctx) {
    for (int i = 0; i < CNR_HTTPS_N_EXC; i++) if (is_instance(ctx, i)) return CNR_HTTPS_EXC_MAP[i].code;
    return CNR_HTTPS_E_JAVA; // SecurityException, OutOfMemoryError, RuntimeException, ...
}

// ---- in-flight bound (never waits) ------------------------------------------------------------
static inline int cnr_https_inflight_acquire(int *counter, int max) {
    int cur = __atomic_load_n(counter, __ATOMIC_SEQ_CST);
    while (cur < max)
        if (__atomic_compare_exchange_n(counter, &cur, cur + 1, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) return 1;
    return 0;
}
static inline void cnr_https_inflight_release(int *counter) { __atomic_fetch_sub(counter, 1, __ATOMIC_SEQ_CST); }

// ---- kill-switch marker paths (design §L.3.8) -------------------------------------------------
// internal: <files>/cnr_no_live_workshop. external (a folder some file managers reach): for a files dir of the form
// /data/data/<pkg>/files or /data/user/<n>/<pkg>/files, /storage/emulated/0/Android/data/<pkg>/files/<marker>;
// otherwise "" (no external marker). Returns 0 if the internal path did not fit (the caller then refuses everything).
static inline int cnr_https_marker_paths(const char *files_dir, char *internal, size_t icap, char *external, size_t ecap) {
    if (!files_dir || !*files_dir || !internal || !external || icap == 0 || ecap == 0) return 0;
    internal[0] = 0; external[0] = 0;
    size_t fl = strlen(files_dir);
    while (fl > 1 && files_dir[fl - 1] == '/') fl--;
    size_t ml = sizeof CNR_HTTPS_MARKER_NAME - 1;
    if (fl + 1 + ml + 1 > icap) return 0;
    memcpy(internal, files_dir, fl); internal[fl] = '/'; memcpy(internal + fl + 1, CNR_HTTPS_MARKER_NAME, ml + 1);
    // the package: the path component before the trailing "/files"
    static const char tail[] = "/files";
    if (fl < sizeof tail || memcmp(files_dir + fl - (sizeof tail - 1), tail, sizeof tail - 1) != 0) return 1;
    size_t end = fl - (sizeof tail - 1), start = end;
    while (start > 0 && files_dir[start - 1] != '/') start--;
    size_t pl = end - start;
    if (pl == 0 || pl > 200 || !memchr(files_dir + start, '.', pl)) return 1;
    char c0 = files_dir[start];
    if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= 'A' && c0 <= 'Z'))) return 1;   // a Java package starts with a letter
    for (size_t i = start; i < end; i++) {
        char c = files_dir[i];
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_')) return 1;
    }
    static const char ext_pfx[] = "/storage/emulated/0/Android/data/";
    size_t need = (sizeof ext_pfx - 1) + pl + (sizeof tail - 1) + 1 + ml + 1;
    if (need > ecap) return 1;
    char *o = external;
    memcpy(o, ext_pfx, sizeof ext_pfx - 1); o += sizeof ext_pfx - 1;
    memcpy(o, files_dir + start, pl); o += pl;
    memcpy(o, tail, sizeof tail - 1); o += sizeof tail - 1;
    *o++ = '/';
    memcpy(o, CNR_HTTPS_MARKER_NAME, ml + 1);
    return 1;
}

// ---- the request driver -----------------------------------------------------------------------
// One connection per ctx. Every function returns 0 or a negative CNR_HTTPS_E_* (the JNI version maps a thrown
// exception with cnr_https_map_exception and clears it before returning).
typedef struct {
    int (*marker_exists)(void *ctx);                    // 1 if a kill-switch marker exists
    int32_t (*begin)(void *ctx);                        // bridge ready? attach + local frame. E_UNAVAILABLE if not
    void (*end)(void *ctx);                             // pop the frame, detach (only after begin returned 0)
    int32_t (*open)(void *ctx, const char *url, int loopback); // new URL(url).openConnection(), type-checked
    int32_t (*configure)(void *ctx, const char *method, uint32_t connect_ms, uint32_t read_ms);
    int32_t (*set_header)(void *ctx, const char *name, const char *value);
    void (*debug_dump)(void *ctx);                      // loopback echo only: log the request properties (may be NULL)
    int32_t (*write_body)(void *ctx, const uint8_t *body, uint32_t len); // POST: fixed-length streaming, write, close
    int32_t (*response)(void *ctx, int32_t *status, int64_t *declared_len); // getResponseCode, getContentLengthLong
    int32_t (*header)(void *ctx, const char *name, char *out, size_t cap); // absent -> ""
    int32_t (*open_body)(void *ctx, int error_stream, int *has_body);      // getInputStream / getErrorStream (may be null)
    int32_t (*read)(void *ctx, uint8_t *buf, uint32_t want, int32_t *got);  // got = -1 at end of stream
    void (*finish)(void *ctx, int ok);                  // ok: close the input stream; else disconnect. Once per open
} cnr_http_ops;

static inline int32_t cnr_https_exchange(const cnr_http_ops *ops, void *ctx, const cnr_https_view *v, cnr_https_resp *resp) {
    const cnr_https_req *r = v->req;
    int32_t rc = ops->open(ctx, r->url, v->kind == CNR_URL_LOOPBACK_ECHO);
    if (rc) return rc;
    cnr_https_buf buf = { 0, 0, 0 };
    int32_t status = 0; int64_t declared = -1; int has_body = 0;
    if ((rc = ops->configure(ctx, v->post ? "POST" : "GET", v->connect_ms, v->read_ms))) goto fail;
    for (uint32_t i = 0; i < r->hdr_count; i++)
        if ((rc = ops->set_header(ctx, r->hdr_names[i], r->hdr_values[i]))) goto fail;
    // Always last, always the same: Data must arrive exactly as stored (gzip stays gzip; Android's HttpURLConnection
    // would otherwise ask for gzip and silently gunzip).
    if ((rc = ops->set_header(ctx, "Accept-Encoding", "identity"))) goto fail;
    if (v->kind == CNR_URL_LOOPBACK_ECHO && ops->debug_dump) ops->debug_dump(ctx);
    if (v->post && (rc = ops->write_body(ctx, r->body, r->body_len))) goto fail;
    if ((rc = ops->response(ctx, &status, &declared))) goto fail;
    resp->status = status;
    if ((rc = ops->header(ctx, "Content-Type", resp->content_type, sizeof resp->content_type))) goto fail;
    if ((rc = ops->header(ctx, "Content-Encoding", resp->content_encoding, sizeof resp->content_encoding))) goto fail;
    if ((rc = ops->header(ctx, "Location", resp->location, sizeof resp->location))) goto fail;
    if (declared > (int64_t)v->max_resp) { rc = CNR_HTTPS_E_TOO_LARGE; goto fail; } // refused without reading
    if ((rc = ops->open_body(ctx, status >= 400, &has_body))) goto fail;
    if (has_body) {
        uint8_t *chunk = (uint8_t *)malloc(CNR_HTTPS_CHUNK);
        if (!chunk) { rc = CNR_HTTPS_E_IO; goto fail; }
        int zero_reads = 0;
        for (;;) {
            uint32_t room = v->max_resp + 1u - buf.len;             // never ask for more than cap + 1 in total
            uint32_t want = room < CNR_HTTPS_CHUNK ? room : CNR_HTTPS_CHUNK;
            int32_t got = 0;
            if ((rc = ops->read(ctx, chunk, want, &got))) break;
            if (got < 0) break;                                     // end of stream
            if ((uint32_t)got > want) { rc = CNR_HTTPS_E_JAVA; break; }
            if (got == 0) { if (++zero_reads > 1000) { rc = CNR_HTTPS_E_IO; break; } continue; }
            if ((rc = cnr_https_buf_append(&buf, chunk, (uint32_t)got, v->max_resp))) break; // cap + 1 -> E_TOO_LARGE
        }
        free(chunk);
        if (rc) goto fail;
    }
    ops->finish(ctx, 1);
    resp->body = buf.p;
    resp->body_len = buf.len;
    return CNR_HTTPS_OK;
fail:
    cnr_https_buf_free(&buf);
    ops->finish(ctx, 0);
    return rc;
}

// The whole request: validate, marker, in-flight bound, begin, exchange, end. resp is always fully written (zeroed
// first); on any error body is NULL and error carries the code. The return value equals resp->error.
static inline int32_t cnr_https_drive(const cnr_http_ops *ops, void *ctx, int *inflight, const cnr_https_req *req, cnr_https_resp *resp) {
    if (!resp) return CNR_HTTPS_E_ARGS;
    memset(resp, 0, sizeof *resp);
    cnr_https_view v;
    int32_t rc = cnr_https_check(req, &v);
    if (rc == CNR_HTTPS_OK && ops->marker_exists(ctx)) rc = CNR_HTTPS_E_DISABLED;
    if (rc == CNR_HTTPS_OK) {
        if (!cnr_https_inflight_acquire(inflight, CNR_HTTPS_MAX_INFLIGHT)) rc = CNR_HTTPS_E_BUSY;
        else {
            rc = ops->begin(ctx);
            if (rc == CNR_HTTPS_OK) {
                rc = cnr_https_exchange(ops, ctx, &v, resp);
                ops->end(ctx);
            }
            cnr_https_inflight_release(inflight);
        }
    }
    if (rc != CNR_HTTPS_OK) {
        free(resp->body);
        resp->body = 0; resp->body_len = 0;
        resp->error = rc;
    }
    return rc;
}

static inline const char *cnr_https_error_name(int32_t e) {
    switch (e) {
    case CNR_HTTPS_OK: return "OK";
    case CNR_HTTPS_E_UNAVAILABLE: return "E_UNAVAILABLE";
    case CNR_HTTPS_E_ARGS: return "E_ARGS";
    case CNR_HTTPS_E_BUSY: return "E_BUSY";
    case CNR_HTTPS_E_CONNECT: return "E_CONNECT";
    case CNR_HTTPS_E_TLS: return "E_TLS";
    case CNR_HTTPS_E_TIMEOUT: return "E_TIMEOUT";
    case CNR_HTTPS_E_IO: return "E_IO";
    case CNR_HTTPS_E_TOO_LARGE: return "E_TOO_LARGE";
    case CNR_HTTPS_E_JAVA: return "E_JAVA";
    case CNR_HTTPS_E_DISABLED: return "E_DISABLED";
    default: return "E_?";
    }
}

#endif
