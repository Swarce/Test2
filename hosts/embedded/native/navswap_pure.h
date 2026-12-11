// navswap_pure.h -- the platform-free rules of the per-battle nav-mesh swap (embNAV2, design docs/design/navmesh.md
// "Nav-mesh swap"): remove the previous map's nav surface before the next battle's nav data is added, instead of keeping
// one AI map per app session. Included by mapsel_pure.h; host-tested by mapsel_selftest.c (the rules) and
// mapsel_hosttest.c (mapsel_nav.c's handler on fake engine functions). No game bytes: only addresses, instruction words
// and record offsets read with a disassembler (the expect words double as the build guard), and our own names.
//
// libunity.so of the player's build (Unity 2022.3.62f2, GNU build-id f1ffdb3a3a4ea748; ELF vaddrs, runtime address =
// load bias + vaddr; every word re-checked against the config split's libunity.so):
//   GetNavMeshManager 0x806B04   adrp x8,0x145e000; ldr x0,[x8,#0xd68]; ret   (the manager singleton)
//   NavMeshManager::UnloadData(mgr, int surfaceID) 0x80504C   the engine's own removal of one surface: crowd sync,
//                    sorted lookup (a missing id returns at 0x80519C: stale ids are no-ops), off-mesh links, RemoveTile for
//                    every tile ref, vector compaction (new end stored to mgr+0x100), NavMesh::RemoveSurface 0x81BA34
//   NavMeshData vtable 0x13845A8, slot 2 at 0x13845B8 = R_AARCH64_RELATIVE 0x836FF4 (MainThreadCleanup:
//                    GetNavMeshManager then PurgeData 0x80522C, which unloads every surface whose data* is this object;
//                    Unity runs it when a NavMeshData is destroyed, before the free)
//   surface vector   mgr+0xF8 begin / mgr+0x100 end (lookup 0x807C64: ldp x19,x23,[mgr+0xC0+0x38]), element 0x58
//                    (the /11 magic 0x2E8BA2E8BA2E8BA3 on (end-begin)>>3): id i32 @0, NavMeshData* @8, tile refs @0x10,
//                    tile count u64 @0x20, link refs @0x30, link count i32 @0x40 (UnloadData 0x8050AC..0x805158; data*
//                    compared by the PurgeData collector at 0x8051D0)
//   dtNavMesh surface table (cnr_diag witness only)  [mgr+0xA8]+0x38 begin / +0x40 end, element 0xE0, id i32 @0
//                    (RemoveSurface's erase 0x826F3C / lookup 0x827058)
//   NavMeshData m_NavMeshTiles  native+0x78 begin / +0x80 end, element 0x30 (LoadData 0x803B14 / 0x803BA4): the asset's
//                    tile count, logged next to the added surface's tile count
// libil2cpp (RVA): NavMesh::AddNavMeshData 0x6C68CEC (the hooked site, only caller 0x330AE94 inside LoadNavMeshScenes,
// which drops the returned NavMeshDataInstance at 0x330AE98) and NavMesh::AddNavMeshDataInternal 0x6C68DC4 (the icall
// wrapper: x0 = data, x1 overwritten, returns the surface id in w0; not hooked, so calling it cannot recurse). Both are
// clear at rest (disk word = memory word).
#ifndef CNR_NAVSWAP_PURE_H
#define CNR_NAVSWAP_PURE_H
#include <stdint.h>
#include <string.h>

// ---- swap state (one per app session) ----------------------------------------------------------------------------
#define NAV_UNKNOWN 0    // not resolved yet, or libunity verified but the AddNavMeshData hook not installed yet
#define NAV_READY   1    // libunity verified (build-id + words) and the AddNavMeshData hook installed: the swap runs
#define NAV_OFF    (-1)  // not verified, the hook not installed, or switched off by a start marker: stock add, one AI map per session (old rule)
#define NAV_FAILED (-2)  // a removal did not verify: latched for the session, the old rule pins the map still loaded
static inline const char *nav_state_name(int st) {
    return st == NAV_READY ? "ready" : st == NAV_OFF ? "off" : st == NAV_FAILED ? "failed" : "unknown";
}

// 1 = one AI map per app session (the old rule). A removal-capable session locks only after a failed removal.
// m_lock = files/cnr_nav_lock at the start (forces the old rule, beats everything); m_multi = files/cnr_mapsel_multi
// (no lock and no removal guarantee: the overlap test marker).
static inline int ms_nav_session_lock(int m_lock, int m_multi, int nav_state) {
    if (m_lock) return 1;
    if (nav_state == NAV_READY) return 0;
    return !m_multi;                // NAV_UNKNOWN / NAV_OFF / NAV_FAILED: the old rule
}

// ---- addresses and words -----------------------------------------------------------------------------------------
#define NAV_LU_BUILD_ID     "\xf1\xff\xdb\x3a\x3a\x4e\xa7\x48"
#define NAV_LU_BUILD_ID_LEN 8
#define NAV_LU_BUILD_ID_HEX "f1ffdb3a3a4ea748"
#define NAV_LU_GETMGR   0x806B04u
#define NAV_LU_UNLOAD   0x80504Cu
#define NAV_LU_SLOT2    0x836FF4u
#define NAV_LU_VTABLE   0x13845A8u
#define NAV_LU_VT_SLOT2 0x13845B8u    // NAV_LU_VTABLE + 2 * 8; holds bias + NAV_LU_SLOT2 after relocation
#define NAV_IL_ADDNAV          0x6C68CECULL   // NavMesh::AddNavMeshData (hook site; trace_targets.h row)
#define NAV_IL_ADDNAV_INTERNAL 0x6C68DC4ULL   // NavMesh::AddNavMeshDataInternal (called by the handler)

typedef struct { uint32_t vaddr; int n; uint32_t w[6]; const char *what; } nav_word_check_t;
// Every libunity word checked before the first call (any mismatch = NAV_OFF, the old rule).
static const nav_word_check_t NAV_LU_WORDS[] = {
    { 0x806B04u, 3, { 0x900062C8u, 0xF946B500u, 0xD65F03C0u }, "GetNavMeshManager" },
    { 0x80504Cu, 6, { 0xF81D0FFEu, 0xA90157F6u, 0xA9024FF4u, 0xB9000FE1u, 0xAA0003F3u, 0xF9404C00u }, "NavMeshManager::UnloadData" },
    { 0x836FF4u, 6, { 0xA9BF4FFEu, 0xAA0003F3u, 0x97FF3EC2u, 0xAA1303E1u, 0xA8C14FFEu, 0x17FF3889u }, "NavMeshData slot 2 (MainThreadCleanup)" },
    { 0x80522Cu, 4, { 0xD10103FFu, 0xA90257FEu, 0xA9034FF4u, 0x90FFCBA8u }, "NavMeshManager::PurgeData" },
    { 0x807C8Cu, 1, { 0xA943DC13u }, "surface vector begin/end at mgr+0xF8/+0x100 (lookup: ldp x19,x23,[x0,#0x38])" },
    { 0x805078u, 1, { 0xF9408268u }, "UnloadData: ldr x8,[x19,#0x100] (vector end)" },
    { 0x8051D0u, 1, { 0xF94006C8u }, "PurgeData collector: ldr x8,[x22,#0x8] (record data*)" },
    { 0x8051FCu, 1, { 0x910162D6u }, "PurgeData collector: add x22,x22,#0x58 (record stride)" },
    { 0x8050E0u, 1, { 0xF9401288u }, "UnloadData: ldr x8,[x20,#0x20] (record tile count)" },
    { 0x8050ACu, 1, { 0xB9404295u }, "UnloadData: ldr w21,[x20,#0x40] (record link count)" },
    { 0x803B14u, 1, { 0xA947A2A9u }, "LoadData: ldp x9,x8,[x21,#0x78] (m_NavMeshTiles)" },
    { 0x803BA4u, 1, { 0x9100C339u }, "LoadData: add x25,x25,#0x30 (tile stride)" },
    { 0x827080u, 1, { 0xA943DC13u }, "dtNavMesh surface lookup: ldp x19,x23,[x0,#0x38]" },
    { 0x826F7Cu, 1, { 0x91038288u }, "dtNavMesh surface erase: add x8,x20,#0xe0 (stride)" },
};
#define NAV_N_LU_WORDS ((int)(sizeof(NAV_LU_WORDS) / sizeof(NAV_LU_WORDS[0])))
// libil2cpp: AddNavMeshDataInternal's first four words (the last two pin its icall cache slot 0x7864D58).
static const uint32_t NAV_IL_ADDNAV_INTERNAL_WORDS[4] = { 0xF81E0FFEu, 0xA9014FF4u, 0x90005FF4u, 0xF946AE81u };

// ---- record layouts ----------------------------------------------------------------------------------------------
#define NAV_MGR_BEGIN   0xF8
#define NAV_MGR_END     0x100
#define NAV_MGR_DT      0xA8
#define NAV_REC_STRIDE  0x58
#define NAV_REC_ID      0x00
#define NAV_REC_DATA    0x08
#define NAV_REC_TILES   0x20
#define NAV_REC_LINKS   0x40
#define NAV_DT_BEGIN    0x38
#define NAV_DT_END      0x40
#define NAV_DT_STRIDE   0xE0
#define NAV_DATA_TILES_BEGIN 0x78
#define NAV_DATA_TILES_END   0x80
#define NAV_DATA_TILE_STRIDE 0x30
#define NAV_WRAPPER_PTR 0x10      // UnityEngine.Object.m_CachedPtr (the native object)
#define NAV_MAX_RECORDS 64        // more is treated as a corrupt table (unverified)
#define NAV_MAX_OURS    8         // surfaces this session added (normally one)

// Element count of a vector [begin, end) of `stride` bytes, or -1 when it cannot be a real table (end < begin, not a
// multiple of the stride, more than `max` elements, or a non-empty table at a null-ish address).
static inline int nav_vec_count(uint64_t begin, uint64_t end, uint32_t stride, int max) {
    if (end < begin || (end - begin) % stride) return -1;
    uint64_t n = (end - begin) / stride;
    if (n > (uint64_t)max) return -1;
    if (n && begin < 0x10000) return -1;
    return (int)n;
}
static inline int nav_table_count(uint64_t begin, uint64_t end) { return nav_vec_count(begin, end, NAV_REC_STRIDE, NAV_MAX_RECORDS); }

typedef struct { int32_t id; uint64_t data; uint64_t tiles; int32_t links; } nav_surf_t;
typedef struct { int ok; int n; nav_surf_t s[NAV_MAX_RECORDS]; } nav_table_t;
typedef struct { int32_t id; uint64_t native; int map; } nav_rec_t;

// Parse n records of the engine's surface vector (raw bytes, little-endian) into t (ok = 1).
static inline void nav_table_parse(const uint8_t *buf, int n, nav_table_t *t) {
    t->ok = 0; t->n = 0;
    if (n < 0 || n > NAV_MAX_RECORDS) return;
    for (int i = 0; i < n; i++) {
        const uint8_t *r = buf + (size_t)i * NAV_REC_STRIDE;
        memcpy(&t->s[i].id, r + NAV_REC_ID, 4);
        memcpy(&t->s[i].data, r + NAV_REC_DATA, 8);
        memcpy(&t->s[i].tiles, r + NAV_REC_TILES, 8);
        memcpy(&t->s[i].links, r + NAV_REC_LINKS, 4);
    }
    t->n = n; t->ok = 1;
}
static inline int nav_find_id(const nav_table_t *t, int32_t id) {
    for (int i = 0; t->ok && i < t->n; i++) if (t->s[i].id == id) return i;
    return -1;
}
static inline int nav_find_data(const nav_table_t *t, uint64_t data) {
    for (int i = 0; t->ok && data && i < t->n; i++) if (t->s[i].data == data) return i;
    return -1;
}
static inline int nav_rec_has_id(const nav_rec_t *rec, int nrec, int32_t id) {
    for (int i = 0; i < nrec; i++) if (rec[i].id == id) return 1;
    return 0;
}
static inline int nav_rec_has_native(const nav_rec_t *rec, int nrec, uint64_t p) {
    for (int i = 0; p && i < nrec; i++) if (rec[i].native == p) return 1;
    return 0;
}
// A surface of ours that must be gone before the add: its id is one we recorded (other than the kept one), or its data*
// is a native object we recorded (other than the incoming one, when that one is kept).
static inline int nav_is_leftover(const nav_surf_t *s, const nav_rec_t *rec, int nrec, int32_t keep_id, uint64_t keep_native) {
    if (keep_id && s->id == keep_id) return 0;
    if (nav_rec_has_id(rec, nrec, s->id)) return 1;
    return s->data != keep_native && nav_rec_has_native(rec, nrec, s->data);
}

// The plan at hook entry. keep_id: a recorded surface whose data* is the incoming native object (a repeat of the loaded
// map: keep it, add nothing). unload: recorded ids still in the table (except keep_id), for UnloadData; empty with
// slot2_only (files/cnr_nav_slot2), where slot2 lists their data pointers instead. stale: recorded ids no longer in the
// table (the stock teardown already released the bundle). unreadable: the table could not be read.
typedef struct {
    int unreadable;
    int32_t keep_id;
    int nunload; int32_t unload[NAV_MAX_OURS];
    int nslot2; uint64_t slot2[NAV_MAX_OURS];
    int stale;
} nav_plan_t;

// Distinct data pointers of the leftover surfaces in t (for slot 2 = PurgeData by data pointer). Returns the count.
static inline int nav_leftover_natives(const nav_table_t *t, const nav_rec_t *rec, int nrec, int32_t keep_id, uint64_t keep_native,
                                       uint64_t *out, int max) {
    int n = 0;
    for (int i = 0; t->ok && i < t->n; i++) {
        const nav_surf_t *s = &t->s[i];
        if (!nav_is_leftover(s, rec, nrec, keep_id, keep_native) || !s->data || s->data == keep_native) continue;
        int dup = 0;
        for (int j = 0; j < n; j++) dup |= out[j] == s->data;
        if (!dup && n < max) out[n++] = s->data;
    }
    return n;
}

static inline nav_plan_t nav_plan(const nav_table_t *t, const nav_rec_t *rec, int nrec, uint64_t native, int slot2_only) {
    nav_plan_t p;
    memset(&p, 0, sizeof p);
    if (!t->ok) { p.unreadable = 1; return p; }
    for (int i = 0; i < t->n && !p.keep_id; i++)
        if (native && t->s[i].data == native && t->s[i].id && nav_rec_has_id(rec, nrec, t->s[i].id)) p.keep_id = t->s[i].id;
    uint64_t keep_native = p.keep_id ? native : 0;
    for (int i = 0; i < nrec; i++) {
        if (rec[i].id == p.keep_id && p.keep_id) continue;
        if (nav_find_id(t, rec[i].id) < 0) { p.stale++; continue; }
        if (!slot2_only && p.nunload < NAV_MAX_OURS) p.unload[p.nunload++] = rec[i].id;
    }
    if (slot2_only) p.nslot2 = nav_leftover_natives(t, rec, nrec, p.keep_id, keep_native, p.slot2, NAV_MAX_OURS);
    return p;
}
// 1 when the table is readable and no leftover surface of ours is in it.
static inline int nav_clean(const nav_table_t *t, const nav_rec_t *rec, int nrec, int32_t keep_id, uint64_t keep_native) {
    if (!t->ok) return 0;
    for (int i = 0; i < t->n; i++) if (nav_is_leftover(&t->s[i], rec, nrec, keep_id, keep_native)) return 0;
    return 1;
}
// Number of leftover surfaces (for the failure line).
static inline int nav_leftovers(const nav_table_t *t, const nav_rec_t *rec, int nrec, int32_t keep_id, uint64_t keep_native) {
    int n = 0;
    for (int i = 0; t->ok && i < t->n; i++) n += nav_is_leftover(&t->s[i], rec, nrec, keep_id, keep_native);
    return n;
}
// The map whose nav is still loaded after a failed removal: the first recorded surface still in the table (by id or by
// data pointer), else the first record, else `fallback`.
static inline int nav_map_still_loaded(const nav_table_t *t, const nav_rec_t *rec, int nrec, int fallback) {
    for (int i = 0; i < nrec; i++) if (nav_find_id(t, rec[i].id) >= 0 || nav_find_data(t, rec[i].native) >= 0) return rec[i].map;
    return nrec ? rec[0].map : fallback;
}

// ---- build-id and word checks ------------------------------------------------------------------------------------
// The GNU build-id (NT_GNU_BUILD_ID = 3, owner "GNU") inside a PT_NOTE segment of n bytes. 0 and *id / *len on success.
static inline int nav_note_build_id(const uint8_t *p, size_t n, const uint8_t **id, size_t *len) {
    size_t o = 0;
    while (o + 12 <= n) {
        uint32_t namesz, descsz, type;
        memcpy(&namesz, p + o, 4); memcpy(&descsz, p + o + 4, 4); memcpy(&type, p + o + 8, 4);
        size_t nameoff = o + 12, nalign = ((size_t)namesz + 3) & ~(size_t)3, dalign = ((size_t)descsz + 3) & ~(size_t)3;
        if (namesz > n || descsz > n || nameoff + nalign + dalign > n) return -1;
        size_t descoff = nameoff + nalign;
        if (type == 3 && namesz == 4 && memcmp(p + nameoff, "GNU", 4) == 0) { *id = p + descoff; *len = descsz; return 0; }
        o = descoff + dalign;
    }
    return -1;
}
static inline int nav_build_id_ok(const uint8_t *note, size_t n) {
    const uint8_t *id = 0; size_t len = 0;
    return nav_note_build_id(note, n, &id, &len) == 0 && len == NAV_LU_BUILD_ID_LEN && memcmp(id, NAV_LU_BUILD_ID, len) == 0;
}
static inline int nav_words_eq(const uint32_t *got, const uint32_t *want, int n) {
    for (int i = 0; i < n; i++) if (got[i] != want[i]) return 0;
    return 1;
}
#endif
