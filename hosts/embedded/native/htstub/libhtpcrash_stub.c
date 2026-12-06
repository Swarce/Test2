/* Inert replacement for libhtpcrash.so (NetEase NIS crash reporter). Static methods => 2nd arg jclass. */
#include <jni.h>
#define H(n) Java_com_netease_htprotect_necrash_nis_crashreport_NativeHandler_##n
JNIEXPORT jint JNICALL H(nativeInit)(JNIEnv*e,jclass c){(void)e;(void)c;return 0;}
JNIEXPORT void JNICALL H(nativeNotifyJavaCrashed)(JNIEnv*e,jclass c){(void)e;(void)c;}
JNIEXPORT void JNICALL H(nativeTestCrash)(JNIEnv*e,jclass c){(void)e;(void)c;}
JNIEXPORT jint JNICALL JNI_OnLoad(JavaVM*vm,void*r){(void)vm;(void)r;return JNI_VERSION_1_6;}
