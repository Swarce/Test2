/* Inert replacement for libNetHTProtect.so — CNR offline preservation.
 * Exports the 13 com.netease.htprotect.factory.JNIFactory native methods (JNI by-name binding;
 * dex-verified names) as no-ops returning benign values, so System.loadLibrary + the Java delegate's
 * native calls succeed without running any detector/CRC/anti-debug/kill code. Instance methods => 2nd
 * arg is jobject. Benign returns: empty byte[] / empty string / 0 / void. The game's offline flow does
 * not consume these (local-save chain dead, ioctl offline-inert, token path unused for bots/LAN/P2P). */
#include <jni.h>
#define F(n) Java_com_netease_htprotect_factory_JNIFactory_##n
static jbyteArray emptyB(JNIEnv*e){ return (*e)->NewByteArray(e,0); }
static jstring    emptyS(JNIEnv*e){ return (*e)->NewStringUTF(e,""); }

JNIEXPORT jbyteArray JNICALL F(aebd1811194e82d9)(JNIEnv*e,jobject o){(void)o;return emptyB(e);}
JNIEXPORT jstring    JNICALL F(d0f149b4da6ec477)(JNIEnv*e,jobject o){(void)o;return emptyS(e);}
JNIEXPORT jstring    JNICALL F(d8f5300ec791da421)(JNIEnv*e,jobject o){(void)o;return emptyS(e);}
JNIEXPORT jbyteArray JNICALL F(e3aa07afb863c1kva)(JNIEnv*e,jobject o){(void)o;return emptyB(e);}
JNIEXPORT jstring    JNICALL F(e9edd62242ad7aecf)(JNIEnv*e,jobject o){(void)o;return emptyS(e);}
JNIEXPORT void       JNICALL F(f190da6241bff18bf)(JNIEnv*e,jobject o){(void)e;(void)o;}
JNIEXPORT void       JNICALL F(hccd63688a790ca65)(JNIEnv*e,jobject o){(void)e;(void)o;} /* INIT: no-op */
JNIEXPORT jbyteArray JNICALL F(r25d273c7ad4065c1)(JNIEnv*e,jobject o){(void)o;return emptyB(e);}
JNIEXPORT jbyteArray JNICALL F(r25d273c7ad4065c3)(JNIEnv*e,jobject o){(void)o;return emptyB(e);}
JNIEXPORT jstring    JNICALL F(r316e12523620efb7)(JNIEnv*e,jobject o){(void)o;return emptyS(e);}
JNIEXPORT jint       JNICALL F(t76euy9fu8bv485zh)(JNIEnv*e,jobject o){(void)e;(void)o;return 0;}
JNIEXPORT void       JNICALL F(u233ace17d63ca9e)(JNIEnv*e,jobject o){(void)e;(void)o;}
JNIEXPORT jstring    JNICALL F(w3facf96be4b4fd19)(JNIEnv*e,jobject o){(void)o;return emptyS(e);}
JNIEXPORT jint       JNICALL JNI_OnLoad(JavaVM*vm,void*r){(void)vm;(void)r;return JNI_VERSION_1_6;}
