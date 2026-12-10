// Host self-test of https_pure.h (design DESIGN_ugc_official §L.5(b)): every bridge rule, the cap-checked buffer, the
// exception table, the in-flight bound, the marker paths, and the request driver over a scripted FAKE transport (no
// JNI, no network, no socket). Run by build-boot.sh on the build host; the build fails if any check fails.
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "https_pure.h"

static int g_bad, g_checks;
#define CHECK(cond, ...) do { g_checks++; if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

#define UA "UnityPlayer/2022.3.62f2c1 (UnityWebRequest/1.0, libcurl/8.5.0-DEV)"
static const char *const NAMES_GET[] = { "User-Agent", "X-Unity-Version" };
static const char *const VALUES_GET[] = { UA, "2022.3.62f2c1" };
static const char *const NAMES_POST[] = { "User-Agent", "X-Unity-Version", "Content-Type" };
static const char *const VALUES_POST[] = { UA, "2022.3.62f2c1", "application/x-www-form-urlencoded" };
static const uint8_t BODY[] = { 0x08, 0x01, 0x12, 0x0a, 'G', 'O', 'O', 'G', 'L', 'E', 'P', 'L', 'A', 'Y' };

static cnr_https_req get_req(const char *url) {
    cnr_https_req r;
    memset(&r, 0, sizeof r);
    r.abi = CNR_HTTPS_ABI; r.size = sizeof r; r.method = "GET"; r.url = url;
    r.hdr_names = NAMES_GET; r.hdr_values = VALUES_GET; r.hdr_count = 2;
    r.connect_ms = 4000; r.read_ms = 6000; r.max_resp = 1 << 20;
    return r;
}

static cnr_https_req post_req(void) {
    cnr_https_req r = get_req("https://cnrfps-ga.jdgames.us:15030/router/ServerCheck");
    r.method = "POST"; r.hdr_names = NAMES_POST; r.hdr_values = VALUES_POST; r.hdr_count = 3;
    r.body = BODY; r.body_len = sizeof BODY;
    return r;
}

static int check_ok(const cnr_https_req *r) { cnr_https_view v; return cnr_https_check(r, &v); }

// ------------------------------------------------------------------ pure rules
static void test_layout(void) {
    CHECK(sizeof(cnr_https_req) == 72, "sizeof req %zu", sizeof(cnr_https_req));
    CHECK(offsetof(cnr_https_req, method) == 8 && offsetof(cnr_https_req, url) == 16 && offsetof(cnr_https_req, hdr_names) == 24
          && offsetof(cnr_https_req, hdr_values) == 32 && offsetof(cnr_https_req, hdr_count) == 40 && offsetof(cnr_https_req, body) == 48
          && offsetof(cnr_https_req, body_len) == 56 && offsetof(cnr_https_req, connect_ms) == 60 && offsetof(cnr_https_req, read_ms) == 64
          && offsetof(cnr_https_req, max_resp) == 68, "req offsets");
    CHECK(sizeof(cnr_https_resp) == 408, "sizeof resp %zu", sizeof(cnr_https_resp));
    CHECK(offsetof(cnr_https_resp, error) == 4 && offsetof(cnr_https_resp, body) == 8 && offsetof(cnr_https_resp, body_len) == 16
          && offsetof(cnr_https_resp, content_type) == 20 && offsetof(cnr_https_resp, content_encoding) == 116
          && offsetof(cnr_https_resp, location) == 148, "resp offsets");
    CHECK(sizeof(cnr_native_transport_v1) == 32 && offsetof(cnr_native_transport_v1, https_request) == 8
          && offsetof(cnr_native_transport_v1, https_free) == 16 && offsetof(cnr_native_transport_v1, https_state) == 24, "table layout");
}

static void test_urls(void) {
    static const char *ok[] = {
        "https://cnrfps-ga.jdgames.us:15030/router/ServerCheck",
        "https://cnrfps.jdgames.us:15443/api/ugc/GetShareFileRank",
        "https://cnrfps.s3.us-west-2.amazonaws.com/ugcnew/ugc/Share/Preview/UserFileWeapon/123",
        "https://35.167.27.119/x",
        "https://a.b/",
    };
    for (size_t i = 0; i < sizeof ok / sizeof ok[0]; i++) CHECK(cnr_https_url_kind(ok[i]) == CNR_URL_HTTPS, "url ok %s", ok[i]);
    static const char *bad[] = {
        "", "http://cnrfps.jdgames.us/x", "HTTPS://a.b/x", "https://A.b/x", "https://a.b", "https://a.b:0/x",
        "https://a.b:65536/x", "https://a.b:015/x", "https://a.b:/x", "https://user@a.b/x", "https://a.b/x y",
        "https://a.b/x\r\nHost: evil", "https://a.b/x\n", "https://a.b/x#frag", "https://a.b\\x/", "https:///x",
        "https://.a.b/x", "https://a..b/x", "https://a.b-/x", "ftp://a.b/x", "https://a.b/\x01", "https://a.b/\xc3\xa9",
        "file:///etc/passwd", "https://[::1]/x",
        "http://127.0.0.1:15030/cnr/bridge-echo2", "http://127.0.0.1:15030/cnr/bridge-echo?x", "http://127.0.0.1/cnr/bridge-echo",
        "http://127.0.0.2:15030/cnr/bridge-echo", "http://localhost:15030/cnr/bridge-echo", "http://127.0.0.1:0/cnr/bridge-echo",
        "http://127.0.0.1:15030/api/ugc/GetShareFileRank",
    };
    for (size_t i = 0; i < sizeof bad / sizeof bad[0]; i++) CHECK(cnr_https_url_kind(bad[i]) == CNR_URL_REFUSED, "url bad #%zu", i);
    CHECK(cnr_https_url_kind(0) == CNR_URL_REFUSED, "null url");
    CHECK(cnr_https_url_kind("http://127.0.0.1:15030/cnr/bridge-echo") == CNR_URL_LOOPBACK_ECHO, "loopback echo");
    char longu[2100];
    strcpy(longu, "https://a.b/");
    memset(longu + 12, 'x', 2048 - 12); longu[2048] = 0;
    CHECK(cnr_https_url_kind(longu) == CNR_URL_HTTPS, "2048 bytes ok");
    longu[2048] = 'x'; longu[2049] = 0;
    CHECK(cnr_https_url_kind(longu) == CNR_URL_REFUSED, "2049 bytes refused");
}

static void test_request_rules(void) {
    cnr_https_req r = get_req("https://a.b/x");
    CHECK(check_ok(&r) == 0, "valid GET");
    cnr_https_req p = post_req();
    CHECK(check_ok(&p) == 0, "valid POST");
    CHECK(cnr_https_check(0, 0) == CNR_HTTPS_E_ARGS, "null");
    r.abi = 2; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "abi 2"); r.abi = 1;
    r.size = sizeof r - 1; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "short size"); r.size = sizeof r + 8;
    CHECK(check_ok(&r) == 0, "larger size accepted (forward compatible)"); r.size = sizeof r;
    static const char *methods[] = { "PUT", "DELETE", "get", "HEAD", "PATCH", "OPTIONS", "GET ", "" };
    for (size_t i = 0; i < sizeof methods / sizeof methods[0]; i++) { r.method = methods[i]; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "method %s", methods[i]); }
    r.method = 0; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "null method"); r.method = "GET";
    // headers: allow list, case-exact, no duplicates, Content-Type only on POST, values printable, <= 256
    const char *n1[] = { "user-agent" }; const char *v1[] = { UA };
    r.hdr_names = n1; r.hdr_values = v1; r.hdr_count = 1; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "lower-case name");
    const char *n2[] = { "Cookie" }; r.hdr_names = n2; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "Cookie");
    const char *n3[] = { "Accept-Encoding" }; const char *v3[] = { "gzip" }; r.hdr_names = n3; r.hdr_values = v3;
    CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "Accept-Encoding is the bridge's own");
    const char *n4[] = { "Authorization" }; r.hdr_names = n4; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "Authorization");
    const char *n5[] = { "User-Agent", "User-Agent" }; const char *v5[] = { UA, UA };
    r.hdr_names = n5; r.hdr_values = v5; r.hdr_count = 2; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "duplicate");
    const char *n6[] = { "Content-Type" }; const char *v6[] = { "application/x-www-form-urlencoded" };
    r.hdr_names = n6; r.hdr_values = v6; r.hdr_count = 1; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "Content-Type on GET");
    const char *v7[] = { UA "\r\nX-Evil: 1" }; r.hdr_names = n1 + 0; n1[0] = "User-Agent"; r.hdr_values = v7;
    CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "CR/LF in a value");
    const char *v8[] = { "a\tb" }; r.hdr_values = v8; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "TAB in a value");
    const char *v9[] = { "" }; r.hdr_values = v9; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "empty value");
    const char *v10[] = { "\xc3\xa9" }; r.hdr_values = v10; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "non-ASCII value");
    char big[300]; memset(big, 'a', 256); big[256] = 0; const char *v11[] = { big }; r.hdr_values = v11;
    CHECK(check_ok(&r) == 0, "256-byte value ok");
    big[256] = 'a'; big[257] = 0; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "257-byte value");
    const char *v12[] = { 0 }; r.hdr_values = v12; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "null value");
    r.hdr_count = 5; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "5 headers");
    r.hdr_count = 1; r.hdr_names = 0; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "null name array");
    r = get_req("https://a.b/x"); r.hdr_count = 0; r.hdr_names = 0; r.hdr_values = 0; CHECK(check_ok(&r) == 0, "no headers ok");
    // body rules
    r = get_req("https://a.b/x"); r.body = BODY; r.body_len = 1; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "GET with body");
    r.body = 0; r.body_len = 1; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "GET with body_len");
    p = post_req(); p.body = 0; CHECK(check_ok(&p) == CNR_HTTPS_E_ARGS, "POST len without body");
    p.body_len = 0; CHECK(check_ok(&p) == 0, "POST empty body ok");
    static uint8_t big_body[CNR_HTTPS_MAX_BODY + 1];
    p.body = big_body; p.body_len = CNR_HTTPS_MAX_BODY; CHECK(check_ok(&p) == 0, "64 KiB body ok");
    p.body_len = CNR_HTTPS_MAX_BODY + 1; CHECK(check_ok(&p) == CNR_HTTPS_E_ARGS, "64 KiB + 1 body");
    p = post_req(); p.url = "http://127.0.0.1:15030/cnr/bridge-echo"; CHECK(check_ok(&p) == CNR_HTTPS_E_ARGS, "POST to the echo");
    r = get_req("http://127.0.0.1:15030/cnr/bridge-echo"); CHECK(check_ok(&r) == 0, "GET echo ok");
    // clamps
    cnr_https_view v;
    r = get_req("https://a.b/x"); r.connect_ms = 0; r.read_ms = 999999; r.max_resp = 0xFFFFFFFFu;
    CHECK(cnr_https_check(&r, &v) == 0 && v.connect_ms == 500 && v.read_ms == 20000 && v.max_resp == CNR_HTTPS_MAX_RESP, "clamps");
    r.connect_ms = 4000; r.read_ms = 6000; r.max_resp = 100;
    CHECK(cnr_https_check(&r, &v) == 0 && v.connect_ms == 4000 && v.read_ms == 6000 && v.max_resp == 100 && !v.post, "kept");
    r.max_resp = 0; CHECK(check_ok(&r) == CNR_HTTPS_E_ARGS, "max_resp 0");
}

static void test_copy_header(void) {
    char out[8];
    cnr_https_copy_header(out, sizeof out, "text/plain; charset=utf-8");
    CHECK(strcmp(out, "text/pl") == 0, "truncated %s", out);
    cnr_https_copy_header(out, sizeof out, "a\r\nb\xc3");
    CHECK(strcmp(out, "a??b?") == 0, "sanitised %s", out);
    cnr_https_copy_header(out, sizeof out, 0);
    CHECK(out[0] == 0, "null -> empty");
}

static void test_buffer(void) {
    cnr_https_buf b = { 0, 0, 0 };
    static uint8_t data[200000];
    for (size_t i = 0; i < sizeof data; i++) data[i] = (uint8_t)i;
    CHECK(cnr_https_buf_append(&b, data, 70000, 150000) == 0 && b.len == 70000, "first append");
    CHECK(cnr_https_buf_append(&b, data + 70000, 80000, 150000) == 0 && b.len == 150000, "up to the cap");
    CHECK(b.alloc <= 150000, "alloc never above the cap (%u)", b.alloc);
    CHECK(cnr_https_buf_append(&b, data, 1, 150000) == CNR_HTTPS_E_TOO_LARGE, "cap + 1");
    CHECK(memcmp(b.p, data, 150000) == 0, "content intact");
    CHECK(cnr_https_buf_append(&b, data, 0xFFFFFFFFu, 0xFFFFFFFFu) == CNR_HTTPS_E_TOO_LARGE, "no overflow");
    cnr_https_buf_free(&b);
    CHECK(b.p == 0 && b.len == 0, "freed");
}

static int g_exc_truth[CNR_HTTPS_N_EXC];
static int fake_is_instance(void *ctx, int idx) { (void)ctx; return g_exc_truth[idx]; }
static int exc_idx(const char *cls) {
    for (int i = 0; i < CNR_HTTPS_N_EXC; i++) if (strcmp(CNR_HTTPS_EXC_MAP[i].jni_class, cls) == 0) return i;
    return -1;
}
// mark the classes an object of "thrown" is an instance of (its own + listed parents), then map
static int32_t map_as(const char *const *chain) {
    memset(g_exc_truth, 0, sizeof g_exc_truth);
    for (; *chain; chain++) { int i = exc_idx(*chain); if (i >= 0) g_exc_truth[i] = 1; }
    return cnr_https_map_exception(fake_is_instance, 0);
}

static void test_exceptions(void) {
    const char *timeout[] = { "java/net/SocketTimeoutException", "java/io/InterruptedIOException", "java/io/IOException", 0 };
    const char *hs[] = { "javax/net/ssl/SSLHandshakeException", "javax/net/ssl/SSLException", "java/io/IOException", 0 };
    const char *uh[] = { "java/net/UnknownHostException", "java/io/IOException", 0 };
    const char *ce[] = { "java/net/ConnectException", "java/net/SocketException", "java/io/IOException", 0 };
    const char *nr[] = { "java/net/NoRouteToHostException", "java/net/SocketException", "java/io/IOException", 0 };
    const char *us[] = { "java/net/UnknownServiceException", "java/io/IOException", 0 };  // checker C2: cleartext refused
    const char *se[] = { "java/lang/SecurityException", "java/lang/RuntimeException", 0 };
    const char *oom[] = { "java/lang/OutOfMemoryError", 0 };
    CHECK(map_as(timeout) == CNR_HTTPS_E_TIMEOUT, "timeout");
    CHECK(map_as(hs) == CNR_HTTPS_E_TLS, "handshake");
    CHECK(map_as(uh) == CNR_HTTPS_E_CONNECT, "unknown host");
    CHECK(map_as(ce) == CNR_HTTPS_E_CONNECT, "connect");
    CHECK(map_as(nr) == CNR_HTTPS_E_CONNECT, "no route");
    CHECK(map_as(us) == CNR_HTTPS_E_IO, "unknown service (cleartext) -> E_IO");
    CHECK(map_as(se) == CNR_HTTPS_E_JAVA, "security");
    CHECK(map_as(oom) == CNR_HTTPS_E_JAVA, "oom");
    // every subclass row comes before java/io/IOException
    CHECK(exc_idx("java/io/IOException") == CNR_HTTPS_N_EXC - 1, "IOException last");
}

static void test_inflight(void) {
    int c = 0;
    for (int i = 0; i < 4; i++) CHECK(cnr_https_inflight_acquire(&c, 4), "acquire %d", i);
    CHECK(!cnr_https_inflight_acquire(&c, 4) && c == 4, "5th refused");
    cnr_https_inflight_release(&c);
    CHECK(cnr_https_inflight_acquire(&c, 4), "after release");
}

static void test_markers(void) {
    char in[256], ex[256];
    CHECK(cnr_https_marker_paths("/data/data/com.joydo.minestrikenew/files", in, sizeof in, ex, sizeof ex), "paths");
    CHECK(strcmp(in, "/data/data/com.joydo.minestrikenew/files/cnr_no_live_workshop") == 0, "internal %s", in);
    CHECK(strcmp(ex, "/storage/emulated/0/Android/data/com.joydo.minestrikenew/files/cnr_no_live_workshop") == 0, "external %s", ex);
    CHECK(cnr_https_marker_paths("/data/user/0/com.joydo.minestrikenew/files/", in, sizeof in, ex, sizeof ex)
          && strcmp(in, "/data/user/0/com.joydo.minestrikenew/files/cnr_no_live_workshop") == 0
          && strcmp(ex, "/storage/emulated/0/Android/data/com.joydo.minestrikenew/files/cnr_no_live_workshop") == 0, "user 0 %s", ex);
    CHECK(cnr_https_marker_paths("/tmp/x", in, sizeof in, ex, sizeof ex) && strcmp(in, "/tmp/x/cnr_no_live_workshop") == 0 && ex[0] == 0, "no pkg");
    CHECK(cnr_https_marker_paths("/data/data/../files", in, sizeof in, ex, sizeof ex) && ex[0] == 0, "odd pkg");
    CHECK(!cnr_https_marker_paths("/data/data/com.joydo.minestrikenew/files", in, 20, ex, sizeof ex), "too small");
    CHECK(!cnr_https_marker_paths(0, in, sizeof in, ex, sizeof ex) && !cnr_https_marker_paths("", in, sizeof in, ex, sizeof ex), "empty");
}

// ------------------------------------------------------------------ the driver over a scripted fake transport
typedef struct {
    // script
    int marker, begin_rc, open_rc, configure_rc, header_rc_at, write_rc, response_rc, read_rc_at_call, open_body_rc;
    int32_t status; int64_t declared;
    const char *ctype, *cenc, *loc;
    const uint8_t *body; uint32_t body_len; int no_stream; uint32_t max_chunk;
    int nest;                // begin() re-enters the driver this many times (simulates concurrent requests)
    int *inflight; const cnr_http_ops *ops; int32_t nested_rc[8];
    // record
    int begins, ends, opens, finishes, finish_ok, configures, writes, reads, open_bodies, dumps, used_error_stream;
    uint32_t connect_ms, read_ms, written_len, total_asked;
    char method[8], last_url[256];
    char hdr[8][2][300]; int nhdr;
} fake_t;

static int f_marker(void *p) { return ((fake_t *)p)->marker; }
static int32_t f_begin(void *p) {
    fake_t *f = (fake_t *)p;
    f->begins++;
    if (f->begin_rc) return f->begin_rc;
    if (f->nest > 0) {
        int depth = f->nest--;
        fake_t inner; memset(&inner, 0, sizeof inner);
        inner.status = 200; inner.declared = -1; inner.nest = f->nest; inner.inflight = f->inflight; inner.ops = f->ops;
        cnr_https_req r = get_req("https://a.b/x"); cnr_https_resp resp;
        int32_t rc = cnr_https_drive(f->ops, &inner, f->inflight, &r, &resp);
        f->nested_rc[depth] = rc;
        for (int i = 0; i < 8; i++) if (inner.nested_rc[i]) f->nested_rc[i] = inner.nested_rc[i];
        free(resp.body);
    }
    return 0;
}
static void f_end(void *p) { ((fake_t *)p)->ends++; }
static int32_t f_open(void *p, const char *url, int loopback) {
    fake_t *f = (fake_t *)p; (void)loopback;
    f->opens++; snprintf(f->last_url, sizeof f->last_url, "%s", url);
    return f->open_rc;
}
static int32_t f_configure(void *p, const char *m, uint32_t c, uint32_t r) {
    fake_t *f = (fake_t *)p;
    f->configures++; snprintf(f->method, sizeof f->method, "%s", m); f->connect_ms = c; f->read_ms = r;
    return f->configure_rc;
}
static int32_t f_set_header(void *p, const char *n, const char *v) {
    fake_t *f = (fake_t *)p;
    if (f->header_rc_at && f->nhdr + 1 == f->header_rc_at) return CNR_HTTPS_E_JAVA;
    if (f->nhdr < 8) { snprintf(f->hdr[f->nhdr][0], 300, "%s", n); snprintf(f->hdr[f->nhdr][1], 300, "%s", v); }
    f->nhdr++;
    return 0;
}
static void f_dump(void *p) { ((fake_t *)p)->dumps++; }
static int32_t f_write(void *p, const uint8_t *b, uint32_t n) {
    fake_t *f = (fake_t *)p; (void)b;
    f->writes++; f->written_len = n;
    return f->write_rc;
}
static int32_t f_response(void *p, int32_t *status, int64_t *declared) {
    fake_t *f = (fake_t *)p;
    if (f->response_rc) return f->response_rc;
    *status = f->status; *declared = f->declared;
    return 0;
}
static int32_t f_header(void *p, const char *name, char *out, size_t cap) {
    fake_t *f = (fake_t *)p;
    const char *v = strcmp(name, "Content-Type") == 0 ? f->ctype : strcmp(name, "Content-Encoding") == 0 ? f->cenc
                  : strcmp(name, "Location") == 0 ? f->loc : 0;
    cnr_https_copy_header(out, cap, v);
    return 0;
}
static int32_t f_open_body(void *p, int err, int *has) {
    fake_t *f = (fake_t *)p;
    f->open_bodies++; f->used_error_stream = err;
    if (f->open_body_rc) return f->open_body_rc;
    *has = !f->no_stream;
    return 0;
}
static uint32_t g_pos;
static int32_t f_read(void *p, uint8_t *buf, uint32_t want, int32_t *got) {
    fake_t *f = (fake_t *)p;
    f->reads++; f->total_asked += want;
    if (f->read_rc_at_call && f->reads == f->read_rc_at_call) return CNR_HTTPS_E_TIMEOUT;
    if (f->reads == 1) g_pos = 0;
    if (g_pos >= f->body_len) { *got = -1; return 0; }
    uint32_t n = f->body_len - g_pos;
    if (n > want) n = want;
    if (f->max_chunk && n > f->max_chunk) n = f->max_chunk;
    memcpy(buf, f->body + g_pos, n); g_pos += n; *got = (int32_t)n;
    return 0;
}
static void f_finish(void *p, int ok) { fake_t *f = (fake_t *)p; f->finishes++; f->finish_ok = ok; }

static const cnr_http_ops FAKE_OPS = { f_marker, f_begin, f_end, f_open, f_configure, f_set_header, f_dump, f_write,
                                       f_response, f_header, f_open_body, f_read, f_finish };

static fake_t fresh(void) {
    fake_t f; memset(&f, 0, sizeof f);
    f.status = 200; f.declared = -1; f.ctype = "application/octet-stream";
    return f;
}

static int32_t run(fake_t *f, const cnr_https_req *r, cnr_https_resp *resp) {
    static int inflight;
    f->inflight = &inflight; f->ops = &FAKE_OPS;
    int32_t rc = cnr_https_drive(&FAKE_OPS, f, &inflight, r, resp);
    CHECK(inflight == 0, "in-flight counter back to 0 (%d)", inflight);
    if (!f->begin_rc) CHECK(f->begins == f->ends, "begin %d end %d", f->begins, f->ends);
    CHECK(f->opens == f->finishes + (f->open_rc ? f->opens : 0), "open %d finish %d", f->opens, f->finishes);
    CHECK(rc == resp->error, "return == resp.error");
    if (rc) CHECK(resp->body == 0 && resp->body_len == 0, "no body on error");
    return rc;
}

static void test_driver(void) {
    static uint8_t blob[300000];
    for (size_t i = 0; i < sizeof blob; i++) blob[i] = (uint8_t)(i * 7);
    cnr_https_resp resp;

    // a GET: headers in order + Accept-Encoding identity last; timeouts clamped; body read in chunks
    fake_t f = fresh(); f.body = blob; f.body_len = 200000; f.max_chunk = 4096;
    cnr_https_req r = get_req("https://a.b/x"); r.connect_ms = 100; r.read_ms = 50000;
    CHECK(run(&f, &r, &resp) == 0, "GET ok");
    CHECK(resp.status == 200 && resp.body_len == 200000 && memcmp(resp.body, blob, 200000) == 0, "body exact");
    CHECK(strcmp(resp.content_type, "application/octet-stream") == 0, "content type");
    CHECK(f.connect_ms == 500 && f.read_ms == 20000, "clamped to %u/%u", f.connect_ms, f.read_ms);
    CHECK(strcmp(f.method, "GET") == 0 && f.writes == 0 && f.dumps == 0, "GET: no body, no dump");
    CHECK(f.nhdr == 3 && strcmp(f.hdr[0][0], "User-Agent") == 0 && strcmp(f.hdr[0][1], UA) == 0
          && strcmp(f.hdr[1][0], "X-Unity-Version") == 0 && strcmp(f.hdr[2][0], "Accept-Encoding") == 0
          && strcmp(f.hdr[2][1], "identity") == 0, "headers + identity last");
    CHECK(f.finish_ok == 1 && !f.used_error_stream, "finish ok, input stream");
    free(resp.body);

    // a POST writes exactly the body
    f = fresh(); f.body = blob; f.body_len = 10;
    cnr_https_req p = post_req();
    CHECK(run(&f, &p, &resp) == 0 && f.writes == 1 && f.written_len == sizeof BODY && strcmp(f.method, "POST") == 0, "POST body");
    CHECK(f.nhdr == 4 && strcmp(f.hdr[2][0], "Content-Type") == 0, "POST headers");
    free(resp.body);

    // a redirect is returned, never followed
    f = fresh(); f.status = 302; f.loc = "https://elsewhere.example/x"; f.no_stream = 1;
    CHECK(run(&f, &r, &resp) == 0 && resp.status == 302 && f.opens == 1, "302 returned, one open");
    CHECK(strcmp(resp.location, "https://elsewhere.example/x") == 0 && resp.body_len == 0, "Location kept");

    // >= 400: the error stream; a null error stream = empty body
    f = fresh(); f.status = 401; f.body = blob; f.body_len = 5;
    CHECK(run(&f, &r, &resp) == 0 && resp.status == 401 && f.used_error_stream && resp.body_len == 5, "401 body from error stream");
    free(resp.body);
    f = fresh(); f.status = 404; f.no_stream = 1;
    CHECK(run(&f, &r, &resp) == 0 && resp.status == 404 && resp.body == 0, "404 without error stream");

    // caps: exactly the cap is fine; cap + 1 fails; never more than cap + 1 asked for in total
    f = fresh(); f.body = blob; f.body_len = 1000; r.max_resp = 1000;
    CHECK(run(&f, &r, &resp) == 0 && resp.body_len == 1000, "exactly the cap");
    free(resp.body);
    f = fresh(); f.body = blob; f.body_len = 1001;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_TOO_LARGE && f.finish_ok == 0, "cap + 1 -> E_TOO_LARGE, disconnect");
    CHECK(f.total_asked <= 1001 + 0, "asked %u", f.total_asked);
    f = fresh(); f.body = blob; f.body_len = 300000; r.max_resp = 100000;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_TOO_LARGE, "big stream");
    f = fresh(); f.declared = 1001; f.body = blob; f.body_len = 10; r.max_resp = 1000;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_TOO_LARGE && f.reads == 0 && f.open_bodies == 0, "declared over cap: no read");
    CHECK(resp.status == 200, "status kept on E_TOO_LARGE");
    r.max_resp = 1 << 20;

    // transport errors map straight through and disconnect
    f = fresh(); f.read_rc_at_call = 2; f.body = blob; f.body_len = 200000; f.max_chunk = 1000;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_TIMEOUT && f.finish_ok == 0, "timeout mid-body");
    f = fresh(); f.response_rc = CNR_HTTPS_E_TLS;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_TLS && f.finishes == 1 && f.finish_ok == 0, "TLS");
    f = fresh(); f.open_rc = CNR_HTTPS_E_JAVA;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_JAVA && f.finishes == 0 && f.configures == 0, "open failed: no finish");
    f = fresh(); f.header_rc_at = 3;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_JAVA && f.finish_ok == 0, "header failure");
    f = fresh(); f.write_rc = CNR_HTTPS_E_CONNECT;
    CHECK(run(&f, &p, &resp) == CNR_HTTPS_E_CONNECT && f.finish_ok == 0, "write failure");
    f = fresh(); f.open_body_rc = CNR_HTTPS_E_IO;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_IO, "open_body failure");

    // unavailable bridge: no open
    f = fresh(); f.begin_rc = CNR_HTTPS_E_UNAVAILABLE;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_UNAVAILABLE && f.opens == 0 && f.ends == 0, "unavailable");

    // marker -> E_DISABLED before anything (no begin, so no JNI)
    f = fresh(); f.marker = 1;
    CHECK(run(&f, &r, &resp) == CNR_HTTPS_E_DISABLED && f.begins == 0 && f.opens == 0, "marker");

    // rule violations: nothing at all happens
    cnr_https_req bad = r; const char *nn[] = { "Cookie" }; const char *vv[] = { "a=b" };
    bad.hdr_names = nn; bad.hdr_values = vv; bad.hdr_count = 1;
    f = fresh();
    CHECK(run(&f, &bad, &resp) == CNR_HTTPS_E_ARGS && f.begins == 0 && f.opens == 0, "header outside allow list");
    bad = r; bad.url = "https://a.b/x\r\nX: y";
    f = fresh();
    CHECK(run(&f, &bad, &resp) == CNR_HTTPS_E_ARGS && f.begins == 0, "CR/LF in URL");
    bad = r; bad.url = "http://a.b/x"; f = fresh();
    CHECK(run(&f, &bad, &resp) == CNR_HTTPS_E_ARGS && f.begins == 0, "plain http");
    CHECK(cnr_https_drive(&FAKE_OPS, &f, &(int){0}, &r, 0) == CNR_HTTPS_E_ARGS, "null resp");

    // the loopback self-check: GET, debug dump of the request properties
    f = fresh(); f.no_stream = 1;
    cnr_https_req e = get_req("http://127.0.0.1:15030/cnr/bridge-echo");
    CHECK(run(&f, &e, &resp) == 0 && f.dumps == 1, "echo dumps the properties");

    // E_BUSY: four requests in flight, the fifth is refused at once (nested begin = concurrent callers)
    f = fresh(); f.nest = 4;
    CHECK(run(&f, &r, &resp) == 0, "outer ok");
    CHECK(f.nested_rc[4] == 0 && f.nested_rc[3] == 0 && f.nested_rc[2] == 0, "2nd-4th ok (%d %d %d)", f.nested_rc[4], f.nested_rc[3], f.nested_rc[2]);
    CHECK(f.nested_rc[1] == CNR_HTTPS_E_BUSY, "5th -> E_BUSY (%d)", f.nested_rc[1]);
    free(resp.body);

    // response strings are always NUL-terminated and sanitised
    f = fresh(); f.no_stream = 1;
    static char longct[200]; memset(longct, 'c', 199); longct[199] = 0; f.ctype = longct; f.cenc = "gzip\r\n";
    CHECK(run(&f, &r, &resp) == 0 && strlen(resp.content_type) == 95 && strcmp(resp.content_encoding, "gzip??") == 0, "strings");
}

int main(void) {
    test_layout();
    test_urls();
    test_request_rules();
    test_copy_header();
    test_buffer();
    test_exceptions();
    test_inflight();
    test_markers();
    test_driver();
    if (g_bad) { printf("https self-test FAILED\n"); return 1; }
    printf("https self-test passed (%d checks)\n", g_checks);
    return 0;
}
