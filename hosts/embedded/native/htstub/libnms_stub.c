/* Inert replacement for libnms.so (NetEase mobsec WatchMan). Static methods => 2nd arg jclass. */
#include <jni.h>
#define M(n) Java_com_netease_mobsec_xt_a_##n
JNIEXPORT jstring  JNICALL M(efb)(JNIEnv*e,jclass c){(void)c;return (*e)->NewStringUTF(e,"");}
JNIEXPORT jboolean JNICALL M(esp)(JNIEnv*e,jclass c){(void)e;(void)c;return JNI_FALSE;}
JNIEXPORT void     JNICALL M(ess)(JNIEnv*e,jclass c){(void)e;(void)c;}
JNIEXPORT jint     JNICALL JNI_OnLoad(JavaVM*vm,void*r){(void)vm;(void)r;return JNI_VERSION_1_6;}
