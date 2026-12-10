// Host test of the JNI glue in https_bridge.c (design DESIGN_ugc_official §L.5(b), risk R-L1, checker C2/C11).
// https_bridge.c is compiled UNCHANGED on the build host against a FAKE JNIEnv / JavaVM: a function table filled with
// our own functions and a tiny scripted Java world (URL, HttpsURLConnection, streams, exceptions). It checks what the
// bridge asks of Java: the exact request properties, timeouts, no redirects, no caches, fixed-length POST, the stream
// used for >= 400, every exception path (cleared, mapped, class name logged, connection disconnected), attach/detach
// pairing, local-frame balance and size, never a JNI call with an exception pending, the CookieHandler refusal, the
// cleartext loopback self-check (expected E_IO / UnknownServiceException on the device), the marker, and that no URL,
// host or path reaches the log. jni.h comes from the NDK (copied into the build output dir by build-boot.sh, never into
// the repo); run only when CNR_NDK is set. No network, no JVM.
#define _GNU_SOURCE
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>
#include <jni.h>

static char g_log[65536];
static void hlog(const char *lvl, const char *fmt, ...) {
    char line[1024];
    va_list ap; va_start(ap, fmt); vsnprintf(line, sizeof line, fmt, ap); va_end(ap);
    printf("  %s %s\n", lvl, line);
    size_t l = strlen(g_log);
    snprintf(g_log + l, sizeof g_log - l, "%s\n", line);
}
#define LOGI(...) hlog("I", __VA_ARGS__)
#define LOGW(...) hlog("W", __VA_ARGS__)
#define CNR_HTTPS_HOSTTEST 1
#include "https_bridge.c"

static int g_bad, g_checks;
#define CHECK(cond, ...) do { g_checks++; if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

// ------------------------------------------------------------------ the fake Java world
typedef struct { const char *name; const char *chain[8]; } fclass;
static const fclass CLASSES[] = {
    { "java/lang/Object", { 0 } },
    { "java/lang/Class", { "java/lang/Object", 0 } },
    { "java/lang/String", { "java/lang/Object", 0 } },
    { "java/util/Map", { "java/lang/Object", 0 } },
    { "java/net/URL", { "java/lang/Object", 0 } },
    { "java/net/URLConnection", { "java/lang/Object", 0 } },
    { "java/net/HttpURLConnection", { "java/net/URLConnection", "java/lang/Object", 0 } },
    { "javax/net/ssl/HttpsURLConnection", { "java/net/HttpURLConnection", "java/net/URLConnection", "java/lang/Object", 0 } },
    { "java/io/InputStream", { "java/lang/Object", 0 } },
    { "java/io/OutputStream", { "java/lang/Object", 0 } },
    { "java/net/CookieHandler", { "java/lang/Object", 0 } },
    { "[B", { "java/lang/Object", 0 } },
    { "java/io/IOException", { "java/lang/Exception", "java/lang/Throwable", "java/lang/Object", 0 } },
    { "java/net/SocketTimeoutException", { "java/io/InterruptedIOException", "java/io/IOException", "java/lang/Throwable", 0 } },
    { "javax/net/ssl/SSLException", { "java/io/IOException", "java/lang/Throwable", 0 } },
    { "javax/net/ssl/SSLHandshakeException", { "javax/net/ssl/SSLException", "java/io/IOException", "java/lang/Throwable", 0 } },
    { "java/net/UnknownHostException", { "java/io/IOException", "java/lang/Throwable", 0 } },
    { "java/net/ConnectException", { "java/net/SocketException", "java/io/IOException", "java/lang/Throwable", 0 } },
    { "java/net/NoRouteToHostException", { "java/net/SocketException", "java/io/IOException", "java/lang/Throwable", 0 } },
    { "java/net/UnknownServiceException", { "java/io/IOException", "java/lang/Throwable", 0 } },
    { "java/lang/SecurityException", { "java/lang/RuntimeException", "java/lang/Throwable", 0 } },
    { "java/lang/OutOfMemoryError", { "java/lang/Error", "java/lang/Throwable", 0 } },
};
#define N_CLASSES ((int)(sizeof CLASSES / sizeof CLASSES[0]))

enum { K_CLASS = 1, K_STRING, K_BYTES, K_URL, K_CONN, K_IN, K_OUT, K_EXC, K_MAP, K_COOKIE };
typedef struct fobj { int kind; const fclass *cls; char *s; uint8_t *b; int n; int is_err_stream; int frame; } fobj;

#define POOL 8192
static fobj g_pool[POOL];
static int g_npool;

typedef struct { const char *cls, *name, *sig; int is_static; } fmethod;
static fmethod g_methods[128];
static int g_nmethods;

// script + record for one connection
static struct {
    const char *missing_class;        // FindClass fails for this one (setup failure)
    int cookie_present, plain_conn, nvms, preattached;
    const char *throw_at, *throw_cls;  // method name, exception class
    int status; long long length;
    int utf_oom;                       // GetStringUTFChars returns NULL with an OutOfMemoryError pending
    const char *ctype, *cenc, *loc;
    const uint8_t *body; int body_len; const uint8_t *err_body; int err_body_len; int err_null; int read_max;
    // record
    char props[8][2][300]; int nprops;
    int follow, caches, connect_to, read_to, doin, doout, fixed_len_set; long long fixed_len;
    char method[8];
    uint8_t written[70000]; int written_len;
    int in_closed, out_closed, disconnected, reads, read_pos, used_err, opens, url_news, header_queries;
    int attaches, detaches, getenvs, attached, frames, max_frame_locals, frame_locals[16], violations, jni_calls;
    jthrowable pending;
} S;

static void violation(const char *what) { printf("  VIOLATION: %s\n", what); S.violations++; }
#define NOPEND(fn) do { S.jni_calls++; if (S.pending) violation("JNI call with an exception pending: " fn); } while (0)

static fobj *newobj(int kind, const char *cls) {
    if (g_npool >= POOL) { violation("pool exhausted"); exit(2); }
    fobj *o = &g_pool[g_npool++];
    memset(o, 0, sizeof *o);
    o->kind = kind;
    for (int i = 0; i < N_CLASSES; i++) if (strcmp(CLASSES[i].name, cls) == 0) o->cls = &CLASSES[i];
    if (!o->cls) { printf("  no class %s\n", cls); exit(2); }
    o->frame = S.frames;
    if (S.frames > 0 && S.frames < 16) {
        if (++S.frame_locals[S.frames] > S.max_frame_locals) S.max_frame_locals = S.frame_locals[S.frames];
    }
    return o;
}
static fobj *O(jobject x) { return (fobj *)x; }

static int instance_of(const fobj *o, const char *name) {
    if (!o || !o->cls) return 0;
    if (strcmp(o->cls->name, name) == 0) return 1;
    for (int i = 0; o->cls->chain[i]; i++) if (strcmp(o->cls->chain[i], name) == 0) return 1;
    return 0;
}

static void throw_new(const char *cls) { S.pending = (jthrowable)newobj(K_EXC, cls); }
static int should_throw(const char *method) {
    if (S.throw_at && strcmp(S.throw_at, method) == 0) { throw_new(S.throw_cls); return 1; }
    return 0;
}

// ---- JNIEnv functions
static jclass f_FindClass(JNIEnv *e, const char *name) {
    (void)e; NOPEND("FindClass");
    if (S.missing_class && strcmp(S.missing_class, name) == 0) { throw_new("java/io/IOException"); return 0; }
    fobj *o = newobj(K_CLASS, "java/lang/Class");
    for (int i = 0; i < N_CLASSES; i++) if (strcmp(CLASSES[i].name, name) == 0) { o->s = (char *)CLASSES[i].name; return (jclass)o; }
    throw_new("java/io/IOException");
    return 0;
}
static const char *class_of(jclass k) { return O(k)->s; }
static jmethodID find_method(jclass k, const char *name, const char *sig, int st) {
    const char *cls = class_of(k);
    if (g_nmethods >= 128) exit(2);
    fmethod *m = &g_methods[g_nmethods++];
    m->cls = cls; m->name = name; m->sig = sig; m->is_static = st;
    return (jmethodID)m;
}
static jmethodID f_GetMethodID(JNIEnv *e, jclass k, const char *n, const char *s) { (void)e; NOPEND("GetMethodID"); return find_method(k, n, s, 0); }
static jmethodID f_GetStaticMethodID(JNIEnv *e, jclass k, const char *n, const char *s) { (void)e; NOPEND("GetStaticMethodID"); return find_method(k, n, s, 1); }
static jobject f_NewGlobalRef(JNIEnv *e, jobject o) { (void)e; NOPEND("NewGlobalRef"); return o; }
static void f_DeleteLocalRef(JNIEnv *e, jobject o) {
    (void)e; S.jni_calls++;
    if (o && O(o)->frame > 0 && O(o)->frame < 16 && O(o)->frame == S.frames) S.frame_locals[S.frames]--;
}
static jboolean f_IsInstanceOf(JNIEnv *e, jobject o, jclass k) { (void)e; NOPEND("IsInstanceOf"); return (jboolean)instance_of(O(o), class_of(k)); }
static jstring f_NewStringUTF(JNIEnv *e, const char *s) { (void)e; NOPEND("NewStringUTF"); fobj *o = newobj(K_STRING, "java/lang/String"); o->s = strdup(s); return (jstring)o; }
static const char *f_GetStringUTFChars(JNIEnv *e, jstring s, jboolean *c) {
    (void)e; NOPEND("GetStringUTFChars"); if (c) *c = 0;
    if (S.utf_oom) { throw_new("java/lang/OutOfMemoryError"); return 0; }
    return O(s)->s;
}
static void f_ReleaseStringUTFChars(JNIEnv *e, jstring s, const char *u) { (void)e; (void)s; (void)u; S.jni_calls++; }
static jbyteArray f_NewByteArray(JNIEnv *e, jsize n) { (void)e; NOPEND("NewByteArray"); fobj *o = newobj(K_BYTES, "[B"); o->b = calloc((size_t)n + 1, 1); o->n = n; return (jbyteArray)o; }
static void f_SetByteArrayRegion(JNIEnv *e, jbyteArray a, jsize off, jsize n, const jbyte *src) {
    (void)e; NOPEND("SetByteArrayRegion");
    if (off < 0 || n < 0 || off + n > O(a)->n) { throw_new("java/io/IOException"); return; }
    memcpy(O(a)->b + off, src, (size_t)n);
}
static void f_GetByteArrayRegion(JNIEnv *e, jbyteArray a, jsize off, jsize n, jbyte *dst) {
    (void)e; NOPEND("GetByteArrayRegion");
    if (off < 0 || n < 0 || off + n > O(a)->n) { throw_new("java/io/IOException"); return; }
    memcpy(dst, O(a)->b + off, (size_t)n);
}
static jint f_PushLocalFrame(JNIEnv *e, jint cap) {
    (void)e; NOPEND("PushLocalFrame");
    if (cap < 16) violation("tiny local frame");
    S.frames++; if (S.frames < 16) S.frame_locals[S.frames] = 0;
    return 0;
}
static jobject f_PopLocalFrame(JNIEnv *e, jobject r) { (void)e; S.jni_calls++; if (S.frames <= 0) violation("pop without push"); else S.frames--; return r; }
static jboolean f_ExceptionCheck(JNIEnv *e) { (void)e; S.jni_calls++; return S.pending != 0; }
static jthrowable f_ExceptionOccurred(JNIEnv *e) { (void)e; S.jni_calls++; return S.pending; }
static void f_ExceptionClear(JNIEnv *e) { (void)e; S.jni_calls++; S.pending = 0; }
static jclass f_GetObjectClass(JNIEnv *e, jobject o) {
    (void)e; NOPEND("GetObjectClass");
    fobj *k = newobj(K_CLASS, "java/lang/Class"); k->s = (char *)O(o)->cls->name; return (jclass)k;
}

static jobject f_NewObject(JNIEnv *e, jclass k, jmethodID mm, ...) {
    (void)e; NOPEND("NewObject");
    fmethod *m = (fmethod *)mm;
    va_list ap; va_start(ap, mm);
    jstring s = va_arg(ap, jstring);
    va_end(ap);
    if (strcmp(class_of(k), "java/net/URL") != 0 || strcmp(m->name, "<init>") != 0) { violation("unexpected NewObject"); return 0; }
    S.url_news++;
    if (should_throw("<init>")) return 0;
    fobj *u = newobj(K_URL, "java/net/URL"); u->s = strdup(O(s)->s);
    return (jobject)u;
}

static jobject f_CallObjectMethod(JNIEnv *e, jobject self, jmethodID mm, ...) {
    (void)e; NOPEND("CallObjectMethod");
    fmethod *m = (fmethod *)mm;
    va_list ap; va_start(ap, mm);
    jobject res = 0;
    if (should_throw(m->name)) { va_end(ap); return 0; }
    if (strcmp(m->name, "openConnection") == 0) {
        S.opens++;
        fobj *c = newobj(K_CONN, S.plain_conn ? "java/net/HttpURLConnection" : "javax/net/ssl/HttpsURLConnection");
        c->s = strdup(O(self)->s);
        res = (jobject)c;
    } else if (strcmp(m->name, "getRequestProperties") == 0) {
        fobj *mp = newobj(K_MAP, "java/util/Map");
        char buf[1024] = "{"; size_t l = 1;
        for (int i = 0; i < S.nprops; i++) l += (size_t)snprintf(buf + l, sizeof buf - l, "%s%s=[%s]", i ? ", " : "", S.props[i][0], S.props[i][1]);
        snprintf(buf + l, sizeof buf - l, "}");
        mp->s = strdup(buf); res = (jobject)mp;
    } else if (strcmp(m->name, "toString") == 0) {
        fobj *s = newobj(K_STRING, "java/lang/String"); s->s = strdup(O(self)->s); res = (jobject)s;
    } else if (strcmp(m->name, "getName") == 0) {      // Class.getName: dotted
        fobj *s = newobj(K_STRING, "java/lang/String"); s->s = strdup(O(self)->s);
        for (char *p = s->s; *p; p++) if (*p == '/') *p = '.';
        res = (jobject)s;
    } else if (strcmp(m->name, "getOutputStream") == 0) {
        if (!S.doout) { throw_new("java/net/UnknownServiceException"); va_end(ap); return 0; }
        res = (jobject)newobj(K_OUT, "java/io/OutputStream");
    } else if (strcmp(m->name, "getInputStream") == 0) {
        if (S.status >= 400) { throw_new("java/io/IOException"); va_end(ap); return 0; } // as the platform does
        res = (jobject)newobj(K_IN, "java/io/InputStream");
    } else if (strcmp(m->name, "getErrorStream") == 0) {
        S.used_err = 1;
        if (!S.err_null) { fobj *in = newobj(K_IN, "java/io/InputStream"); in->is_err_stream = 1; res = (jobject)in; }
    } else if (strcmp(m->name, "getHeaderField") == 0) {
        S.header_queries++;
        jstring n = va_arg(ap, jstring);
        const char *v = strcmp(O(n)->s, "Content-Type") == 0 ? S.ctype : strcmp(O(n)->s, "Content-Encoding") == 0 ? S.cenc
                      : strcmp(O(n)->s, "Location") == 0 ? S.loc : 0;
        if (v) { fobj *s = newobj(K_STRING, "java/lang/String"); s->s = strdup(v); res = (jobject)s; }
    } else violation("unexpected CallObjectMethod");
    va_end(ap);
    return res;
}

static void add_prop(const char *n, const char *v) {
    for (int i = 0; i < S.nprops; i++) if (strcmp(S.props[i][0], n) == 0) { snprintf(S.props[i][1], 300, "%s", v); return; }
    if (S.nprops < 8) { snprintf(S.props[S.nprops][0], 300, "%s", n); snprintf(S.props[S.nprops][1], 300, "%s", v); S.nprops++; }
}

static void f_CallVoidMethod(JNIEnv *e, jobject self, jmethodID mm, ...) {
    (void)e; NOPEND("CallVoidMethod");
    fmethod *m = (fmethod *)mm;
    va_list ap; va_start(ap, mm);
    if (should_throw(m->name)) { va_end(ap); return; }
    const char *n = m->name;
    if (!strcmp(n, "setInstanceFollowRedirects")) S.follow = va_arg(ap, int);
    else if (!strcmp(n, "setUseCaches")) S.caches = va_arg(ap, int);
    else if (!strcmp(n, "setConnectTimeout")) S.connect_to = va_arg(ap, jint);
    else if (!strcmp(n, "setReadTimeout")) S.read_to = va_arg(ap, jint);
    else if (!strcmp(n, "setDoInput")) S.doin = va_arg(ap, int);
    else if (!strcmp(n, "setDoOutput")) S.doout = va_arg(ap, int);
    else if (!strcmp(n, "setRequestMethod")) snprintf(S.method, sizeof S.method, "%s", O(va_arg(ap, jstring))->s);
    else if (!strcmp(n, "setRequestProperty")) { jstring k = va_arg(ap, jstring); jstring v = va_arg(ap, jstring); add_prop(O(k)->s, O(v)->s); }
    else if (!strcmp(n, "setFixedLengthStreamingMode")) { S.fixed_len_set = 1; S.fixed_len = va_arg(ap, jlong); }
    else if (!strcmp(n, "disconnect")) S.disconnected++;
    else if (!strcmp(n, "close")) { if (O(self)->kind == K_IN) S.in_closed++; else S.out_closed++; }
    else if (!strcmp(n, "write")) {
        jbyteArray a = va_arg(ap, jbyteArray); jint off = va_arg(ap, jint); jint len = va_arg(ap, jint);
        if (off < 0 || len < 0 || off + len > O(a)->n || S.written_len + len > (int)sizeof S.written) throw_new("java/io/IOException");
        else { memcpy(S.written + S.written_len, O(a)->b + off, (size_t)len); S.written_len += len; }
    } else violation("unexpected CallVoidMethod");
    (void)self;
    va_end(ap);
}

static jint f_CallIntMethod(JNIEnv *e, jobject self, jmethodID mm, ...) {
    (void)e; NOPEND("CallIntMethod");
    fmethod *m = (fmethod *)mm;
    va_list ap; va_start(ap, mm);
    jint r = 0;
    if (should_throw(m->name)) { va_end(ap); return 0; }
    if (!strcmp(m->name, "getResponseCode")) r = S.status;
    else if (!strcmp(m->name, "read")) {
        S.reads++;
        jbyteArray a = va_arg(ap, jbyteArray); jint off = va_arg(ap, jint); jint len = va_arg(ap, jint);
        const uint8_t *src = O(self)->is_err_stream ? S.err_body : S.body;
        int total = O(self)->is_err_stream ? S.err_body_len : S.body_len;
        if (off < 0 || len < 0 || off + len > O(a)->n) { throw_new("java/io/IOException"); va_end(ap); return 0; }
        if (S.read_pos >= total) r = -1;
        else {
            int n = total - S.read_pos; if (n > len) n = len; if (S.read_max && n > S.read_max) n = S.read_max;
            memcpy(O(a)->b + off, src + S.read_pos, (size_t)n); S.read_pos += n; r = n;
        }
    } else violation("unexpected CallIntMethod");
    va_end(ap);
    return r;
}

static jlong f_CallLongMethod(JNIEnv *e, jobject self, jmethodID mm, ...) {
    (void)e; (void)self; NOPEND("CallLongMethod");
    fmethod *m = (fmethod *)mm;
    if (should_throw(m->name)) return 0;
    if (!strcmp(m->name, "getContentLengthLong")) return S.length;
    violation("unexpected CallLongMethod");
    return 0;
}

static jobject f_CallStaticObjectMethod(JNIEnv *e, jclass k, jmethodID mm, ...) {
    (void)e; (void)k; NOPEND("CallStaticObjectMethod");
    fmethod *m = (fmethod *)mm;
    if (!strcmp(m->name, "getDefault")) return S.cookie_present ? (jobject)newobj(K_COOKIE, "java/net/CookieHandler") : 0;
    violation("unexpected CallStaticObjectMethod");
    return 0;
}

static struct JNINativeInterface g_fns;
static JNIEnv g_env = &g_fns;

// ---- JavaVM
static jint vm_GetEnv(JavaVM *vm, void **env, jint ver) {
    (void)vm; S.getenvs++;
    if (ver != JNI_VERSION_1_6) violation("unexpected JNI version");
    if (!S.attached) { *env = 0; return JNI_EDETACHED; }
    *env = &g_env; return JNI_OK;
}
static jint vm_Attach(JavaVM *vm, JNIEnv **env, void *args) {
    (void)vm;
    JavaVMAttachArgs *a = (JavaVMAttachArgs *)args;
    if (!a || strcmp(a->name, "cnr-https") != 0) violation("attach without the thread name");
    if (S.attached) violation("attach while attached");
    S.attached = 1; S.attaches++; *env = &g_env; return JNI_OK;
}
static jint vm_Detach(JavaVM *vm) {
    (void)vm;
    if (!S.attached) violation("detach while detached");
    if (S.frames) violation("detach with a local frame still pushed");
    S.attached = 0; S.detaches++; return JNI_OK;
}
static struct JNIInvokeInterface g_vmfns;
static JavaVM g_fake_vm = &g_vmfns;

static jint fake_get_vms(JavaVM **out, jsize cap, jsize *n) {
    if (S.nvms > 0 && cap > 0) out[0] = &g_fake_vm;
    if (S.nvms > 1 && cap > 1) out[1] = &g_fake_vm;
    *n = S.nvms;
    return JNI_OK;
}

static void install_fakes(void) {
    memset(&g_fns, 0, sizeof g_fns);
    g_fns.FindClass = f_FindClass; g_fns.GetMethodID = f_GetMethodID; g_fns.GetStaticMethodID = f_GetStaticMethodID;
    g_fns.NewGlobalRef = f_NewGlobalRef; g_fns.DeleteLocalRef = f_DeleteLocalRef; g_fns.IsInstanceOf = f_IsInstanceOf;
    g_fns.NewStringUTF = f_NewStringUTF; g_fns.GetStringUTFChars = f_GetStringUTFChars; g_fns.ReleaseStringUTFChars = f_ReleaseStringUTFChars;
    g_fns.NewByteArray = f_NewByteArray; g_fns.SetByteArrayRegion = f_SetByteArrayRegion; g_fns.GetByteArrayRegion = f_GetByteArrayRegion;
    g_fns.PushLocalFrame = f_PushLocalFrame; g_fns.PopLocalFrame = f_PopLocalFrame;
    g_fns.ExceptionCheck = f_ExceptionCheck; g_fns.ExceptionOccurred = f_ExceptionOccurred; g_fns.ExceptionClear = f_ExceptionClear;
    g_fns.GetObjectClass = f_GetObjectClass; g_fns.NewObject = f_NewObject; g_fns.CallObjectMethod = f_CallObjectMethod;
    g_fns.CallVoidMethod = f_CallVoidMethod; g_fns.CallIntMethod = f_CallIntMethod; g_fns.CallLongMethod = f_CallLongMethod;
    g_fns.CallStaticObjectMethod = f_CallStaticObjectMethod;
    memset(&g_vmfns, 0, sizeof g_vmfns);
    g_vmfns.GetEnv = vm_GetEnv; g_vmfns.AttachCurrentThread = vm_Attach; g_vmfns.DetachCurrentThread = vm_Detach;
}

static char g_files[256];

// fresh process state (the bridge's statics) + a fresh script
static void reset(void) {
    for (int i = 0; i < g_npool; i++) { free(g_pool[i].s && g_pool[i].kind != K_CLASS ? g_pool[i].s : 0); free(g_pool[i].b); }
    g_npool = 0; g_nmethods = 0;
    memset(&S, 0, sizeof S);
    S.nvms = 1; S.status = 200; S.length = -1; S.ctype = "application/octet-stream";
    g_https_state = 0; g_vm = 0; g_https_inflight = 0; memset(&J, 0, sizeof J);
    g_get_vms = fake_get_vms;
    g_log[0] = 0;
    cnrboot_https_init(g_files);
}

#define UA "UnityPlayer/2022.3.62f2c1 (UnityWebRequest/1.0, libcurl/8.5.0-DEV)"
static const char *const NG[] = { "User-Agent", "X-Unity-Version" };
static const char *const VG[] = { UA, "2022.3.62f2c1" };
static const char *const NP[] = { "User-Agent", "X-Unity-Version", "Content-Type" };
static const char *const VP[] = { UA, "2022.3.62f2c1", "application/x-www-form-urlencoded" };
#define SYNTH_URL "https://synthetic-host.example/api/ugc/GetShareFileRank"

static cnr_https_req req_get(const char *url) {
    cnr_https_req r; memset(&r, 0, sizeof r);
    r.abi = CNR_HTTPS_ABI; r.size = sizeof r; r.method = "GET"; r.url = url;
    r.hdr_names = NG; r.hdr_values = VG; r.hdr_count = 2; r.connect_ms = 4000; r.read_ms = 6000; r.max_resp = 1 << 20;
    return r;
}

// invariants after every request
static void common_after(const char *what) {
    CHECK(S.violations == 0, "%s: %d JNI violations", what, S.violations);
    CHECK(S.pending == 0, "%s: exception left pending", what);
    CHECK(S.frames == 0, "%s: local frame not popped (%d)", what, S.frames);
    CHECK(S.attached == S.preattached, "%s: attach state changed", what);
    CHECK(S.max_frame_locals <= 64, "%s: %d live locals in the frame", what, S.max_frame_locals);
    CHECK(g_https_inflight == 0, "%s: in-flight %d", what, g_https_inflight);
    CHECK(strstr(g_log, "synthetic-host") == 0 && strstr(g_log, "GetShareFileRank") == 0, "%s: URL in the log", what);
}

static void test_get(void) {
    reset();
    static uint8_t body[200000];
    for (size_t i = 0; i < sizeof body; i++) body[i] = (uint8_t)(i * 31);
    S.body = body; S.body_len = sizeof body; S.read_max = 7000;
    cnr_https_req r = req_get(SYNTH_URL); r.connect_ms = 1; r.read_ms = 99999;
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == 0, "GET ok (%d)", resp.error);
    common_after("GET");
    CHECK(cnrboot_https_state() == 1 && strstr(g_log, "bridge ready"), "ready");
    CHECK(resp.status == 200 && resp.body_len == sizeof body && memcmp(resp.body, body, sizeof body) == 0, "body exact");
    CHECK(S.nprops == 3 && !strcmp(S.props[0][0], "User-Agent") && !strcmp(S.props[0][1], UA) && !strcmp(S.props[1][0], "X-Unity-Version")
          && !strcmp(S.props[2][0], "Accept-Encoding") && !strcmp(S.props[2][1], "identity"), "exactly the fixed header set");
    CHECK(S.follow == 0 && S.caches == 0 && S.doin == 1 && S.doout == 0 && !strcmp(S.method, "GET"), "no redirects, no caches, GET");
    CHECK(S.connect_to == 500 && S.read_to == 20000, "timeouts clamped %d/%d", S.connect_to, S.read_to);
    CHECK(S.in_closed == 1 && S.disconnected == 0, "success: stream closed, not disconnected");
    CHECK(S.attaches == 1 && S.detaches == 1, "attached and detached once");
    CHECK(!S.used_err, "input stream for 200");
    CHECK(!strcmp(resp.content_type, "application/octet-stream"), "content type");
    cnrboot_https_free(&resp);
    CHECK(resp.body == 0 && resp.body_len == 0, "freed");
    cnrboot_https_free(&resp);                     // idempotent
    // a second request: no second class setup, no second VM lookup
    int finds_before = g_nmethods;
    S.read_pos = 0; S.body_len = 10;
    CHECK(cnrboot_https_request(&r, &resp) == 0 && resp.body_len == 10 && g_nmethods == finds_before, "setup once");
    common_after("GET 2");
    cnrboot_https_free(&resp);
}

static void test_post(void) {
    reset();
    uint8_t b[31]; for (int i = 0; i < 31; i++) b[i] = (uint8_t)(0x40 + i);
    cnr_https_req r = req_get("https://synthetic-host.example/router/ServerCheck");
    r.method = "POST"; r.hdr_names = NP; r.hdr_values = VP; r.hdr_count = 3; r.body = b; r.body_len = 31;
    static const uint8_t ans[] = { 1, 2, 3 };
    S.body = ans; S.body_len = 3;
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == 0 && resp.body_len == 3, "POST ok (%d)", resp.error);
    common_after("POST");
    CHECK(S.doout == 1 && S.fixed_len_set && S.fixed_len == 31 && S.written_len == 31 && memcmp(S.written, b, 31) == 0 && S.out_closed == 1,
          "fixed-length body written exactly");
    CHECK(!strcmp(S.method, "POST") && S.nprops == 4 && !strcmp(S.props[2][0], "Content-Type") && !strcmp(S.props[3][1], "identity"), "POST headers");
    cnrboot_https_free(&resp);
}

static void test_error_streams(void) {
    reset();
    static const uint8_t eb[] = { 9, 9 };
    S.status = 401; S.err_body = eb; S.err_body_len = 2;
    cnr_https_req r = req_get(SYNTH_URL);
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == 0 && resp.status == 401 && resp.body_len == 2 && S.used_err, "401 from the error stream");
    common_after("401");
    cnrboot_https_free(&resp);
    reset();
    S.status = 404; S.err_null = 1;
    CHECK(cnrboot_https_request(&r, &resp) == 0 && resp.status == 404 && resp.body == 0, "404, null error stream");
    common_after("404");
    reset();
    S.status = 302; S.loc = "https://elsewhere.example/x"; S.err_null = 1;
    CHECK(cnrboot_https_request(&r, &resp) == 0 && resp.status == 302 && S.opens == 1 && !strcmp(resp.location, "https://elsewhere.example/x"),
          "302 returned with Location, one connection");
    common_after("302");
    cnrboot_https_free(&resp);
}

static void test_exception_paths(void) {
    static const struct { const char *at, *cls, *logged; int32_t want; int conn_open; } T[] = {
        { "<init>", "java/lang/SecurityException", "java.lang.SecurityException", CNR_HTTPS_E_JAVA, 0 },
        { "openConnection", "java/io/IOException", "java.io.IOException", CNR_HTTPS_E_IO, 0 },
        { "setRequestMethod", "java/lang/SecurityException", "java.lang.SecurityException", CNR_HTTPS_E_JAVA, 1 },
        { "setRequestProperty", "java/lang/OutOfMemoryError", "java.lang.OutOfMemoryError", CNR_HTTPS_E_JAVA, 1 },
        { "getResponseCode", "java/net/SocketTimeoutException", "java.net.SocketTimeoutException", CNR_HTTPS_E_TIMEOUT, 1 },
        { "getResponseCode", "javax/net/ssl/SSLHandshakeException", "javax.net.ssl.SSLHandshakeException", CNR_HTTPS_E_TLS, 1 },
        { "getResponseCode", "java/net/UnknownHostException", "java.net.UnknownHostException", CNR_HTTPS_E_CONNECT, 1 },
        { "getResponseCode", "java/net/ConnectException", "java.net.ConnectException", CNR_HTTPS_E_CONNECT, 1 },
        { "getResponseCode", "java/net/NoRouteToHostException", "java.net.NoRouteToHostException", CNR_HTTPS_E_CONNECT, 1 },
        { "getContentLengthLong", "java/io/IOException", "java.io.IOException", CNR_HTTPS_E_IO, 1 },
        { "getHeaderField", "java/io/IOException", "java.io.IOException", CNR_HTTPS_E_IO, 1 },
        { "getInputStream", "java/net/SocketTimeoutException", "java.net.SocketTimeoutException", CNR_HTTPS_E_TIMEOUT, 1 },
        { "read", "javax/net/ssl/SSLException", "javax.net.ssl.SSLException", CNR_HTTPS_E_TLS, 1 },
    };
    for (size_t i = 0; i < sizeof T / sizeof T[0]; i++) {
        reset();
        static const uint8_t body[] = { 1, 2, 3, 4 };
        S.body = body; S.body_len = 4; S.throw_at = T[i].at; S.throw_cls = T[i].cls;
        cnr_https_req r = req_get(SYNTH_URL);
        cnr_https_resp resp;
        int32_t rc = cnrboot_https_request(&r, &resp);
        char what[96]; snprintf(what, sizeof what, "throw at %s %s", T[i].at, T[i].cls);
        CHECK(rc == T[i].want && resp.error == rc && resp.body == 0, "%s: got %s", what, cnr_https_error_name(rc));
        common_after(what);
        CHECK(strstr(g_log, T[i].logged) != 0, "%s: class name logged", what);
        CHECK(S.disconnected == (T[i].conn_open ? 1 : 0), "%s: disconnected %d", what, S.disconnected);
        CHECK(S.attaches == 1 && S.detaches == 1, "%s: detached", what);
    }
    // POST body write failing
    reset();
    S.throw_at = "write"; S.throw_cls = "java/io/IOException";
    uint8_t b[4] = { 1, 2, 3, 4 };
    cnr_https_req r = req_get(SYNTH_URL); r.method = "POST"; r.hdr_names = NP; r.hdr_values = VP; r.hdr_count = 3; r.body = b; r.body_len = 4;
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_IO && S.disconnected == 1, "write failure");
    common_after("write failure");
}

static void test_loopback_echo_cleartext(void) {
    // checker C2: on the device the platform refuses cleartext (no networkSecurityConfig, targetSdk 36): expected
    // UnknownServiceException at connect -> E_IO, class name logged. The request properties are dumped first.
    reset();
    S.plain_conn = 1; S.throw_at = "getResponseCode"; S.throw_cls = "java/net/UnknownServiceException";
    cnr_https_req r = req_get("http://127.0.0.1:15030/cnr/bridge-echo");
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_IO, "echo -> E_IO (%d)", resp.error);
    common_after("echo");
    CHECK(strstr(g_log, "java.net.UnknownServiceException") != 0, "UnknownServiceException logged");
    CHECK(strstr(g_log, "bridge-echo request properties {User-Agent=[" UA "], X-Unity-Version=[2022.3.62f2c1], Accept-Encoding=[identity]}") != 0,
          "request properties dumped");
    // an https URL whose connection is not an HttpsURLConnection is refused before any configuration
    reset();
    S.plain_conn = 1;
    cnr_https_req h = req_get(SYNTH_URL);
    CHECK(cnrboot_https_request(&h, &resp) == CNR_HTTPS_E_JAVA && S.follow == 0 && S.nprops == 0 && S.method[0] == 0, "plain conn refused");
    common_after("plain conn");
}

static void test_utf_oom(void) {
    // GetStringUTFChars returning NULL means an OutOfMemoryError is pending: jx() (the class-name lookup of a thrown
    // exception) and the echo dump must clear it before the next JNI call (finish: disconnect / close).
    reset();
    S.utf_oom = 1; S.throw_at = "getResponseCode"; S.throw_cls = "java/net/SocketTimeoutException";
    cnr_https_req r = req_get(SYNTH_URL);
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_TIMEOUT && S.disconnected == 1, "utf oom in jx: still E_TIMEOUT (%d)", resp.error);
    common_after("utf oom in jx");
    CHECK(strstr(g_log, "getResponseCode threw ? -> ") != 0, "utf oom in jx: unknown class name logged");
    reset();
    S.utf_oom = 1; S.plain_conn = 1; S.throw_at = "getResponseCode"; S.throw_cls = "java/net/UnknownServiceException";
    cnr_https_req e = req_get("http://127.0.0.1:15030/cnr/bridge-echo");
    CHECK(cnrboot_https_request(&e, &resp) == CNR_HTTPS_E_IO, "utf oom in the echo dump: still E_IO (%d)", resp.error);
    common_after("utf oom in the echo dump");
    CHECK(strstr(g_log, "bridge-echo request properties") == 0, "utf oom in the echo dump: nothing dumped");
}

static void test_unavailable(void) {
    // a CookieHandler is installed: refuse to run (never touch a process-wide setting), for the whole process
    reset();
    S.cookie_present = 1;
    cnr_https_req r = req_get(SYNTH_URL);
    cnr_https_resp resp;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_UNAVAILABLE && cnrboot_https_state() == -1, "cookie handler -> unavailable");
    CHECK(strstr(g_log, "cookie handler present") != 0 && S.opens == 0 && S.url_news == 0, "logged, nothing sent");
    common_after("cookie");
    int calls = S.jni_calls, envs = S.getenvs;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_UNAVAILABLE && S.jni_calls == calls && S.getenvs == envs, "then no JNI at all");
    // no JavaVM
    reset();
    S.nvms = 0;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_UNAVAILABLE && cnrboot_https_state() == -1 && strstr(g_log, "no JavaVM"), "no VM");
    CHECK(S.getenvs == 0, "no GetEnv without a VM");
    reset();
    S.nvms = 2;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_UNAVAILABLE && strstr(g_log, "not exactly one JavaVM"), "two VMs");
    // a class missing: unavailable, the FindClass exception cleared
    reset();
    S.missing_class = "javax/net/ssl/HttpsURLConnection";
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_UNAVAILABLE && strstr(g_log, "class setup failed"), "class missing");
    common_after("class missing");
}

static void test_preattached_and_caps_and_marker(void) {
    // a thread that was already attached is never detached
    reset();
    S.attached = 1; S.preattached = 1;
    cnr_https_req r = req_get(SYNTH_URL);
    cnr_https_resp resp;
    S.err_null = 1; S.status = 204;
    CHECK(cnrboot_https_request(&r, &resp) == 0 && S.attaches == 0 && S.detaches == 0, "pre-attached thread kept attached");
    common_after("preattached");
    // declared length over the cap: refused without reading, disconnected
    reset();
    S.length = 2000; static const uint8_t body[10] = { 0 }; S.body = body; S.body_len = 10;
    r.max_resp = 1000;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_TOO_LARGE && S.reads == 0 && S.disconnected == 1, "declared too large");
    common_after("declared");
    // read past the cap
    reset();
    static uint8_t big[5000]; S.body = big; S.body_len = 5000; r.max_resp = 4096;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_TOO_LARGE && S.disconnected == 1, "read past the cap");
    common_after("cap");
    // the kill-switch marker: E_DISABLED with no JNI at all
    reset();
    char m[300]; snprintf(m, sizeof m, "%s/cnr_no_live_workshop", g_files);
    FILE *fp = fopen(m, "w"); if (fp) fclose(fp);
    r.max_resp = 1 << 20;
    CHECK(cnrboot_https_request(&r, &resp) == CNR_HTTPS_E_DISABLED && S.getenvs == 0 && S.jni_calls == 0, "marker -> E_DISABLED, no JNI");
    unlink(m);
    CHECK(cnrboot_https_request(&r, &resp) == 0, "marker removed -> works");
    common_after("after marker");
    cnrboot_https_free(&resp);
}

static void test_table(void) {
    const cnr_native_transport_v1 *t = cnrboot_https_transport();
    CHECK(t->abi == 1 && t->size == 32 && t->https_request == cnrboot_https_request && t->https_free == cnrboot_https_free
          && t->https_state == cnrboot_https_state, "transport table");
    cnrboot_https_free(0);
}

int main(int argc, char **argv) {
    install_fakes();
    snprintf(g_files, sizeof g_files, "%s/https-files", argc > 1 ? argv[1] : ".");
    mkdir(g_files, 0700);
    test_get();
    test_post();
    test_error_streams();
    test_exception_paths();
    test_loopback_echo_cleartext();
    test_utf_oom();
    test_unavailable();
    test_preattached_and_caps_and_marker();
    test_table();
    if (g_bad) { printf("https JNI host test FAILED\n"); return 1; }
    printf("https JNI host test passed (%d checks)\n", g_checks);
    return 0;
}
