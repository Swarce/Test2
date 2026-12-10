// https_bridge.c — libcnrboot's HTTPS bridge: Java's HttpsURLConnection over JNI (design DESIGN_ugc_official §L.2,
// checker LC.2 C1/C2/C11/C12). Our own code; no game data. ABI in https_bridge.h, the platform-free rules and the
// request driver in https_pure.h; this file is only the JNI implementation of the driver's cnr_http_ops.
//
// * JavaVM: libcnrboot is a DT_NEEDED dependency of libmain.so, so its JNI_OnLoad never runs (ART resolves JNI_OnLoad
//   in libmain). The VM is found lazily on the first request, never in the ELF constructor (the linker lock is held
//   there): dlopen("libnativehelper.so") + dlsym("JNI_GetCreatedJavaVMs") (an NDK system library from API 31), then
//   dlsym(RTLD_DEFAULT, ...); exactly one VM. Otherwise the bridge is UNAVAILABLE for the process, logged once.
// * Classes and method ids are resolved once (boot classes only: java.net / javax.net.ssl / java.io) and kept as
//   global refs. CookieHandler.getDefault() must be null, else the bridge refuses to run rather than touch a
//   process-wide setting the game might own.
// * Threads: attach per call (thread name cnr-https) and detach before returning; a thread that was already attached
//   is never detached. Each request runs inside PushLocalFrame/PopLocalFrame. After EVERY JNI call that can throw:
//   ExceptionCheck; on an exception ExceptionOccurred + ExceptionClear, map the class (https_pure.h), log only the
//   class name (the message can contain hosts and paths). No JNI call is ever made with an exception pending.
// * Per request: https only (the loopback self-check excepted), no redirects followed, no caches, the timeouts and the
//   fixed header set, Accept-Encoding identity, POST with fixed-length streaming, at most 4 in flight, the kill-switch
//   marker checked first. TLS is the platform's (Conscrypt, system trust store); there is no insecure mode.
// Device-confirmed (embLIVE1-3): the guest login and every official read of the live workshop went through it (69
// accepted reads in one embLIVE2 session). Paths those runs did not exercise (the kill-switch marker, the in-flight
// cap, the loopback self-check) are expected; to be confirmed on a device.

#ifndef CNR_HTTPS_HOSTTEST
#include <android/log.h>
#endif
#include <dlfcn.h>
#include <jni.h>
#include <pthread.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include "https_bridge.h"
#include "https_pure.h"

#ifndef LOGI
#define HTAG "CNRBOOT"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, HTAG, __VA_ARGS__)
#define LOGW(...) __android_log_print(ANDROID_LOG_WARN, HTAG, __VA_ARGS__)
#endif

#define CNR_DEFAULT_FILES "/data/data/com.joydo.minestrikenew/files"

typedef jint (*cnr_get_vms_t)(JavaVM **, jsize, jsize *);

// ---- process-wide state ------------------------------------------------------------------------
static pthread_mutex_t g_https_mu = PTHREAD_MUTEX_INITIALIZER;
static int g_https_state;            // 0 not tried, 1 ready, -1 unavailable (atomic reads)
static int g_https_inflight;
static JavaVM *g_vm;
static cnr_get_vms_t g_get_vms;      // NULL in the library (found by dlopen); the host test sets a fake
static char g_marker_int[512], g_marker_ext[512];
static int g_marker_ok, g_marker_set;

static struct {
    jclass url, http, https, input, output, cookie, object, klass;
    jclass exc[CNR_HTTPS_N_EXC];
    jmethodID url_init, url_open;
    jmethodID set_follow, set_caches, set_connect_to, set_read_to, set_doin, set_doout, set_method, set_prop;
    jmethodID get_props, set_fixed_len, get_out, get_in, get_err, get_code, get_len, get_field, disconnect;
    jmethodID in_read, in_close, out_write, out_close, cookie_default, obj_tostring, class_name;
} J;

// ---- marker -------------------------------------------------------------------------------------
void cnrboot_https_init(const char *files_dir) {
    pthread_mutex_lock(&g_https_mu);
    g_marker_ok = cnr_https_marker_paths(files_dir ? files_dir : CNR_DEFAULT_FILES, g_marker_int, sizeof g_marker_int,
                                         g_marker_ext, sizeof g_marker_ext);
    g_marker_set = 1;
    pthread_mutex_unlock(&g_https_mu);
}

// ---- per-request context ----------------------------------------------------------------------
typedef struct {
    JNIEnv *env;
    int attached_here, frame;
    jobject conn, in;
    jbyteArray chunk;
    jthrowable last_exc;
} cnr_jctx;

static int jctx_is_instance(void *p, int idx) {
    cnr_jctx *c = (cnr_jctx *)p;
    return J.exc[idx] && (*c->env)->IsInstanceOf(c->env, c->last_exc, J.exc[idx]);
}

// If an exception is pending: take it, clear it, map it, log its class name (never its message). 0 if none.
static int32_t jx(cnr_jctx *c, const char *step) {
    JNIEnv *env = c->env;
    if (!(*env)->ExceptionCheck(env)) return CNR_HTTPS_OK;
    jthrowable t = (*env)->ExceptionOccurred(env);
    (*env)->ExceptionClear(env);
    if (!t) return CNR_HTTPS_E_JAVA;
    c->last_exc = t;
    int32_t code = cnr_https_map_exception(jctx_is_instance, c);
    char name[128] = "?";
    if (J.klass && J.class_name) {
        jclass k = (*env)->GetObjectClass(env, t);
        jstring s = k ? (jstring)(*env)->CallObjectMethod(env, k, J.class_name) : 0;
        if ((*env)->ExceptionCheck(env)) { (*env)->ExceptionClear(env); s = 0; }
        if (s) {
            const char *u = (*env)->GetStringUTFChars(env, s, 0);
            if (u) { cnr_https_copy_header(name, sizeof name, u); (*env)->ReleaseStringUTFChars(env, s, u); }
            else if ((*env)->ExceptionCheck(env)) (*env)->ExceptionClear(env);   // OutOfMemoryError: never left pending
            (*env)->DeleteLocalRef(env, s);
        }
        if (k) (*env)->DeleteLocalRef(env, k);
    }
    LOGW("https: %s threw %s -> %s", step, name, cnr_https_error_name(code));
    c->last_exc = 0;
    (*env)->DeleteLocalRef(env, t);
    return code;
}

// ---- JavaVM discovery + one-time class setup ----------------------------------------------------
static int find_vm(const char **why) {
    cnr_get_vms_t get = g_get_vms;
    if (!get) {
        void *h = dlopen("libnativehelper.so", RTLD_NOW);
        if (h) get = (cnr_get_vms_t)dlsym(h, "JNI_GetCreatedJavaVMs");
        if (!get) get = (cnr_get_vms_t)dlsym(RTLD_DEFAULT, "JNI_GetCreatedJavaVMs");
    }
    if (!get) { *why = "JNI_GetCreatedJavaVMs not found"; return 0; }
    JavaVM *vms[2] = { 0, 0 };
    jsize n = 0;
    if (get(vms, 2, &n) != JNI_OK) { *why = "JNI_GetCreatedJavaVMs failed"; return 0; }
    if (n != 1 || !vms[0]) { *why = "not exactly one JavaVM"; return 0; }
    g_vm = vms[0];
    return 1;
}

static jclass gclass(JNIEnv *env, const char *name) {
    jclass l = (*env)->FindClass(env, name);
    if ((*env)->ExceptionCheck(env)) { (*env)->ExceptionClear(env); return 0; }
    if (!l) return 0;
    jclass g = (jclass)(*env)->NewGlobalRef(env, l);
    (*env)->DeleteLocalRef(env, l);
    return g;
}

static jmethodID mid(JNIEnv *env, jclass k, const char *name, const char *sig, int is_static) {
    if (!k) return 0;
    jmethodID m = is_static ? (*env)->GetStaticMethodID(env, k, name, sig) : (*env)->GetMethodID(env, k, name, sig);
    if ((*env)->ExceptionCheck(env)) { (*env)->ExceptionClear(env); return 0; }
    return m;
}

// Runs once, on the first attached thread, under g_https_mu. Returns 1 ready, 0 unavailable (why set).
static int setup_classes(JNIEnv *env, const char **why) {
    J.url = gclass(env, "java/net/URL");
    J.http = gclass(env, "java/net/HttpURLConnection");
    J.https = gclass(env, "javax/net/ssl/HttpsURLConnection");
    J.input = gclass(env, "java/io/InputStream");
    J.output = gclass(env, "java/io/OutputStream");
    J.cookie = gclass(env, "java/net/CookieHandler");
    J.object = gclass(env, "java/lang/Object");
    J.klass = gclass(env, "java/lang/Class");
    for (int i = 0; i < CNR_HTTPS_N_EXC; i++) J.exc[i] = gclass(env, CNR_HTTPS_EXC_MAP[i].jni_class);
    J.url_init = mid(env, J.url, "<init>", "(Ljava/lang/String;)V", 0);
    J.url_open = mid(env, J.url, "openConnection", "()Ljava/net/URLConnection;", 0);
    J.set_follow = mid(env, J.http, "setInstanceFollowRedirects", "(Z)V", 0);
    J.set_caches = mid(env, J.http, "setUseCaches", "(Z)V", 0);
    J.set_connect_to = mid(env, J.http, "setConnectTimeout", "(I)V", 0);
    J.set_read_to = mid(env, J.http, "setReadTimeout", "(I)V", 0);
    J.set_doin = mid(env, J.http, "setDoInput", "(Z)V", 0);
    J.set_doout = mid(env, J.http, "setDoOutput", "(Z)V", 0);
    J.set_method = mid(env, J.http, "setRequestMethod", "(Ljava/lang/String;)V", 0);
    J.set_prop = mid(env, J.http, "setRequestProperty", "(Ljava/lang/String;Ljava/lang/String;)V", 0);
    J.get_props = mid(env, J.http, "getRequestProperties", "()Ljava/util/Map;", 0);
    J.set_fixed_len = mid(env, J.http, "setFixedLengthStreamingMode", "(J)V", 0);
    J.get_out = mid(env, J.http, "getOutputStream", "()Ljava/io/OutputStream;", 0);
    J.get_in = mid(env, J.http, "getInputStream", "()Ljava/io/InputStream;", 0);
    J.get_err = mid(env, J.http, "getErrorStream", "()Ljava/io/InputStream;", 0);
    J.get_code = mid(env, J.http, "getResponseCode", "()I", 0);
    J.get_len = mid(env, J.http, "getContentLengthLong", "()J", 0);
    J.get_field = mid(env, J.http, "getHeaderField", "(Ljava/lang/String;)Ljava/lang/String;", 0);
    J.disconnect = mid(env, J.http, "disconnect", "()V", 0);
    J.in_read = mid(env, J.input, "read", "([BII)I", 0);
    J.in_close = mid(env, J.input, "close", "()V", 0);
    J.out_write = mid(env, J.output, "write", "([BII)V", 0);
    J.out_close = mid(env, J.output, "close", "()V", 0);
    J.cookie_default = mid(env, J.cookie, "getDefault", "()Ljava/net/CookieHandler;", 1);
    J.obj_tostring = mid(env, J.object, "toString", "()Ljava/lang/String;", 0);
    J.class_name = mid(env, J.klass, "getName", "()Ljava/lang/String;", 0);
    const jmethodID need[] = { J.url_init, J.url_open, J.set_follow, J.set_caches, J.set_connect_to, J.set_read_to,
        J.set_doin, J.set_doout, J.set_method, J.set_prop, J.get_props, J.set_fixed_len, J.get_out, J.get_in, J.get_err,
        J.get_code, J.get_len, J.get_field, J.disconnect, J.in_read, J.in_close, J.out_write, J.out_close,
        J.cookie_default, J.obj_tostring, J.class_name };
    if (!J.https) { *why = "class setup failed"; return 0; }
    for (size_t i = 0; i < sizeof need / sizeof need[0]; i++) if (!need[i]) { *why = "class setup failed"; return 0; }
    for (int i = 0; i < CNR_HTTPS_N_EXC; i++) if (!J.exc[i]) { *why = "class setup failed"; return 0; }
    jobject ch = (*env)->CallStaticObjectMethod(env, J.cookie, J.cookie_default);
    if ((*env)->ExceptionCheck(env)) { (*env)->ExceptionClear(env); *why = "CookieHandler check failed"; return 0; }
    if (ch) { (*env)->DeleteLocalRef(env, ch); *why = "cookie handler present"; return 0; }
    return 1;
}

// ---- cnr_http_ops over JNI ----------------------------------------------------------------------
static int j_marker(void *p) {
    (void)p;
    char in[sizeof g_marker_int], ex[sizeof g_marker_ext];
    int ok;
    pthread_mutex_lock(&g_https_mu);
    if (!g_marker_set) {   // boot.c always calls cnrboot_https_init first; this is only a safe default
        g_marker_ok = cnr_https_marker_paths(CNR_DEFAULT_FILES, g_marker_int, sizeof g_marker_int, g_marker_ext, sizeof g_marker_ext);
        g_marker_set = 1;
    }
    ok = g_marker_ok;
    memcpy(in, g_marker_int, sizeof in);
    memcpy(ex, g_marker_ext, sizeof ex);
    pthread_mutex_unlock(&g_https_mu);
    if (!ok) return 1; // no usable marker path: refuse rather than guess
    if (access(in, F_OK) == 0) return 1;
    if (ex[0] && access(ex, F_OK) == 0) return 1;
    return 0;
}

static int32_t j_begin(void *p) {
    cnr_jctx *c = (cnr_jctx *)p;
    if (__atomic_load_n(&g_https_state, __ATOMIC_ACQUIRE) < 0) return CNR_HTTPS_E_UNAVAILABLE;
    pthread_mutex_lock(&g_https_mu);
    if (g_https_state == 0 && !g_vm) {
        const char *why = 0;
        if (!find_vm(&why)) {
            __atomic_store_n(&g_https_state, -1, __ATOMIC_RELEASE);
            LOGW("https: no JavaVM (%s); live workshop off for this process", why);
        }
    }
    pthread_mutex_unlock(&g_https_mu);
    if (__atomic_load_n(&g_https_state, __ATOMIC_ACQUIRE) < 0 || !g_vm) return CNR_HTTPS_E_UNAVAILABLE;

    JNIEnv *env = 0;
    jint gr = (*g_vm)->GetEnv(g_vm, (void **)&env, JNI_VERSION_1_6);
    if (gr == JNI_EDETACHED) {
        JavaVMAttachArgs args = { JNI_VERSION_1_6, "cnr-https", 0 };
        if ((*g_vm)->AttachCurrentThread(g_vm, &env, &args) != JNI_OK || !env) return CNR_HTTPS_E_UNAVAILABLE;
        c->attached_here = 1;
    } else if (gr != JNI_OK || !env) return CNR_HTTPS_E_UNAVAILABLE;
    c->env = env;

    pthread_mutex_lock(&g_https_mu);
    if (g_https_state == 0) {
        const char *why = 0;
        if (setup_classes(env, &why)) {
            __atomic_store_n(&g_https_state, 1, __ATOMIC_RELEASE);
            LOGI("https: bridge ready");
        } else {
            __atomic_store_n(&g_https_state, -1, __ATOMIC_RELEASE);
            LOGW("https: bridge unavailable (%s); live workshop off for this process", why);
        }
    }
    pthread_mutex_unlock(&g_https_mu);
    if (__atomic_load_n(&g_https_state, __ATOMIC_ACQUIRE) != 1) goto unavailable;
    if ((*env)->PushLocalFrame(env, 64) != 0) {
        if ((*env)->ExceptionCheck(env)) (*env)->ExceptionClear(env);
        goto unavailable;
    }
    c->frame = 1;
    return CNR_HTTPS_OK;
unavailable:
    if (c->attached_here) { (*g_vm)->DetachCurrentThread(g_vm); c->attached_here = 0; }
    c->env = 0;
    return CNR_HTTPS_E_UNAVAILABLE;
}

static void j_end(void *p) {
    cnr_jctx *c = (cnr_jctx *)p;
    if (c->env && c->frame) { (*c->env)->PopLocalFrame(c->env, 0); c->frame = 0; }
    c->conn = c->in = 0; c->chunk = 0;
    if (c->attached_here) { (*g_vm)->DetachCurrentThread(g_vm); c->attached_here = 0; }
    c->env = 0;
}

static jstring jstr(cnr_jctx *c, const char *s, int32_t *rc) {
    jstring js = (*c->env)->NewStringUTF(c->env, s);
    *rc = jx(c, "NewStringUTF");
    if (!*rc && !js) *rc = CNR_HTTPS_E_JAVA;
    return js;
}

static int32_t j_open(void *p, const char *url, int loopback) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    jstring s = jstr(c, url, &rc);
    if (rc) return rc;
    jobject u = (*env)->NewObject(env, J.url, J.url_init, s);
    if ((rc = jx(c, "new URL"))) return rc;
    (*env)->DeleteLocalRef(env, s);
    if (!u) return CNR_HTTPS_E_JAVA;
    jobject conn = (*env)->CallObjectMethod(env, u, J.url_open);
    if ((rc = jx(c, "openConnection"))) return rc;
    (*env)->DeleteLocalRef(env, u);
    if (!conn) return CNR_HTTPS_E_JAVA;
    jclass want = loopback ? J.http : J.https;
    if (!(*env)->IsInstanceOf(env, conn, want)) {
        LOGW("https: openConnection did not return an %s; refused", loopback ? "HttpURLConnection" : "HttpsURLConnection");
        (*env)->DeleteLocalRef(env, conn);
        return CNR_HTTPS_E_JAVA;
    }
    c->conn = conn;
    return CNR_HTTPS_OK;
}

static int32_t j_configure(void *p, const char *method, uint32_t connect_ms, uint32_t read_ms) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_follow, JNI_FALSE);
    if ((rc = jx(c, "setInstanceFollowRedirects"))) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_caches, JNI_FALSE);
    if ((rc = jx(c, "setUseCaches"))) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_connect_to, (jint)connect_ms);
    if ((rc = jx(c, "setConnectTimeout"))) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_read_to, (jint)read_ms);
    if ((rc = jx(c, "setReadTimeout"))) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_doin, JNI_TRUE);
    if ((rc = jx(c, "setDoInput"))) return rc;
    jstring m = jstr(c, method, &rc);
    if (rc) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_method, m);
    if ((rc = jx(c, "setRequestMethod"))) return rc;
    (*env)->DeleteLocalRef(env, m);
    return CNR_HTTPS_OK;
}

static int32_t j_set_header(void *p, const char *name, const char *value) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    jstring n = jstr(c, name, &rc);
    if (rc) return rc;
    jstring v = jstr(c, value, &rc);
    if (rc) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_prop, n, v);
    if ((rc = jx(c, "setRequestProperty"))) return rc;
    (*env)->DeleteLocalRef(env, v);
    (*env)->DeleteLocalRef(env, n);
    return CNR_HTTPS_OK;
}

// Loopback self-check only (checker C2): what we set, as the platform reports it before connecting. The values are
// the fixed constants; no token or id is ever in this request.
static void j_debug_dump(void *p) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    jobject map = (*env)->CallObjectMethod(env, c->conn, J.get_props);
    if (jx(c, "getRequestProperties") || !map) return;
    jstring s = (jstring)(*env)->CallObjectMethod(env, map, J.obj_tostring);
    if (jx(c, "toString") || !s) return;
    const char *u = (*env)->GetStringUTFChars(env, s, 0);
    if (u) {
        char line[512];
        cnr_https_copy_header(line, sizeof line, u);
        LOGI("https: bridge-echo request properties %s", line);
        (*env)->ReleaseStringUTFChars(env, s, u);
    } else if ((*env)->ExceptionCheck(env)) {
        (*env)->ExceptionClear(env);                     // OutOfMemoryError: never left pending (the dump is optional)
    }
    (*env)->DeleteLocalRef(env, s);
    (*env)->DeleteLocalRef(env, map);
}

static int32_t j_write_body(void *p, const uint8_t *body, uint32_t len) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_doout, JNI_TRUE);
    if ((rc = jx(c, "setDoOutput"))) return rc;
    (*env)->CallVoidMethod(env, c->conn, J.set_fixed_len, (jlong)len);
    if ((rc = jx(c, "setFixedLengthStreamingMode"))) return rc;
    jobject out = (*env)->CallObjectMethod(env, c->conn, J.get_out);
    if ((rc = jx(c, "getOutputStream"))) return rc;
    if (!out) return CNR_HTTPS_E_JAVA;
    if (len > 0) {
        jbyteArray a = (*env)->NewByteArray(env, (jsize)len);
        if ((rc = jx(c, "NewByteArray"))) return rc;
        if (!a) return CNR_HTTPS_E_JAVA;
        (*env)->SetByteArrayRegion(env, a, 0, (jsize)len, (const jbyte *)body);
        if ((rc = jx(c, "SetByteArrayRegion"))) return rc;
        (*env)->CallVoidMethod(env, out, J.out_write, a, 0, (jint)len);
        if ((rc = jx(c, "OutputStream.write"))) return rc;
        (*env)->DeleteLocalRef(env, a);
    }
    (*env)->CallVoidMethod(env, out, J.out_close);
    if ((rc = jx(c, "OutputStream.close"))) return rc;
    (*env)->DeleteLocalRef(env, out);
    return CNR_HTTPS_OK;
}

static int32_t j_response(void *p, int32_t *status, int64_t *declared) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    jint code = (*env)->CallIntMethod(env, c->conn, J.get_code);
    if ((rc = jx(c, "getResponseCode"))) return rc;
    if (code < 0) return CNR_HTTPS_E_IO; // not a valid HTTP answer
    jlong len = (*env)->CallLongMethod(env, c->conn, J.get_len);
    if ((rc = jx(c, "getContentLengthLong"))) return rc;
    *status = (int32_t)code;
    *declared = (int64_t)len;
    return CNR_HTTPS_OK;
}

static int32_t j_header(void *p, const char *name, char *out, size_t cap) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    if (cap) out[0] = 0;
    jstring n = jstr(c, name, &rc);
    if (rc) return rc;
    jstring v = (jstring)(*env)->CallObjectMethod(env, c->conn, J.get_field, n);
    if ((rc = jx(c, "getHeaderField"))) return rc;
    (*env)->DeleteLocalRef(env, n);
    if (!v) return CNR_HTTPS_OK;
    const char *u = (*env)->GetStringUTFChars(env, v, 0);
    if (!u) { if ((rc = jx(c, "GetStringUTFChars"))) return rc; return CNR_HTTPS_E_JAVA; }
    cnr_https_copy_header(out, cap, u);
    (*env)->ReleaseStringUTFChars(env, v, u);
    (*env)->DeleteLocalRef(env, v);
    return CNR_HTTPS_OK;
}

static int32_t j_open_body(void *p, int error_stream, int *has_body) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    jobject in = (*env)->CallObjectMethod(env, c->conn, error_stream ? J.get_err : J.get_in);
    if ((rc = jx(c, error_stream ? "getErrorStream" : "getInputStream"))) return rc;
    *has_body = in != 0;
    c->in = in;
    if (in) {
        c->chunk = (*env)->NewByteArray(env, (jsize)CNR_HTTPS_CHUNK);
        if ((rc = jx(c, "NewByteArray"))) return rc;
        if (!c->chunk) return CNR_HTTPS_E_JAVA;
    }
    return CNR_HTTPS_OK;
}

static int32_t j_read(void *p, uint8_t *buf, uint32_t want, int32_t *got) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    int32_t rc;
    if (want > CNR_HTTPS_CHUNK) want = CNR_HTTPS_CHUNK;
    jint n = (*env)->CallIntMethod(env, c->in, J.in_read, c->chunk, 0, (jint)want);
    if ((rc = jx(c, "InputStream.read"))) return rc;
    if (n < 0) { *got = -1; return CNR_HTTPS_OK; }
    if ((uint32_t)n > want) return CNR_HTTPS_E_JAVA;
    if (n > 0) {
        (*env)->GetByteArrayRegion(env, c->chunk, 0, n, (jbyte *)buf);
        if ((rc = jx(c, "GetByteArrayRegion"))) return rc;
    }
    *got = (int32_t)n;
    return CNR_HTTPS_OK;
}

static void j_finish(void *p, int ok) {
    cnr_jctx *c = (cnr_jctx *)p;
    JNIEnv *env = c->env;
    if (c->in) {
        // closing the stream lets the platform reuse the TLS connection for the next preview
        (*env)->CallVoidMethod(env, c->in, J.in_close);
        if ((*env)->ExceptionCheck(env)) { (*env)->ExceptionClear(env); ok = 0; }
    }
    if (!ok && c->conn) {
        (*env)->CallVoidMethod(env, c->conn, J.disconnect);
        if ((*env)->ExceptionCheck(env)) (*env)->ExceptionClear(env);
    }
}

static const cnr_http_ops J_OPS = {
    j_marker, j_begin, j_end, j_open, j_configure, j_set_header, j_debug_dump, j_write_body, j_response, j_header,
    j_open_body, j_read, j_finish,
};

// ---- exports ------------------------------------------------------------------------------------
int32_t cnrboot_https_request(const cnr_https_req *req, cnr_https_resp *resp) {
    cnr_jctx c;
    memset(&c, 0, sizeof c);
    int32_t rc = cnr_https_drive(&J_OPS, &c, &g_https_inflight, req, resp);
    if (rc != CNR_HTTPS_OK && rc != CNR_HTTPS_E_BUSY && rc != CNR_HTTPS_E_DISABLED)
        LOGW("https: request -> %s (status %d)", cnr_https_error_name(rc), resp ? resp->status : 0);
    return rc;
}

void cnrboot_https_free(cnr_https_resp *resp) {
    if (!resp) return;
    free(resp->body);
    resp->body = 0;
    resp->body_len = 0;
}

int32_t cnrboot_https_state(void) { return __atomic_load_n(&g_https_state, __ATOMIC_ACQUIRE); }

static const cnr_native_transport_v1 G_TRANSPORT = {
    CNR_HTTPS_ABI, (uint32_t)sizeof(cnr_native_transport_v1), cnrboot_https_request, cnrboot_https_free, cnrboot_https_state,
};

const cnr_native_transport_v1 *cnrboot_https_transport(void) { return &G_TRANSPORT; }

_Static_assert(sizeof(cnr_https_req) == 72, "cnr_https_req layout is frozen (ABI 1)");
_Static_assert(offsetof(cnr_https_req, body) == 48 && offsetof(cnr_https_req, max_resp) == 68, "cnr_https_req layout");
_Static_assert(sizeof(cnr_https_resp) == 408, "cnr_https_resp layout is frozen (checker C12)");
_Static_assert(offsetof(cnr_https_resp, content_type) == 20 && offsetof(cnr_https_resp, content_encoding) == 116 &&
               offsetof(cnr_https_resp, location) == 148, "cnr_https_resp layout");
_Static_assert(sizeof(cnr_native_transport_v1) == 32, "cnr_native_transport_v1 layout");
