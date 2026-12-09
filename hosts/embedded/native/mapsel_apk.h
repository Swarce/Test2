// mapsel_apk.h -- read the nav-ready marker from an installed APK file (POSIX open/pread only, no zlib: the marker is
// Stored and the bundle/catalog are checked through the central directory alone). Used on the device by mapsel.c and
// on the build host by mapsel_selftest.c (synthetic APK; optionally a real patched APK given on the command line).
#ifndef CNR_MAPSEL_APK_H
#define CNR_MAPSEL_APK_H
#include <fcntl.h>
#include <stdlib.h>
#include <sys/stat.h>
#include <unistd.h>
#include "mapsel_pure.h"

enum { MS_APK_OK = 0, MS_APK_OPEN, MS_APK_NOT_ZIP, MS_APK_NO_MARKER, MS_APK_BAD_MARKER, MS_APK_MISMATCH };
static const char *const MS_APK_WHY[] = { "ok", "cannot open", "not a readable zip", "no marker (APK patched without the nav step)",
                                          "marker unreadable or malformed", "marker does not match the APK" };
#define MS_CD_MAX (32u << 20)

static inline int ms_pread_all(int fd, void *buf, size_t n, uint64_t off) {
    uint8_t *b = (uint8_t *)buf;
    while (n) {
        ssize_t r = pread(fd, b, n, (off_t)off);
        if (r <= 0) return -1;
        b += r; n -= (size_t)r; off += (uint64_t)r;
    }
    return 0;
}

// 0 = the marker is present, well-formed and matches the APK: *m holds it. Otherwise an MS_APK_* code; *detail gets
// the MS_MK_* reason for MS_APK_MISMATCH.
static inline int ms_apk_read_marker(const char *path, ms_marker_t *m, int *detail) {
    *detail = 0;
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) return MS_APK_OPEN;
    int rc = MS_APK_NOT_ZIP;
    uint8_t *tail = 0, *cd = 0;
    struct stat st;
    if (fstat(fd, &st) != 0 || st.st_size < 22) goto out;
    uint64_t size = (uint64_t)st.st_size;
    uint32_t tl = size < 65557 ? (uint32_t)size : 65557;   // EOCD (22) + the longest comment
    tail = (uint8_t *)malloc(tl);
    if (!tail || ms_pread_all(fd, tail, tl, size - tl)) goto out;
    ms_eocd_t e;
    if (ms_zip_eocd(tail, tl, size, &e) || e.cd_size > MS_CD_MAX) goto out;
    cd = (uint8_t *)malloc(e.cd_size ? e.cd_size : 1);
    if (!cd || ms_pread_all(fd, cd, e.cd_size, e.cd_off)) goto out;
    ms_zent_t z;
    int f = ms_zip_find(cd, e.cd_size, e.count, MS_MARKER_PATH, &z);
    if (f < 0) goto out;
    if (f == 0) { rc = MS_APK_NO_MARKER; goto out; }
    rc = MS_APK_BAD_MARKER;
    if (z.method != 0 || z.csize != z.usize || z.usize == 0 || z.usize > MS_MARKER_MAX || (z.flags & 1)) goto out;
    uint8_t lh[30];
    char txt[MS_MARKER_MAX];
    if (ms_pread_all(fd, lh, sizeof lh, z.local_off)) goto out;
    uint64_t at = ms_zip_data_off(lh, z.local_off);
    if (!at || at + z.usize > e.cd_off || ms_pread_all(fd, txt, z.usize, at)) goto out;
    if (ms_crc32(0, (const uint8_t *)txt, z.usize) != z.crc) goto out;
    if (ms_marker_parse(txt, (int)z.usize, m)) goto out;
    *detail = ms_marker_check(m, cd, e.cd_size, e.count);
    rc = *detail == MS_MK_OK ? MS_APK_OK : MS_APK_MISMATCH;
out:
    free(tail); free(cd);
    close(fd);
    return rc;
}
#endif
