// hns_bots.c -- hide and seek W1: bot roles, disguise, death rule, cleanup, seekers at the draw (design
// DESIGN_browser_hns_polish.md Part C W1 with the checker's K3.1/K3.2/K3.5, user decision of 2026-12-10: the stock random
// draw stays). #included by ai_hooks.c just before its install section, so it uses the Tier 3 helpers (klass checks,
// the per-bot table, the frame clock, Linecast, the kill switch) and hns.c's (local actor id, the role line). The rules
// are platform-free in hns_pure.h and host-tested by hns_selftest.c; this file is the device glue.
//
// Group "hns" of ai_hooks.c (installed after core, b2 and b3; off with files/cnr_no_hns, at install and at run time):
//   H_ROLE  NetworkLogic::SendHideNSeekModeAllocRoleRPC 0x331FB3C  enc  the draw's role calls: bots get their team here
//           (the stock RPC would reach nobody); the human's call runs stock. Slot shape 1 (`mov x4, sp` first): K3.1.
//   H_GST / H_GPOS / H_GID / H_GHT  NetworkCharacter::GetHideNSeek{State,BlockPosition,BlockID,HideTime}  enc
//           the bots' disguise interface (their PhotonPlayer properties do not exist); staged per hns_pure.h.
//   H_HBX   HitBox_Player::TakeDamage 0x320D840  enc  a hit on a bot's disguise also reaches AILogic::OnDamaged (T4a).
//   H_FAR   AILogic::FindFarTarget 0x322EA68  enc  (W2) PatrolState's goal: a tracked bot's own goal (H_CLOSE in core does
//           the same for SearchState), so the stock state machine walks it to its hiding spot / flee point / sweep point.
// And, inside the Tier 3 hooks (ai_hooks.c): H_EXEC skips AttackState for hiders and frozen seekers, H_CHK does the
// mode-7 targeting (hns_chk), H_DMG re-enables a hidden hider's agent before a lethal hit (hns_pre_dmg) and counts hits on a
// hidden bot's own hitbox (T4). The per-frame controller (hns_ctl_tick) runs from hns.c's set_CurPhase handler: the mode's
// Update calls set_CurPhase every frame on the master client, which offline is the local game.
//
// Managed calls happen only on the main thread, only on transitions (the role, a hide, an unhide, a death, a bot placed),
// never per frame per bot, and only after their first word read its decoded value (group sentinels). Every log line starts
// with `hns:`; they are functional (not behind cnr_diag) and rare. Expected; to be confirmed on a device.
//
// W2 (basic hider and seeker behaviour, hns_pure.h "W2"): hiders pick a covered spot away from the seekers, walk there
// and hide on arrival (at the latest 30 s into the hide phase where they stand), flee when damaged, found or (sometimes)
// when a seeker lingers close, and re-hide away from the seekers; bot seekers sweep the map in one sector each and
// engage what H_CHK / detection finds with the stock AttackState. SetDestination / SetSpeed are the only extra managed
// calls (on a goal change and every 2 s per walking bot, at most 3 per frame).

// ---- game methods (decoded first words checked by the group's sentinels) ----------------------------------------------
#define HNS_RVA_SETTEAM      0x32A1E6Cu   // NetworkCharacter::set_team(Team): +0xC8 = team, two EventCenter broadcasts
#define HNS_RVA_BECOMEBLOCK  0x34A6FC0u   // MapInterface::HiderBecomeBlock(UInt16, Vector3i) (static) -> NetworkAddBlock
#define HNS_RVA_BECOMEPLAYER 0x34A7030u   // MapInterface::HiderBecomePlayer(Vector3i) (static; removes only hider cells)
#define HNS_RVA_CANHIDE      0x34A775Cu   // MapInterface::CanHide(ref Vector3i) (static)
#define HNS_RVA_OFFX0Z       0x34AE308u   // MapInterface::get_NewMapEngineOffsetX0Z() (static) : Vector3
#define HNS_RVA_BLOCKIDS     0x34A72ECu   // MapInterface::GetHideNSeekBlockId() (static) : List<ushort> (once per match)
#define HNS_RVA_SETENABLED   0x6CD758Cu   // Behaviour.set_enabled(bool) (plain)
#define HNS_RVA_SETPOS       0x6CE6AE0u   // Transform.set_position(Vector3) (plain)
#define HNS_RVA_ARRNEW       0x2BF4474u   // il2cpp_array_new(klass, length) (export)
#define HNS_RVA_GCHNEW       0x2BF4C2Cu   // il2cpp_gchandle_new(obj, pinned) (export; strong)
#define HNS_RVA_CORLIB       0x2BF4454u   // il2cpp_get_corlib() (export)
#define HNS_RVA_CLSNAME      0x2BF44C4u   // il2cpp_class_from_name(image, ns, name) (export)
// SpawnPositionManager klass: .got slot -> metadata variable -> Il2CppClass* (AILogic::GetSpawnPosition 0x322DFBC/C0:
// adrp x8 ; ldr x8,[x8,#0xab8] ; ldr x8,[x8] ; ldr x8,[x8,#0xb8] ; ldr x0,[x8]); static mInstance at statics +0x0.
#define HNS_RVA_GOT_SPM      0x7304AB8u
#define HNS_SPM_SEEKERS      0x78         // SpawnPositionManager.seeker_Spawn (List<Transform>; hns_pure.h case 4's field)
#define HNS_SPM_HIDERS       0x80         // SpawnPositionManager.hider_Spawn (case 5's field, `ldr x1,[x19,#0x80]`)
#define HNS_BIRTHS_MAX       64
#define HNS_NC_TEAM          0xC8         // NetworkCharacter._team (set_team 0x32A1ED4 ldrb w8,[x20,#0xc8])
#define HNS_DEA_SIZE         0x60         // DamageEventArgs (passed by reference to a caller copy)

typedef void     (*hns_fn_setteam)(void *nc, uint32_t team, const void *mi);
typedef void     (*hns_fn_block)(uint32_t id, uint64_t xy, uint64_t z, const void *mi);
typedef void     (*hns_fn_player)(uint64_t xy, uint64_t z, const void *mi);
typedef uint32_t (*hns_fn_canhide)(int32_t *cell, const void *mi);
typedef t3_v3    (*hns_fn_off)(const void *mi);
typedef void    *(*hns_fn_list)(const void *mi);
typedef void     (*hns_fn_setb)(void *obj, uint8_t on, const void *mi);
typedef void    *(*hns_fn_arrnew)(void *klass, uintptr_t len);
typedef uint32_t (*hns_fn_gchnew)(void *obj, uint8_t pinned);
typedef void    *(*hns_fn_corlib)(void);
typedef void    *(*hns_fn_clsname)(void *image, const char *ns, const char *name);
// hooked prototypes (originals only through the trampolines)
typedef void     (*hns_fn_role)(void *target, uint32_t hider, const void *mi);
typedef int32_t  (*hns_fn_geti)(void *nc, const void *mi);
typedef void    *(*hns_fn_getp)(void *nc, const void *mi);
typedef void     (*hns_fn_hbx)(void *hb, const uint8_t *args, const void *mi);
static hns_fn_role o_role;
static hns_fn_geti o_gst, o_gid, o_ght;
static hns_fn_getp o_gpos;
static hns_fn_hbx  o_hbx;
static t3_fn_closest o_far;              // H_FAR: AILogic::FindFarTarget (same prototype as FindClosetTarget)

static volatile int g_hns_w1;            // group "hns" installed and not disabled (set by the group install)
static hns_tab_t g_hns_tab;              // main thread only (H_ROLE, the controller, the hooks' lookups)
static int32_t g_hns_frame;              // Time.frameCount of the last controller tick (getters stage against it)
static float g_hns_now;                  // Time.time of the last controller tick
static int g_hns_ctl_phase = -1;         // the phase the controller last acted on
static float g_hns_t2;                   // Time.time of the edge into phase 2 (0 = not yet this match)
static uintptr_t g_hns_human;            // the human's NetworkCharacter (seen by H_ROLE's forward path), compare first
static uintptr_t g_hns_human_native;
static uint16_t g_hns_blocks[64];
static int g_hns_nblocks = -1;           // -1 = not read this match
static uintptr_t g_hns_byte_klass;
static int g_hns_seek_k;                 // seekers placed this match (seeker-birth index)
static int g_hns_hide_k;                 // hiders moved at the draw this match (hider-birth index)
static float g_hns_sb[HNS_BIRTHS_MAX][3], g_hns_hb[HNS_BIRTHS_MAX][3];   // seeker / hider birth positions, read once per match
static int g_hns_nsb = -1, g_hns_nhb = -1;   // -1 = not read this match
static int g_hns_off_done;               // the run-time-off restore pass ran this match
static hns_lc_t g_hns_lc = { INT32_MIN, 0 };   // Linecast budget (detection + targeting) per frame (hns_pure.h)
static volatile int g_hns_fwd;           // 1 while H_HBX forwards to AILogic::OnDamaged (H_DMG tells the two paths apart)
static int g_hns_cleaned;                // cleanup done for this match's round end
static uint32_t g_hns_st_bots, g_hns_st_hide, g_hns_st_hide_fail, g_hns_st_found, g_hns_st_death, g_hns_st_t4fwd,
                g_hns_st_t4body, g_hns_st_warp, g_hns_st_acq, g_hns_st_clean, g_hns_st_offmesh, g_hns_st_hmove;
static int g_hns_once_noai, g_hns_lines_t4, g_hns_lines_body, g_hns_lines_offmesh;
// W2: the candidate points (nav points + hider births, read once per match), the sweep sectors, T4b, counters
static float g_hns_pts[HNS_PTS_MAX][3];
static uint8_t g_hns_pts_birth[HNS_PTS_MAX];
static int16_t g_hns_pts_sec[HNS_PTS_MAX];
static int g_hns_npts = -1;              // -1 = not read this match
static int g_hns_nsec;                   // sectors made at the edge into phase 3 (0 = not yet)
static int g_hns_sweep_k;                // seekers given a sector so far (the next one gets k % nsec)
static int g_hns_t4b_on;                 // a bot seeker targets the hidden human (risk T4b), waiting for the verdict
static float g_hns_t4b_t0, g_hns_t4b_cool;
static int32_t g_hns_t4b_hp0, g_hns_t4b_by;
static uint32_t g_hns_st_spot, g_hns_st_nospot, g_hns_st_arrive, g_hns_st_stuck, g_hns_st_hid_spot, g_hns_st_hid_here,
                g_hns_st_flee[4], g_hns_st_swept, g_hns_st_sweep_stuck, g_hns_st_hdet, g_hns_st_t4b_hit, g_hns_st_t4b_none,
                g_hns_st_dest, g_hns_st_goal_ans, g_hns_st_look;
// N2 (fair seekers against a disguised human, hns_pure.h): the human's motion / shot / found record, its last HP sample and
// disguise level, counters per detection reason and per acquisition kind, seeker hits and other damage, log line caps.
static hns_human_t g_hns_hm;
static float g_hns_hm_next;              // next human sample (Time.time)
static int32_t g_hns_hhp = -1;           // the human's HP at the last sample (-1 = none)
static int g_hns_hhp_lvl = -1;           // its disguise level then (-1 = not a hider)
static uint32_t g_hns_st_hdet_why[4], g_hns_st_hacq[5], g_hns_st_hdmg_other;
static uint32_t g_hns_st_hit_undis;      // bot seeker hits on the human hider without a disguise (not T4b, review N2-R3)
static uint32_t g_hns_st_hacq_t3[2];     // human acquisitions through Tier 3's own switches: [0] B5 re-pick, [1] hearing
static int g_hns_lines_hdet, g_hns_lines_t4b;
// N3: found picks that extended the window on a tell, lapses (lost again), seekers that let go / kept it, log line cap
static uint32_t g_hns_st_found_tell, g_hns_st_lapse, g_hns_st_letgo, g_hns_st_letgo_kept;
// N3 review: lost windows closed by an undisguised sample, let-gos held back for a seeker the human had just hurt
static uint32_t g_hns_st_unfind, g_hns_st_hurt_keep;
static int g_hns_lines_lost, g_hns_once_nosearch;
static int32_t g_hns_hraw_st = INT32_MIN, g_hns_hraw_bid = INT32_MIN;   // the human hider's raw state / block id last logged
static int g_hns_lines_hstate;
static t3_klass_t K_PATROL = { "", "PatrolState", 0 };   // global namespace, as AttackState / SearchState
static uintptr_t g_hns_attack_klass, g_hns_search_klass;
static int g_hns_lines_spot, g_hns_lines_flee, g_hns_lines_stuck;

// ---- small helpers ----------------------------------------------------------------------------------------------------
static inline int hns_main(void) { return g_t3_main_tid && gettid() == g_t3_main_tid; }
static inline int hns_live(void) { return g_hns_w1 && !g_t3_kill; }
static int hns_w1_live(void) { return hns_live(); }   // hns.c's draw line (declared there)
// The character behind an entry is still the one the draw saw (Unity object alive, same native object).
static int hns_nc_ok(const hns_bot_t *b) {
    uintptr_t nat = 0;
    if (!b->nc || safe_read(b->nc + UO_CACHED, &nat, 8)) return 0;
    return nat && nat == b->nc_native;
}
// The bot's AILogic through the Tier 3 table (every bot has run AILogic.Update long before the draw), re-checked.
static void *hns_ai_of(hns_bot_t *b) {
    if (b->ai) {
        void *ai = (void *)b->ai;
        if (t3_is(ai, &K_AILOGIC) && t3_alive(ai) && T3_RD(uintptr_t, ai, AI_NC) == b->nc) return ai;
        b->ai = 0;
    }
    for (int i = 0; i < T3_MAX; i++) {
        t3_bot_t *e = &g_t3_bots[i];
        if (!e->ai || (uintptr_t)e->nc != b->nc) continue;
        if (!t3_is(e->ai, &K_AILOGIC) || !t3_alive(e->ai) || T3_RD(uintptr_t, e->ai, AI_NC) != b->nc) continue;
        b->ai = (uintptr_t)e->ai;
        return e->ai;
    }
    return 0;
}
static uintptr_t hns_human_nc(void);           // W2 (below)
static int hns_human_disguise(uintptr_t hu);    // N2 (below)
static void hns_human_detect(hns_bot_t *s, int why, float d, int lvl);
static void hns_human_picked(hns_bot_t *s, int acq, float d, int lvl);   // N3 (below)
static int32_t hns_human_hp(uintptr_t hu);
static t3_v3 hns_nc_pos(uintptr_t nc) { return t3_alive((void *)nc) ? t3_pos((void *)nc) : t3v(0, 0, 0); }
// The point 0.6 m in front of a hider's cell, towards the seeker: the end of an eye line that the hider's own block does
// not cut (detection, and the in-view line to a hidden human, review N2-R3).
static t3_v3 hns_front_of(t3_v3 hp, t3_v3 me) {
    float dx = me.x - hp.x, dz = me.z - hp.z, l = sqrtf(dx * dx + dz * dz);
    return l > 0.01f ? t3v(hp.x + dx / l * 0.6f, hp.y, hp.z + dz / l * 0.6f) : hp;
}
static void hns_set_team(hns_bot_t *b, int team) {
    T3C(hns_fn_setteam, HNS_RVA_SETTEAM)((void *)b->nc, (uint32_t)team, 0);
    uint8_t now = 0;
    safe_read(b->nc + HNS_NC_TEAM, &now, 1);
    if (now != team) LOGW("hns: set_team(%d) on bot pid=%d left team %d (IFix patch?)", team, (int)b->pid, now);
}
// The disguise block ids of the loaded map (MapInterface::GetHideNSeekBlockId: the distinct valid ids the map uses, the
// list the human's picker shows), read once per match.
static uint16_t hns_pick_block(void) {
    if (g_hns_nblocks < 0) {
        g_hns_nblocks = 0;
        uintptr_t list = (uintptr_t)T3C(hns_fn_list, HNS_RVA_BLOCKIDS)(0), items = 0;
        int32_t size = 0;
        if (list && !hns_ptr(list + 0x10, &items) && !safe_read(list + 0x18, &size, 4) && size > 0) {
            int n = size < 64 ? size : 64;
            uint16_t ids[64];
            if (!safe_read(items + 0x20, ids, (size_t)n * 2))
                for (int i = 0; i < n; i++) if (ids[i]) g_hns_blocks[g_hns_nblocks++] = ids[i];
        }
        LOGI("hns: %d disguise block id(s) on this map (GetHideNSeekBlockId: %d)", g_hns_nblocks, (int)size);
    }
    if (g_hns_nblocks <= 0) return 0;
    int k = (int)t3_rand(0.f, (float)g_hns_nblocks);
    return g_hns_blocks[k < g_hns_nblocks ? k : g_hns_nblocks - 1];
}
// The bot's GetHideNSeekBlockPosition answer: a byte[3] of its own, kept alive by a strong GC handle until the reset.
static void hns_pos_array(hns_bot_t *b) {
    if (b->pos_arr) return;
    if (!g_hns_byte_klass) {
        void *img = T3C(hns_fn_corlib, HNS_RVA_CORLIB)();
        if (img) g_hns_byte_klass = (uintptr_t)T3C(hns_fn_clsname, HNS_RVA_CLSNAME)(img, "System", "Byte");
        if (!g_hns_byte_klass) { LOGW("hns: System.Byte class not found; bot hiders cannot hide"); return; }
    }
    void *arr = T3C(hns_fn_arrnew, HNS_RVA_ARRNEW)((void *)g_hns_byte_klass, 3);
    if (!arr) return;
    uint32_t h = T3C(hns_fn_gchnew, HNS_RVA_GCHNEW)(arr, 0);
    if (!h) return;
    b->pos_arr = (uintptr_t)arr; b->pos_gch = h;
}
static void hns_agent(hns_bot_t *b, int on, const char *why) {
    void *ai = hns_ai_of(b);
    if (!ai) return;
    void *agent = T3_RD(void *, ai, AI_AGENT);
    if (!t3_alive(agent)) return;
    T3C(hns_fn_setb, HNS_RVA_SETENABLED)(agent, on ? 1 : 0, 0);
    b->frozen = on ? 0 : 1;
    (void)why;
}
static void hns_remove_cell(const int32_t c[3]) {
    uint64_t xy = (uint64_t)(uint32_t)c[0] | ((uint64_t)(uint32_t)c[1] << 32);
    T3C(hns_fn_player, HNS_RVA_BECOMEPLAYER)(xy, (uint64_t)(uint32_t)c[2], 0);
}
static void hns_do_unhide(hns_bot_t *b, int why) {
    int32_t cell[3]; memcpy(cell, b->cell, sizeof cell);
    int had = hns_unhide(b, why, g_hns_frame, g_hns_now);
    if (had) hns_remove_cell(cell);
    if (why == HNS_UNHIDE_FLUSH && b->frozen) hns_agent(b, 1, "found");
    LOGI("hns: unhide bot=%d why=%s cell=%d,%d,%d%s", (int)b->pid, hns_unhide_name(why), (int)cell[0], (int)cell[1], (int)cell[2],
         had ? "" : " (no voxel)");
}

// ---- H_ROLE --------------------------------------------------------------------------------------------------------
// (target, hider, mi, x3 = junk, x4 = the entry sp, written by the slot's `mov x4, sp`); lr = the draw's return address.
static void h_role(void *target, uint32_t hider_w, const void *mi, uintptr_t x3, uintptr_t sp) {
    (void)x3;
    uintptr_t ra = (uintptr_t)__builtin_return_address(0);
    int hider = (int)(hider_w & 1);
    int32_t local = hns_local_id();
    hns_note_role((uintptr_t)target, hider, local);
    if (!hns_live() || !t3_main()) { o_role(target, hider_w, mi); return; }
    int caller = hns_role_caller((uint64_t)(ra - g_t3_base));
    uintptr_t nc = 0;
    int nc_ok = caller >= 0 && safe_read(sp + HNS_ROLE_NC_SP, &nc, 8) == 0 && t3_is((void *)nc, &K_NETCHAR) && t3_alive((void *)nc);
    int is_ai = nc_ok && T3_RD(uint8_t, nc, NC_ISAI) != 0;
    int32_t tid = -1;
    if (target) safe_read((uintptr_t)target + HNS_PP_ID, &tid, 4);
    int act = hns_role_action(caller, hider, nc_ok, is_ai, target && local >= 0 && tid == local);
    if (nc_ok && !is_ai) { g_hns_human = nc; g_hns_human_native = T3_RD(uintptr_t, nc, UO_CACHED); }
    if (act == HNS_RA_FORWARD) {
        if (caller < 0) LOGW("hns: role call from rva %#llx (not the draw): stock", (unsigned long long)(ra - g_t3_base));
        o_role(target, hider_w, mi);
        return;
    }
    int32_t pid = T3_RD(int32_t, nc, NC_PID);
    int32_t f = T3C(t3_fn_i, T3_RVA_FRAMECOUNT)(0);
    uint16_t block = hider ? hns_pick_block() : 0;
    int i = hns_tab_role(&g_hns_tab, nc, T3_RD(uintptr_t, nc, UO_CACHED), pid, hider ? HNS_TEAM_HIDER : HNS_TEAM_SEEKER, block, f);
    if (i < 0) { LOGW("hns: bot table full; bot pid=%d keeps team 1", (int)pid); if (act == HNS_RA_BOT_AND_FORWARD) o_role(target, hider_w, mi); return; }
    hns_bot_t *b = &g_hns_tab.b[i];
    hns_set_team(b, hns_team(b));
    if (hider) hns_pos_array(b);
    g_hns_st_bots++;
    LOGI("hns: role nc=%p pid=%d ai=1 %s block=%d%s", (void *)nc, (int)pid, hider ? "hider" : "seeker", (int)b->block,
         act == HNS_RA_BOT_AND_FORWARD ? " (its id is the local actor id: the stock RPC gives the human the same role)" : "");
    if (act == HNS_RA_BOT_AND_FORWARD) o_role(target, hider_w, mi);
}

// ---- the getters ------------------------------------------------------------------------------------------------------
static int hns_getter_entry(void *nc) {
    if (!g_hns_tab.n || !hns_live() || !nc || !hns_main()) return -1;
    if (!T3_RD(uint8_t, nc, NC_ISAI)) return -1;    // nc: the getter's live `this` (callers null-check it)
    return hns_tab_find(&g_hns_tab, (uintptr_t)nc);
}
static int32_t h_gst(void *nc, const void *mi) {
    int i = hns_getter_entry(nc);
    return i < 0 ? o_gst(nc, mi) : hns_get_state(&g_hns_tab.b[i], g_hns_frame);
}
static void *h_gpos(void *nc, const void *mi) {
    int i = hns_getter_entry(nc);
    if (i < 0) return o_gpos(nc, mi);
    const hns_bot_t *b = &g_hns_tab.b[i];
    return b->placed && b->pos_arr ? (void *)b->pos_arr : o_gpos(nc, mi);
}
static int32_t h_gid(void *nc, const void *mi) {
    int i = hns_getter_entry(nc);
    return i < 0 ? o_gid(nc, mi) : hns_get_block(&g_hns_tab.b[i], g_hns_frame);
}
static int32_t h_ght(void *nc, const void *mi) {
    int i = hns_getter_entry(nc);
    return i < 0 ? o_ght(nc, mi) : hns_get_hidetime(&g_hns_tab.b[i], g_hns_now);
}

// ---- H_HBX (T4a) ------------------------------------------------------------------------------------------------------
static void h_hbx(void *hb, const uint8_t *args, const void *mi) {
    int i = -1; void *nc = 0;
    if (g_hns_tab.n && hns_live() && hb && args && hns_main()) {
        nc = T3_RD(void *, hb, HNS_HBX_NC);         // hb: the live `this`
        if (t3_is(nc, &K_NETCHAR) && t3_alive(nc) && T3_RD(uint8_t, nc, NC_ISAI)) i = hns_tab_find(&g_hns_tab, (uintptr_t)nc);
    }
    uint8_t copy[HNS_DEA_SIZE];
    if (i >= 0) memcpy(copy, args, sizeof copy);
    o_hbx(hb, args, mi);                             // stock: hit effects, NetworkCharacter.OnDamaged (no AILogic)
    if (i < 0) return;
    hns_bot_t *b = &g_hns_tab.b[i];
    if (!b->used || b->nc != (uintptr_t)nc || !hns_nc_ok(b)) return;
    void *ai = hns_ai_of(b);
    if (!ai) {
        if (!g_hns_once_noai++) LOGW("hns: T4a: disguise hit on bot pid=%d but its AILogic is unknown: not forwarded", (int)b->pid);
        return;
    }
    int32_t hp0 = T3_RD(int32_t, nc, NC_HP), dmg = 0;
    memcpy(&dmg, copy + DEA_DMG, 4);
    int hidden = hns_get_state(b, g_hns_frame);
    g_hns_fwd = 1;
    T3C(t3_fn_dmg, T3_RVA_ONDMG)(ai, copy, 0);       // the hooked entry: H_DMG, then the stock AILogic.OnDamaged
    g_hns_fwd = 0;
    int32_t hp1 = t3_alive(nc) ? T3_RD(int32_t, nc, NC_HP) : -1;
    g_hns_st_t4fwd++;
    if (++g_hns_lines_t4 <= 8)
        LOGI("hns: T4a disguise hit: bot pid=%d %s dmg=%d hp %d->%d (HitBox_Player -> forwarded to AILogic.OnDamaged)", (int)b->pid,
             hidden ? "hidden" : "disguised, moving", (int)dmg, (int)hp0, (int)hp1);
}

// ---- inside the Tier 3 hooks ------------------------------------------------------------------------------------------
static hns_bot_t *hns_entry_of_ai(void *ai) {
    if (!g_hns_tab.n || !hns_live() || !ai || !hns_main()) return 0;
    if (!t3_is(ai, &K_AILOGIC) || !t3_alive(ai)) return 0;
    int i = hns_tab_find(&g_hns_tab, T3_RD(uintptr_t, ai, AI_NC));
    return i < 0 ? 0 : &g_hns_tab.b[i];
}
// H_EXEC: 1 = skip AttackState::Execute this frame.
static int hns_exec_skip_ai(void *ai) { return hns_exec_skip(hns_entry_of_ai(ai)); }
// H_DMG, before the stock OnDamaged: a hidden (frozen) hider about to die gets its agent back, so the stock death path's
// NavMeshAgent.ResetPath (0x3230DE4) runs on an active agent; and the T4 breadcrumb for a hit through the bot's own body.
static void hns_pre_dmg(void *ai, const uint8_t *a) {
    hns_bot_t *b = hns_entry_of_ai(ai);
    if (!b || !a || !hns_nc_ok(b)) return;
    int hidden = hns_get_state(b, g_hns_frame);
    if (hidden && !g_hns_fwd) {
        g_hns_st_t4body++;
        if (++g_hns_lines_body <= 4) LOGI("hns: T4 hidden bot pid=%d hit through its own hitbox (the body is still exposed)", (int)b->pid);
    }
    int32_t hp = T3_RD(int32_t, b->nc, NC_HP), dmg = T3_RD(int32_t, a, DEA_DMG);
    if (b->frozen && dmg > 0 && hp > 0 && hp - dmg <= 0) hns_agent(b, 1, "lethal hit");
    if (hns_is_hider(b) && g_hns_ctl_phase == 3 && dmg > 0 && hp - dmg > 0 && !b->flee_req) {   // W2: run (next tick)
        b->flee_req = 1; b->flee_why = HNS_FLEE_DAMAGED;
    }
    // N3 review (N3-R2): the human hider hurt this seeker (any weapon; DEA_ID is the attacker's playerId, the key of
    // NetworkCharacter.Get 0x32B22FC; NC_PID 0xCC): stock may make the human its target (0x3230D24..0x3230D60), and the
    // let-go leaves that retaliation alone for HNS_HURT_KEEP_S (hns_hurt_recent)
    if (!hns_is_hider(b) && g_hns_ctl_phase == 3 && dmg > 0 && hp > 0) {
        uintptr_t hu = hns_human_nc();
        if (hu && T3_RD(int32_t, a, DEA_ID) == T3_RD(int32_t, hu, NC_PID)) b->human_hurt_t = g_hns_now > 0.f ? g_hns_now : 1e-3f;
    }
}
// H_CHK: -1 = not a tracked mode-7 bot (stock), else the answer (0/1). Seekers in the seek phase acquire the nearest hider
// that is not hidden, in view and in line of sight (SetTarget + true: the caller switches to AttackState).
static int hns_chk(void *ai, float angle) {
    hns_bot_t *b = hns_entry_of_ai(ai);
    if (!b) return -1;
    if (hns_is_hider(b) || g_hns_ctl_phase != 3 || b->frozen || !hns_nc_ok(b)) return 0;
    if (g_hns_t4b_on && g_hns_t4b_by == b->pid) {    // T4b: this seeker found the human (detection had a clear line): engage
        uintptr_t hu = hns_human_nc();
        if (hu && T3_RD(uint8_t, hu, NC_STATUS) != 3 && hns_human_disguise(hu) >= 0) {
            T3C(t3_fn_settgt, T3_RVA_SETTARGET)(ai, (void *)hu, 0);
            if (T3_RD(void *, ai, AI_TARGET) == (void *)hu) { g_hns_st_acq++; g_hns_st_hacq[HNS_HACQ_FOUND]++; return 1; }
        }
    }
    t3_v3 me = t3_pos(ai);
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);
    if (!t3_alive(tr)) return 0;
    t3_q q = T3C(t3_fn_getq, T3_RVA_GETROT)(tr, 0);
    float fx = 2.f * (q.x * q.z + q.w * q.y), fz = 1.f - 2.f * (q.x * q.x + q.y * q.y);
    int32_t mask = ~T3_RD(int32_t, ai, AI_ENEMYL);
    void *best = 0; float bd = HNS_SEE_M;
    int hacq = HNS_HACQ_NO, hlvl = -1;               // N2: how the human may be acquired (when it is the best)
    for (int i = 0; i <= HNS_MAX_BOTS; i++) {
        uintptr_t c = 0;
        int acq = HNS_HACQ_NO, lvl = -1;
        if (i < HNS_MAX_BOTS) {
            hns_bot_t *h = &g_hns_tab.b[i];
            if (!hns_is_hider(h) || hns_get_state(h, g_hns_frame) || !hns_nc_ok(h)) continue;
            c = h->nc;
        } else {                                     // the human hider (N2: a disguise hides it unless found / it gives itself away)
            c = hns_human_nc();
            if (!c) continue;
            lvl = hns_human_disguise(c);
            acq = hns_human_acq(&g_hns_hm, lvl, g_hns_now);
            if (acq == HNS_HACQ_NO) continue;
        }
        if (T3_RD(uint8_t, c, NC_STATUS) == 3) continue;
        t3_v3 p = hns_nc_pos(c);
        float d = t3_dxz(p, me);
        if (d >= bd || !hns_in_cone(fx, fz, p.x - me.x, p.z - me.z, angle)) continue;
        t3_v3 lp = lvl == HNS_HD_HIDDEN ? hns_front_of(p, me) : p;   // a hidden human sits inside its own block
        if (!hns_lc_take(&g_hns_lc, g_hns_frame) || t3_lc_blocked_h(me, lp, CV_EYE_H, mask)) continue;
        best = (void *)c; bd = d;
        hacq = acq; hlvl = lvl;
    }
    if (!best) return 0;
    T3C(t3_fn_settgt, T3_RVA_SETTARGET)(ai, best, 0);
    if (T3_RD(void *, ai, AI_TARGET) != best) return 0;
    g_hns_st_acq++;
    if (hacq != HNS_HACQ_NO) hns_human_picked(b, hacq, bd, hlvl);   // the human: counted; only a tell extends "found" (N3)
    return 1;
}

// ---- the controller ---------------------------------------------------------------------------------------------------
static void hns_log_stats(const char *when) {
    LOGI("hns: W1 %s: bots=%u hides=%u (failed %u) found=%u deaths=%u seekers placed=%u acquired=%u T4a forwarded=%u "
         "T4 body hits while hidden=%u cleanup cells=%u off-mesh moves=%u hiders moved off seeker births=%u", when, g_hns_st_bots,
         g_hns_st_hide, g_hns_st_hide_fail, g_hns_st_found, g_hns_st_death, g_hns_st_warp, g_hns_st_acq, g_hns_st_t4fwd,
         g_hns_st_t4body, g_hns_st_clean, g_hns_st_offmesh, g_hns_st_hmove);
    LOGI("hns: W2 %s: spots=%u (none %u) arrived=%u stuck=%u hid at spot=%u where it stood=%u flights damaged=%u found=%u "
         "nervous=%u sweep points=%u (stuck %u) goal answers=%u SetDestination=%u patrol acquisitions=%u human detections=%u "
         "(close %u moved %u shot %u) T4b hit=%u no-damage=%u",
         when, g_hns_st_spot, g_hns_st_nospot, g_hns_st_arrive, g_hns_st_stuck, g_hns_st_hid_spot, g_hns_st_hid_here,
         g_hns_st_flee[HNS_FLEE_DAMAGED], g_hns_st_flee[HNS_FLEE_FOUND], g_hns_st_flee[HNS_FLEE_NERVOUS], g_hns_st_swept,
         g_hns_st_sweep_stuck, g_hns_st_goal_ans, g_hns_st_dest, g_hns_st_look, g_hns_st_hdet, g_hns_st_hdet_why[HNS_HWHY_CLOSE],
         g_hns_st_hdet_why[HNS_HWHY_MOVED], g_hns_st_hdet_why[HNS_HWHY_SHOT], g_hns_st_t4b_hit, g_hns_st_t4b_none);
    LOGI("hns: N2 %s: human acquisitions undisguised=%u found picks=%u (extended on a tell %u) moved=%u shot=%u (by Tier 3 "
         "re-pick %u, hearing %u); undisguised hits=%u; other damage to the human hider=%u; N3 found lapses=%u let-gos=%u "
         "(kept %u, held by a seeker it hurt %u; windows closed undisguised %u)", when,
         g_hns_st_hacq[HNS_HACQ_NORMAL], g_hns_st_hacq[HNS_HACQ_FOUND], g_hns_st_found_tell, g_hns_st_hacq[HNS_HACQ_MOVED],
         g_hns_st_hacq[HNS_HACQ_SHOT], g_hns_st_hacq_t3[0], g_hns_st_hacq_t3[1], g_hns_st_hit_undis, g_hns_st_hdmg_other,
         g_hns_st_lapse, g_hns_st_letgo, g_hns_st_letgo_kept, g_hns_st_hurt_keep, g_hns_st_unfind);
}
static void hns_cleanup(const char *why) {
    int32_t cells[HNS_MAX_BOTS][3];
    int n = hns_cleanup_list(&g_hns_tab, cells, HNS_MAX_BOTS, g_hns_frame, g_hns_now);
    for (int i = 0; i < n; i++) {
        hns_remove_cell(cells[i]);
        LOGI("hns: unhide cell=%d,%d,%d why=cleanup (%s)", (int)cells[i][0], (int)cells[i][1], (int)cells[i][2], why);
    }
    g_hns_st_clean += (uint32_t)n;
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *b = &g_hns_tab.b[i];
        if (!b->used) continue;
        hns_hidetime_stop(b, g_hns_now);
        if (b->frozen && hns_nc_ok(b)) hns_agent(b, 1, "cleanup");
    }
}
// The positions of a SpawnPositionManager birth list (seeker_Spawn / hider_Spawn), read once per match; the count (0 when
// the map has none or the manager is not readable).
static int hns_read_births(uint32_t field, float (*out)[3]) {
    uintptr_t var = 0, k = 0, st = 0, spm = 0, list = 0, items = 0; int32_t n = 0; int m = 0;
    if (hns_ptr(g_t3_base + HNS_RVA_GOT_SPM, &var) || hns_ptr(var, &k) || hns_ptr(k + 0xB8, &st) || hns_ptr(st, &spm) ||
        !t3_alive((void *)spm) || hns_ptr(spm + field, &list) || hns_ptr(list + 0x10, &items) || safe_read(list + 0x18, &n, 4) ||
        n <= 0 || n > 256)
        return 0;
    for (int32_t i = 0; i < n && m < HNS_BIRTHS_MAX; i++) {
        uintptr_t tr = 0;
        if (hns_ptr(items + 0x20 + 8 * (uintptr_t)i, &tr) || !t3_alive((void *)tr)) continue;
        t3_v3 p = T3C(t3_fn_v3, T3_RVA_GETPOS)((void *)tr, 0);
        out[m][0] = p.x; out[m][1] = p.y; out[m][2] = p.z; m++;
    }
    return m;
}
static void hns_births(void) {
    if (g_hns_nsb >= 0) return;
    g_hns_nsb = hns_read_births(HNS_SPM_SEEKERS, g_hns_sb);
    g_hns_nhb = hns_read_births(HNS_SPM_HIDERS, g_hns_hb);
    LOGI("hns: births on this map: %d seeker, %d hider", g_hns_nsb, g_hns_nhb);
}
// A seeker at the draw: a seeker birth if the map has them, else the nav point farthest from the hiders; then frozen.
static void hns_place_seeker(hns_bot_t *b) {
    b->warped = 1;
    void *ai = hns_ai_of(b);
    if (!ai) { LOGW("hns: seeker pid=%d: AILogic unknown, not placed", (int)b->pid); return; }
    t3_v3 at = { 0, 0, 0 }; const char *src = "none";
    hns_births();
    if (g_hns_nsb > 0) {
        const float *q = g_hns_sb[g_hns_seek_k % g_hns_nsb];
        at = t3v(q[0], q[1], q[2]); src = "seeker birth";
    }
    if (!strcmp(src, "none")) {
        void *np = t3_nav_points();
        float pts[64][3], av[HNS_MAX_BOTS + 1][3]; int npn = 0, m = 0;
        if (np && !((uintptr_t)np & 7)) {
            void *it = T3_RD(void *, np, 0x10); int32_t sz = T3_RD(int32_t, np, 0x18);
            for (int32_t i = 0; it && i < sz && npn < 64; i++) {
                void *t = T3_RD(void *, it, 0x20 + 8 * (uintptr_t)i);
                if (!t3_alive(t)) continue;
                t3_v3 p = T3C(t3_fn_v3, T3_RVA_GETPOS)(t, 0);
                pts[npn][0] = p.x; pts[npn][1] = p.y; pts[npn][2] = p.z; npn++;
            }
        }
        for (int i = 0; i < HNS_MAX_BOTS; i++) {
            hns_bot_t *h = &g_hns_tab.b[i];
            if (!hns_is_hider(h) || !hns_nc_ok(h)) continue;
            t3_v3 p = hns_nc_pos(h->nc); av[m][0] = p.x; av[m][1] = p.y; av[m][2] = p.z; m++;
        }
        int j = hns_pick_far((const float (*)[3])pts, npn, (const float (*)[3])av, m);
        if (j >= 0) { at = t3v(pts[j][0], pts[j][1], pts[j][2]); src = "nav point far from the hiders"; }
    }
    hns_agent(b, 0, "hide phase");                   // frozen first (AILogic::Respawn moves its transform the same way)
    if (strcmp(src, "none")) {
        void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);
        if (t3_alive(tr)) T3C(t3_fn_setv3, HNS_RVA_SETPOS)(tr, at, 0);
    }
    g_hns_seek_k++; g_hns_st_warp++;
    LOGI("hns: seeker bot=%d placed at %.1f,%.1f,%.1f (%s) and frozen for the hide phase", (int)b->pid, at.x, at.y, at.z, src);
}
// A hider at the draw: moved once to a clear hider birth when it stands next to a seeker birth (hns_pure.h); the agent
// stays on (off around the move, as AILogic::Respawn does).
static void hns_place_hider(hns_bot_t *b) {
    b->warped = 1;
    void *ai = hns_ai_of(b);
    if (!ai) return;
    hns_births();
    if (g_hns_nsb <= 0 || g_hns_nhb <= 0) return;
    t3_v3 p = t3_pos(ai);
    float me[3] = { p.x, p.y, p.z };
    int nb = hns_near_any(me, (const float (*)[3])g_hns_sb, g_hns_nsb, HNS_HIDER_CLEAR_M);
    if (nb < 0) return;
    int j = hns_pick_hider_birth((const float (*)[3])g_hns_hb, g_hns_nhb, (const float (*)[3])g_hns_sb, g_hns_nsb, g_hns_hide_k);
    if (j < 0) return;
    void *agent = T3_RD(void *, ai, AI_AGENT), *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);
    if (!t3_alive(agent) || !t3_alive(tr)) return;
    t3_v3 at = t3v(g_hns_hb[j][0], g_hns_hb[j][1], g_hns_hb[j][2]);
    T3C(hns_fn_setb, HNS_RVA_SETENABLED)(agent, 0, 0);
    T3C(t3_fn_setv3, HNS_RVA_SETPOS)(tr, at, 0);
    T3C(hns_fn_setb, HNS_RVA_SETENABLED)(agent, 1, 0);
    g_hns_hide_k++; g_hns_st_hmove++;
    LOGI("hns: hider bot=%d stood by seeker birth %d -> moved to hider birth %d at %.1f,%.1f,%.1f", (int)b->pid, nb, j, at.x, at.y, at.z);
}
static int hns_try_hide(hns_bot_t *b, const char *at) {
    void *ai = hns_ai_of(b);
    if (!ai || !b->pos_arr) return 0;
    t3_v3 p = t3_pos(ai), o = T3C(hns_fn_off, HNS_RVA_OFFX0Z)(0);
    float pos[3] = { p.x, p.y, p.z }, off[3] = { o.x, o.y, o.z };
    int32_t base[3], cell[3];
    hns_cell(pos, off, base);
    int ok = 0;
    for (int k = 0; k < HNS_HIDE_TRIES && !ok; k++) {
        hns_hide_try_cell(base, k, cell);
        if (!hns_cell_fits_bytes(cell)) continue;
        int32_t c[3] = { cell[0], cell[1], cell[2] };
        if (!(T3C(hns_fn_canhide, HNS_RVA_CANHIDE)(c, 0) & 1)) continue;
        memcpy(cell, c, sizeof cell);               // CanHide takes the cell by reference
        ok = hns_cell_fits_bytes(cell);
    }
    if (!ok) { g_hns_st_hide_fail++; return 0; }
    uint8_t bytes[3] = { (uint8_t)cell[0], (uint8_t)cell[1], (uint8_t)cell[2] };
    memcpy((void *)(b->pos_arr + 0x20), bytes, 3);   // before the state turns 1 (SwitchToHideState reads them)
    uint64_t xy = (uint64_t)(uint32_t)cell[0] | ((uint64_t)(uint32_t)cell[1] << 32);
    T3C(hns_fn_block, HNS_RVA_BECOMEBLOCK)(b->block, xy, (uint64_t)(uint32_t)cell[2], 0);
    hns_did_hide(b, cell, g_hns_frame);
    hns_agent(b, 0, "hidden");                       // K3.5: a hidden bot's agent is disabled
    g_hns_st_hide++;
    LOGI("hns: hide bot=%d id=%d cell=%d,%d,%d ok=1 at=%s", (int)b->pid, (int)b->block, (int)cell[0], (int)cell[1], (int)cell[2], at);
    return 1;
}
static float hns_nearest_seeker(t3_v3 p) {
    float best = 1e9f;
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *s = &g_hns_tab.b[i];
        if (!s->used || hns_is_hider(s) || !hns_nc_ok(s)) continue;
        float d = t3_dxz(hns_nc_pos(s->nc), p);
        if (d < best) best = d;
    }
    if (g_hns_human && hns_fn_ready(HNS_RVA_GETTEAM, HNS_W_GETTEAM)) {
        uintptr_t nat = 0;
        if (!safe_read(g_hns_human + UO_CACHED, &nat, 8) && nat && nat == g_hns_human_native &&
            ((hns_fn_team)(g_t3_base + HNS_RVA_GETTEAM))((void *)g_hns_human, 0) == HNS_TEAM_SEEKER) {
            float d = t3_dxz(hns_nc_pos(g_hns_human), p);
            if (d < best) best = d;
        }
    }
    return best;
}
// ---- W2: goals, spots, flight, sweep ----------------------------------------------------------------------------------
// The candidate points: the nav points (NetworkLogic.navPoints, generated on the nav mesh) and, on real maps, the hider
// births; read once per match.
static void hns_points(void) {
    if (g_hns_npts >= 0) return;
    g_hns_npts = 0;
    int nnav = 0, nb = 0;
    void *np = t3_nav_points();
    if (np && !((uintptr_t)np & 7)) {
        void *it = T3_RD(void *, np, 0x10); int32_t sz = T3_RD(int32_t, np, 0x18);
        if (it) {
            int32_t cap = (int32_t)T3_RD(uint64_t, it, 0x18);   // T[].max_length
            if (sz > cap) sz = cap;
            for (int32_t i = 0; i < sz && g_hns_npts < HNS_PTS_MAX - HNS_BIRTHS_MAX; i++) {
                void *t = T3_RD(void *, it, 0x20 + 8 * (uintptr_t)i);
                if (!t3_alive(t)) continue;
                t3_v3 p = T3C(t3_fn_v3, T3_RVA_GETPOS)(t, 0);
                g_hns_pts[g_hns_npts][0] = p.x; g_hns_pts[g_hns_npts][1] = p.y; g_hns_pts[g_hns_npts][2] = p.z;
                g_hns_pts_birth[g_hns_npts++] = 0; nnav++;
            }
        }
    }
    hns_births();
    for (int i = 0; i < g_hns_nhb && g_hns_npts < HNS_PTS_MAX; i++) {
        memcpy(g_hns_pts[g_hns_npts], g_hns_hb[i], sizeof g_hns_pts[0]);
        g_hns_pts_birth[g_hns_npts++] = 1; nb++;
    }
    LOGI("hns: W2 points on this map: %d nav point(s) + %d hider birth(s)", nnav, nb);
}
// The human's NetworkCharacter while it is still the one H_ROLE saw, else 0.
static uintptr_t hns_human_nc(void) {
    uintptr_t nat = 0, c = g_hns_human;
    if (!c || safe_read(c + UO_CACHED, &nat, 8) || !nat || nat != g_hns_human_native) return 0;
    return c;
}
static int hns_human_team(uintptr_t c) {
    if (!c || !hns_fn_ready(HNS_RVA_GETTEAM, HNS_W_GETTEAM)) return -1;
    return ((hns_fn_team)(g_t3_base + HNS_RVA_GETTEAM))((void *)c, 0);
}
// The seekers' positions (bot seekers alive, and the human while a seeker): the threats of a spot or a flight.
static int hns_threats(float (*out)[3], int cap) {
    int n = 0;
    for (int i = 0; i < HNS_MAX_BOTS && n < cap; i++) {
        hns_bot_t *s = &g_hns_tab.b[i];
        if (!s->used || hns_is_hider(s) || !hns_nc_ok(s) || T3_RD(uint8_t, s->nc, NC_STATUS) == 3) continue;
        t3_v3 p = hns_nc_pos(s->nc); out[n][0] = p.x; out[n][1] = p.y; out[n][2] = p.z; n++;
    }
    uintptr_t h = hns_human_nc();
    if (h && n < cap && hns_human_team(h) == HNS_TEAM_SEEKER) {
        t3_v3 p = hns_nc_pos(h); out[n][0] = p.x; out[n][1] = p.y; out[n][2] = p.z; n++;
    }
    return n;
}
// The other hiders' spots (their goal, or their cell's position while hidden) and this hider's last stuck spot.
static int hns_other_goals(const hns_bot_t *me, float (*out)[3], int cap) {
    int n = 0;
    for (int i = 0; i < HNS_MAX_BOTS && n < cap; i++) {
        hns_bot_t *h = &g_hns_tab.b[i];
        if (h == me || !hns_is_hider(h) || !hns_nc_ok(h)) continue;
        if (h->goal_kind == HNS_GOAL_SPOT || h->goal_kind == HNS_GOAL_FLEE) { memcpy(out[n++], h->goal, sizeof out[0]); continue; }
        if (h->placed) { t3_v3 p = hns_nc_pos(h->nc); out[n][0] = p.x; out[n][1] = p.y; out[n][2] = p.z; n++; }
    }
    if (me->has_bad && n < cap) memcpy(out[n++], me->bad_goal, sizeof out[0]);
    return n;
}
static void hns_set_goal(hns_bot_t *b, const float g[3], int kind, int ix, float d0) {
    memcpy(b->goal, g, sizeof b->goal);
    b->goal_kind = (uint8_t)kind; b->goal_ix = (int16_t)ix; b->arrived = 0;
    b->chk_t = g_hns_now; b->chk_d = d0; b->next_dest = 0.f;   // SetDestination at the next refresh slot
}
// A hiding spot (kind SPOT) or a flee point (kind FLEE) for a hider: hns_spot_rank / hns_spot_final, with one Linecast per
// ranked spot (cover from the nearest seeker, eye line) out of the shared per-frame budget. 1 = a goal was set.
static int hns_choose_goal(hns_bot_t *b, void *ai, int kind) {
    hns_points();
    if (g_hns_npts <= 0) return 0;
    float sk[HNS_MAX_BOTS + 1][3], gl[HNS_MAX_BOTS + 1][3];
    int ns = hns_threats(sk, HNS_MAX_BOTS + 1), ng = hns_other_goals(b, gl, HNS_MAX_BOTS + 1);
    t3_v3 p = t3_pos(ai);
    float me[3] = { p.x, p.y, p.z };
    hns_spot_ctx_t x = { (const float (*)[3])sk, ns, (const float (*)[3])gl, ng,
                         kind == HNS_GOAL_FLEE ? HNS_FLEE_REACH_M : HNS_SPOT_REACH_M, kind == HNS_GOAL_FLEE ? HNS_FLEE_MIN_M : 0.f };
    int idx[HNS_SPOT_TOPK], strict = 0;
    int m = hns_spot_rank(&x, (const float (*)[3])g_hns_pts, g_hns_pts_birth, g_hns_npts, me, idx, HNS_SPOT_TOPK, &strict);
    if (m <= 0) return 0;
    uint8_t cov[HNS_SPOT_TOPK] = { 0 };
    int tested = 0;
    if (kind == HNS_GOAL_SPOT && ns > 0) {
        int32_t mask = ~T3_RD(int32_t, ai, AI_ENEMYL);
        for (int j = 0; j < m; j++) {
            const float *c = g_hns_pts[idx[j]];
            int k = -1;                              // the nearest seeker
            float bd = 1e30f;
            for (int t = 0; t < ns; t++) { float d = hns_dxz(c, sk[t]); if (d < bd) { bd = d; k = t; } }
            if (k < 0 || !hns_lc_take(&g_hns_lc, g_hns_frame)) break;
            cov[j] = (uint8_t)t3_lc_blocked_h(t3v(c[0], c[1], c[2]), t3v(sk[k][0], sk[k][1], sk[k][2]), CV_EYE_H, mask);
            tested++;
        }
    }
    int best = hns_spot_final(&x, (const float (*)[3])g_hns_pts, g_hns_pts_birth, idx, cov, tested, me, strict);
    if (best < 0) best = idx[0];
    int bcov = 0;
    for (int j = 0; j < tested; j++) if (idx[j] == best) bcov = cov[j];
    float d0 = hns_dxz(g_hns_pts[best], me), dseek = 1e9f;
    for (int t = 0; t < ns; t++) { float d = hns_dxz(g_hns_pts[best], sk[t]); if (d < dseek) dseek = d; }
    hns_set_goal(b, g_hns_pts[best], kind, best, d0);
    if (kind == HNS_GOAL_SPOT) b->spot_tries++;
    if (++g_hns_lines_spot <= 24)
        LOGI("hns: %s bot=%d -> %.1f,%.1f,%.1f (%s, %.0f m away, nearest seeker %.0f m, cover %s; %d of %d candidates%s)",
             kind == HNS_GOAL_FLEE ? "flee to" : "spot", (int)b->pid, g_hns_pts[best][0], g_hns_pts[best][1], g_hns_pts[best][2],
             g_hns_pts_birth[best] ? "hider birth" : "nav point", d0, dseek, tested ? (bcov ? "yes" : "no") : "not tested", m,
             g_hns_npts, strict ? "" : ", limits relaxed");
    return 1;
}
// SetDestination + SetSpeed toward the goal (a no-op while the agent is off: AILogic::SetDestination tests it first),
// then the turning speed the stock walking states set (HNS_ANGLE_SPD). Not pk_go: its angular speed 0 relies on
// RotateToTarget, which only IdleState and AttackState call; on a W2 walk the agent itself turns the bot (review S5-1).
static int hns_go(hns_bot_t *b, void *ai, float spd) {
    void *agent = T3_RD(void *, ai, AI_AGENT);
    if (!t3_alive(agent) || !(T3C(t3_fn_b, T3_RVA_ENABLED)(agent, 0) & 1)) return 0;
    T3C(t3_fn_setd, T3_RVA_SETDEST)(ai, t3v(b->goal[0], b->goal[1], b->goal[2]), 0);
    T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, spd, 0);
    T3C(t3_fn_setf, T3_RVA_SETANGLE)(ai, HNS_ANGLE_SPD, 0);
    b->next_dest = g_hns_now + HNS_GOAL_REFRESH_S;
    g_hns_st_dest++;
    return 1;
}
// FindClosetTarget (H_CLOSE, core) and FindFarTarget (H_FAR): a tracked mode-7 bot with a goal answers it, so the stock
// SearchState / PatrolState walk it there. Seekers only outside a fight (AttackState and HNS_CHASE_S after it: the t3
// last-seen search answers then) and not while frozen. 1 = *out set.
static int hns_goal_of(void *ai, t3_v3 *out) {
    hns_bot_t *b = hns_entry_of_ai(ai);
    if (!b || b->goal_kind == HNS_GOAL_NONE || g_hns_ctl_phase < 2 || g_hns_ctl_phase > 3) return 0;
    if (!hns_is_hider(b) && (b->frozen || g_hns_now < b->chase_until)) return 0;
    *out = t3v(b->goal[0], b->goal[1], b->goal[2]);
    if (t3_is_zero(*out)) out->y += 0.01f;           // never the stock "no destination" sentinel
    g_hns_st_goal_ans++;
    return 1;
}
static t3_v3 h_far(void *ai, int32_t addtive, const void *mi) {
    t3_v3 g;
    if (hns_goal_of(ai, &g)) return g;
    return o_far(ai, addtive, mi);
}
// A hider's walk: arrival, or a stuck walk (the spot is remembered as bad and dropped; the controller re-picks while
// hns_spot_due allows, else hides where the bot stands: hns_hider_hide_due).
static void hns_walk_check(hns_bot_t *b, void *ai) {
    t3_v3 p = t3_pos(ai);
    float me[3] = { p.x, p.y, p.z };
    int r = hns_goal_step(hns_dxz(b->goal, me), b->goal[1] - me[1], g_hns_now, &b->chk_t, &b->chk_d, HNS_ARRIVE_M);
    if (r == HNS_ARRIVED) { b->arrived = 1; g_hns_st_arrive++; return; }
    if (r != HNS_STUCK) return;
    g_hns_st_stuck++;
    if (++g_hns_lines_stuck <= 12)
        LOGI("hns: bot=%d stuck walking to %.1f,%.1f,%.1f (%s, %.1f m left)", (int)b->pid, b->goal[0], b->goal[1], b->goal[2],
             b->goal_kind == HNS_GOAL_FLEE ? "flee point" : "spot", hns_dxz(b->goal, me));
    memcpy(b->bad_goal, b->goal, sizeof b->bad_goal); b->has_bad = 1;
    b->goal_kind = HNS_GOAL_NONE; b->goal_ix = -1;
}
// A flight (seek phase): unhide if hidden, agent on, a flee point away from the seekers; re-hide later (W1's rule).
static void hns_flee(hns_bot_t *b, void *ai) {
    int why = b->flee_why ? b->flee_why : HNS_FLEE_DAMAGED;
    b->flee_req = 0;
    if (b->placed) hns_do_unhide(b, HNS_UNHIDE_FLUSH);
    else { b->flushed = 1; b->unhide_t = g_hns_now; }
    if (b->frozen) hns_agent(b, 1, "flee");
    b->goal_kind = HNS_GOAL_NONE; b->near_t0 = 0.f; b->rolled = 0;
    int ok = hns_choose_goal(b, ai, HNS_GOAL_FLEE);
    if (ok) hns_go(b, ai, HNS_SPD_FLEE);
    if (b->next_try < g_hns_now + HNS_REHIDE_AFTER_S) b->next_try = g_hns_now + HNS_REHIDE_AFTER_S;
    if (why >= 1 && why <= 3) g_hns_st_flee[why]++;
    if (++g_hns_lines_flee <= 16)
        LOGI("hns: flee bot=%d why=%s%s", (int)b->pid, hns_flee_name(why), ok ? "" : " (no flee point: stays and re-hides later)");
}
// The sweep sectors at the edge into phase 3: one per bot seeker alive then (hiders that die later join in turn).
static void hns_sweep_setup(void) {
    hns_points();
    int k = 0;
    for (int i = 0; i < HNS_MAX_BOTS; i++) { hns_bot_t *s = &g_hns_tab.b[i]; if (s->used && !hns_is_hider(s) && hns_nc_ok(s)) k++; }
    g_hns_nsec = g_hns_npts > 0 && k > 0 ? hns_sectors((const float (*)[3])g_hns_pts, g_hns_npts, k, g_hns_pts_sec) : 0;
    int size[8] = { 0 };
    for (int i = 0; i < g_hns_npts && g_hns_nsec > 0; i++) if (g_hns_pts_sec[i] >= 0 && g_hns_pts_sec[i] < 8) size[g_hns_pts_sec[i]]++;
    LOGI("hns: sweep: %d bot seeker(s), %d point(s), %d sector(s) of %d/%d/%d/%d...", k, g_hns_npts, g_hns_nsec, size[0], size[1],
         size[2], size[3]);
}
// A seeker in PatrolState (blind in stock: only SearchState and WarnningState call CheckEnemy) looks every 0.25 s with the
// mode-7 acquisition with SearchState's live cone; on a hit it enters AttackState the way SearchState does
// (0x4140E54..0x4140E9C), with SearchState's live delay.
typedef void *(*hns_fn_new)(void *klass);
typedef void  (*hns_fn_chst)(void *ai, void *state, const void *mi);
static void *hns_state_klass(uint64_t got, const char *name, uintptr_t *cache) {
    if (*cache) return (void *)*cache;
    uintptr_t var = 0, k = 0, np = 0, nsp = 0;
    if (hns_ptr(g_t3_base + (uintptr_t)got, &var) || hns_ptr(var, &k) || !k || (k & 7) || k < 0x10000) return 0;   // odd: not initialised
    if (safe_read(k + 0x10, &np, 8) || safe_read(k + 0x18, &nsp, 8) || !t3_str_eq(np, name) || !t3_str_eq(nsp, "")) return 0;
    *cache = k;
    return (void *)k;
}
static void *hns_attack_klass(void) { return hns_state_klass(HNS_RVA_GOT_ATTACK, "AttackState", &g_hns_attack_klass); }
static void *hns_search_klass(void) { return hns_state_klass(HNS_RVA_GOT_SEARCH, "SearchState", &g_hns_search_klass); }
// SearchState's live cone angle and AttackState delay (the loader's Tier 1/2 rows may have changed them); the stock values
// when a word does not decode.
static float hns_live_f32(uint64_t rva, int n, float dflt) {
    uint32_t w[2]; float f;
    for (int i = 0; i < n; i++) if (read_word(g_t3_base + (uintptr_t)rva + 4u * (uintptr_t)i, &w[i]) != 0) return dflt;
    return hns_movw8_f32(w, n, &f) == 0 && f > 0.f && f < 400.f ? f : dflt;
}
static void hns_patrol_look(void *ai) {
    void *k = hns_attack_klass();
    if (!k || hns_chk(ai, hns_live_f32(HNS_RVA_SEARCH_FOV, 1, HNS_CHK_ANGLE)) != 1) return;   // hns_chk: SetTarget on a hit
    void *st = T3C(hns_fn_new, HNS_RVA_OBJNEW)(k);
    if (!st) return;
    float delay = hns_live_f32(HNS_RVA_SEARCH_DELAY, 2, HNS_ATTACK_DELAY_STOCK);
    memcpy((uint8_t *)st + HNS_ATTACK_DELAY, &delay, 4);   // a float field of a fresh object: no write barrier
    T3C(hns_fn_chst, HNS_RVA_CHANGESTATE)(ai, st, 0);
    g_hns_st_look++;
}
// One seeker tick outside a fight: progress toward the sweep point, look around there, then the next point.
static void hns_sweep_step(hns_bot_t *b, void *ai, int *dests) {
    if (g_hns_npts <= 0) return;
    if (b->sector < 0) b->sector = (int16_t)(g_hns_nsec > 0 ? g_hns_sweep_k++ % g_hns_nsec : 0);
    t3_v3 p = t3_pos(ai);
    float me[3] = { p.x, p.y, p.z };
    if (b->goal_kind == HNS_GOAL_SWEEP && !b->arrived) {
        if (b->chase_until > b->chk_t) { b->chk_t = g_hns_now; b->chk_d = hns_dxz(b->goal, me); }   // back from a fight: a
                                                     // fresh stuck window (the old one ran while the sweep was skipped)
        int r = hns_goal_step(hns_dxz(b->goal, me), b->goal[1] - me[1], g_hns_now, &b->chk_t, &b->chk_d, HNS_PATROL_ARRIVE_M);
        if (r == HNS_ARRIVED) { b->arrived = 1; hns_vis_set(b->vis, b->goal_ix); b->pause_until = g_hns_now + HNS_PAUSE_S; g_hns_st_swept++; }
        else if (r == HNS_STUCK) { hns_vis_set(b->vis, b->goal_ix); b->goal_kind = HNS_GOAL_NONE; g_hns_st_sweep_stuck++; }
    }
    if (b->goal_kind != HNS_GOAL_SWEEP || (b->arrived && g_hns_now >= b->pause_until)) {
        int i = hns_patrol_next((const float (*)[3])g_hns_pts, g_hns_npts, g_hns_pts_sec, b->sector, b->vis, me);
        if (i < 0) { b->goal_kind = HNS_GOAL_NONE; return; }
        hns_set_goal(b, g_hns_pts[i], HNS_GOAL_SWEEP, i, hns_dxz(g_hns_pts[i], me));
    }
    if (!b->arrived && g_hns_now >= b->next_dest && *dests > 0) { (*dests)--; hns_go(b, ai, HNS_SPD_SWEEP); }
}
// Risk T4b episode: a bot seeker found the human (any reason) and targets it; the verdict comes from the human's HP within
// HNS_T4B_WAIT_S, read from the watcher's 0.1 s HP samples (hns_human_tick runs first in the same controller tick and sees
// the same drop, so a HIT verdict is always counted there, with the episode still on: review N2-R2). A hit is counted and
// logged by hns_human_tick (one line per damage event); without damage the episode
// counts "no-damage" and the close-range detection leaves the human alone for HNS_T4B_COOLDOWN_S.
static void hns_t4b_tick(int phase) {
    if (!g_hns_t4b_on) return;
    uintptr_t h = hns_human_nc();
    if (phase != 3 || !h) { g_hns_t4b_on = 0; return; }
    int lvl = hns_human_disguise(h);
    if (lvl <= HNS_HD_NONE) {
        g_hns_t4b_on = 0;
        LOGI("hns: T4b: the human is %s before a verdict (normal targeting takes over)", lvl < 0 ? "no longer a hider" : "undisguised");
        return;
    }
    int32_t hp = g_hns_hhp;                          // the watcher's sample: a HIT here was counted by hns_human_tick this tick
    int v = hns_t4b_verdict(g_hns_t4b_hp0, hp, g_hns_t4b_t0, g_hns_now);
    if (v == HNS_T4B_WAIT) return;
    g_hns_t4b_on = 0;
    if (v == HNS_T4B_HIT) return;                    // hns_human_tick logged and counted the hit
    g_hns_st_t4b_none++;
    g_hns_t4b_cool = g_hns_now + HNS_T4B_COOLDOWN_S;
    LOGI("hns: T4b: no damage to the %s human in %.0f s after bot seeker %d found it (hp %d->%d); no close-range detection "
         "for %.0f s", hns_hd_name(lvl), HNS_T4B_WAIT_S, (int)g_hns_t4b_by, (int)g_hns_t4b_hp0, (int)hp, HNS_T4B_COOLDOWN_S);
}
// K4 mitigation (map 32 keeps only 16 % of its floor in the nav mesh): a seeker whose agent is back on but not on the mesh
// (a seeker birth or respawn point off the kept part) is moved to the nearest nav point, the way AILogic::Respawn moves a
// bot (agent off, transform, agent on). Checked every 2 s per seeker in the seek phase; one Unity call when on the mesh;
// at most HNS_OFFMESH_MAX moves per seeker per match and HNS_OFFMESH_LINES log lines (hns_pure.h).
#define HNS_ONMESH_EVERY 2.0f
static void hns_onmesh_check(hns_bot_t *s) {
    void *ai = hns_ai_of(s);
    if (!ai) return;
    void *agent = T3_RD(void *, ai, AI_AGENT);
    if (!hns_offmesh_may_move(s)) return;
    if (!t3_alive(agent) || !(T3C(t3_fn_b, T3_RVA_ENABLED)(agent, 0) & 1) || (T3C(t3_fn_b, T3_RVA_ONMESH)(agent, 0) & 1)) return;
    void *np = t3_nav_points();
    if (!np || ((uintptr_t)np & 7)) return;
    t3_v3 me = t3_pos(ai), best = me; float bd = 1e30f;
    void *it = T3_RD(void *, np, 0x10); int32_t sz = T3_RD(int32_t, np, 0x18);
    for (int32_t i = 0; it && i < sz && i < 256; i++) {
        void *t = T3_RD(void *, it, 0x20 + 8 * (uintptr_t)i);
        if (!t3_alive(t)) continue;
        t3_v3 p = T3C(t3_fn_v3, T3_RVA_GETPOS)(t, 0);
        float d = t3_len3(t3_sub(p, me));
        if (d < bd) { bd = d; best = p; }
    }
    if (bd >= 1e29f) return;
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);
    if (!t3_alive(tr)) return;
    T3C(hns_fn_setb, HNS_RVA_SETENABLED)(agent, 0, 0);
    T3C(t3_fn_setv3, HNS_RVA_SETPOS)(tr, best, 0);
    T3C(hns_fn_setb, HNS_RVA_SETENABLED)(agent, 1, 0);
    g_hns_st_offmesh++; s->offmesh_n++;
    if (++g_hns_lines_offmesh <= HNS_OFFMESH_LINES)
        LOGI("hns: seeker bot=%d off the nav mesh -> moved %.1f m to the nearest nav point (K4, move %d of at most %d)", (int)s->pid,
             bd, (int)s->offmesh_n, HNS_OFFMESH_MAX);
}
// Seekers' detection of hidden bot hiders (seek phase): within 5 m, a clear eye line to a point 0.6 m in front of the cell,
// then the hns_pure.h chance per check. A found hider is flushed out.
static void hns_detect(hns_bot_t *s) {
    void *ai = hns_ai_of(s);
    if (!ai) return;
    t3_v3 me = t3_pos(ai);
    int32_t mask = ~T3_RD(int32_t, ai, AI_ENEMYL);
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *h = &g_hns_tab.b[i];
        if (!hns_is_hider(h) || !hns_get_state(h, g_hns_frame) || !hns_nc_ok(h)) continue;
        t3_v3 hp = hns_nc_pos(h->nc);
        float d = t3_dxz(hp, me), ch = hns_detect_chance(d);
        if (ch <= 0.f) continue;
        t3_v3 front = hns_front_of(hp, me);
        if (!hns_lc_take(&g_hns_lc, g_hns_frame) || t3_lc_blocked_h(me, front, CV_EYE_H, mask)) continue;
        if (t3_rand(0.f, 1.f) >= ch) continue;
        g_hns_st_found++;
        LOGI("hns: detect seeker=%d hider=%d d=%.1f", (int)s->pid, (int)h->pid, d);
        hns_do_unhide(h, HNS_UNHIDE_FLUSH);
        h->next_try = g_hns_now + HNS_REHIDE_AFTER_S;
        h->flee_req = 1; h->flee_why = HNS_FLEE_FOUND;   // W2: the found hider runs; the seeker walks at it (H_CHK then acquires)
        float hpf[3] = { hp.x, hp.y, hp.z };
        hns_set_goal(s, hpf, HNS_GOAL_SWEEP, -1, d);
    }
    // N2: the disguised human hider, by the same close-range rule (its stock getters work). A success is a human detection
    // (reason close): the human is found (a normal target for HNS_HFOUND_S) and this seeker engages it (T4b episode).
    uintptr_t hu = hns_human_nc();
    if (!hu || T3_RD(uint8_t, hu, NC_STATUS) == 3) return;
    int lvl = hns_human_disguise(hu);
    if (!hns_human_close_due(&g_hns_hm, lvl, g_hns_t4b_on, g_hns_t4b_cool, g_hns_now)) return;
    t3_v3 hp = hns_nc_pos(hu);
    float d = t3_dxz(hp, me), ch = hns_detect_chance(d);
    if (ch <= 0.f) return;
    t3_v3 front = hns_front_of(hp, me);
    if (!hns_lc_take(&g_hns_lc, g_hns_frame) || t3_lc_blocked_h(me, front, CV_EYE_H, mask)) return;
    if (t3_rand(0.f, 1.f) >= ch) return;
    hns_human_detect(s, HNS_HWHY_CLOSE, d, lvl);
}
// ---- N2: the human hider -------------------------------------------------------------------------------------------
// Its disguise level from the stock getters (hns_disguise_level), -1 when it is not a hider (or GetTeam is not ready).
static int hns_human_raw(uintptr_t hu, int32_t *st, int32_t *bid) {
    *st = *bid = 0;
    if (!hu || hns_human_team(hu) != HNS_TEAM_HIDER) return -1;
    *st = o_gst((void *)hu, 0); *bid = o_gid((void *)hu, 0);
    return hns_disguise_level(*st, *bid);
}
static int hns_human_disguise(uintptr_t hu) { int32_t st, bid; return hns_human_raw(hu, &st, &bid); }
static int32_t hns_human_hp(uintptr_t hu) {
    return hu && hns_fn_ready(T3_RVA_GETHP, 0x6DBD23E9u) ? ((t3_fn_iid)(g_t3_base + T3_RVA_GETHP))((void *)hu, 0) : -1;
}
// One human detection (close: the detection rule; moved / shot: an in-view acquisition on a tell): counted, one log line,
// the human found (normal target for HNS_HFOUND_S), and a T4b episode (does this seeker's attack damage it?) when none runs.
static void hns_human_detect(hns_bot_t *s, int why, float d, int lvl) {
    uintptr_t hu = hns_human_nc();
    int32_t hp = g_hns_hhp >= 0 ? g_hns_hhp : hns_human_hp(hu);   // the T4b verdict compares watcher samples
    g_hns_st_hdet++;
    if (why >= 1 && why <= 3) g_hns_st_hdet_why[why]++;
    hns_human_found(&g_hns_hm, why, g_hns_now);
    if (!g_hns_t4b_on) { g_hns_t4b_on = 1; g_hns_t4b_t0 = g_hns_now; g_hns_t4b_by = s->pid; g_hns_t4b_hp0 = hp; }
    s->chase_until = g_hns_now + HNS_CHASE_S;
    if (++g_hns_lines_hdet <= HNS_HDET_LINES)
        LOGI("hns: human detection seeker=%d reason=%s d=%.1f (%s, hp=%d): a normal target for %.0f s", (int)s->pid,
             hns_hwhy_name(why), d, hns_hd_name(lvl), (int)hp, HNS_HFOUND_S);
}
// One acquisition of the human that took (hns_chk, or Tier 3's re-pick / hearing through hns_t3_took): counted by kind.
// A pick on a tell is a human detection (it starts / extends "found"); N3: a FOUND pick extends the window only while a
// tell is current (hns_pick_extends_found), so a seeker that merely keeps the still block in view no longer refreshes it.
static void hns_human_picked(hns_bot_t *s, int acq, float d, int lvl) {
    if (acq <= HNS_HACQ_NO || acq > HNS_HACQ_SHOT) return;
    g_hns_st_hacq[acq]++;
    int why = hns_hacq_detect_why(acq);
    if (why) { hns_human_detect(s, why, d, lvl); return; }
    int tell = hns_human_tell(&g_hns_hm, g_hns_now);
    if (!hns_pick_extends_found(acq, tell)) return;   // FOUND on sight alone / NORMAL: acquires, the window is untouched
    g_hns_st_found_tell++;
    hns_human_found(&g_hns_hm, tell, g_hns_now);
}
// N3: one bot seeker lets go of the human (hns_seeker_letgo said so). In AttackState it first leaves the state the way the
// stock dead-target branch does (0x4140F28..0x4140F74: SetAttackState(false), a SearchState with delay 2.0, ChangeState),
// because AttackState with a null target does not leave by itself (GetTargetState reads 1); then SetTarget(null), which
// SearchState / WarnningState handle (their target reads sit behind op_Inequality(mTarget, null)). The seeker goes back to
// its W2 sweep at once. 1 = let go; 0 = kept (no safe switch: the SearchState slot did not resolve, or an IFix patch
// refused ChangeState / SetTarget): the target is left as stock has it.
static int hns_let_go(hns_bot_t *s, void *ai) {
    void *st = T3_RD(void *, ai, AI_STATE);
    if (st && t3_is(st, &K_ATTACK)) {
        void *k = hns_search_klass();
        if (!k) {
            if (!g_hns_once_nosearch++) LOGW("hns: N3: the SearchState klass slot did not resolve: seekers in AttackState keep the lost human");
            return 0;
        }
        T3C(t3_fn_setb, T3_RVA_SETATTACK)(ai, 0, 0);   // as stock 0x4140F34 (SetAttackState skips itself while reloading)
        void *ns = T3C(hns_fn_new, HNS_RVA_OBJNEW)(k);
        if (!ns) return 0;
        float delay = HNS_LOST_SEARCH_DELAY;
        memcpy((uint8_t *)ns + HNS_ATTACK_DELAY, &delay, 4);   // SearchState.delay is +0x18 too (0x4140F54); fresh object
        T3C(hns_fn_chst, HNS_RVA_CHANGESTATE)(ai, ns, 0);
        if (T3_RD(void *, ai, AI_STATE) != ns) return 0;      // ChangeState did not take: never null the target in Attack
    }
    T3C(t3_fn_settgt, T3_RVA_SETTARGET)(ai, 0, 0);
    if (T3_RD(void *, ai, AI_TARGET) != 0) return 0;
    s->chase_until = 0.f;                            // no last-seen chase: the sweep answers FindClosetTarget again
    return 1;
}
// N3, every controller tick in the seek phase: the found window's end (hns_human_lapse) and the let-go (hns_human_letgo).
// The disguise level is the watcher's 0.1 s sample (hns_human_tick ran just before). While the human is lost, any bot
// seeker still holding it as its target lets go (the lapse tick, and later a target set by a path outside the N2 gates),
// except a seeker the human hurt within HNS_HURT_KEEP_S (review N3-R2: stock retaliation). A window that ran out, or a
// lapse, while the human is undisguised is closed first (review N3-R1 / N3-R3: a re-disguise is never an instant lapse).
static void hns_human_lost_tick(void) {
    uintptr_t hu = hns_human_nc();
    if (!hu) return;
    int lvl = g_hns_hhp_lvl;
    if (hns_human_unfind(&g_hns_hm, lvl, g_hns_now)) g_hns_st_unfind++;   // review N3-R1 / N3-R3: undisguised closes it
    int lapse = hns_human_lapse(&g_hns_hm, lvl, g_hns_now);
    if (lapse == HNS_LAPSE_LOST) {
        g_hns_hm.lost = 1; g_hns_st_lapse++;
        for (int i = 0; i < HNS_MAX_BOTS; i++) g_hns_tab.b[i].letgo_refused = 0;   // kept / held count seekers per lapse
    }
    int letgo = hns_human_letgo(&g_hns_hm, lvl, g_hns_now), n = 0, kept = 0;
    for (int i = 0; letgo && i < HNS_MAX_BOTS; i++) {
        hns_bot_t *s = &g_hns_tab.b[i];
        if (!s->used || !hns_nc_ok(s) || T3_RD(uint8_t, s->nc, NC_STATUS) == 3 || g_hns_now < s->letgo_next) continue;
        void *ai = hns_ai_of(s);
        if (!ai) continue;
        int tgt = T3_RD(uintptr_t, ai, AI_TARGET) == hu, hurt = hns_hurt_recent(s->human_hurt_t, g_hns_now);
        if (!hns_seeker_letgo(letgo, hns_is_hider(s), tgt, hurt)) {
            if (tgt && hurt && !hns_is_hider(s) && !(s->letgo_refused & 2)) { s->letgo_refused |= 2; g_hns_st_hurt_keep++; }
            continue;
        }
        if (hns_let_go(s, ai)) { n++; g_hns_st_letgo++; }
        else {
            kept++;
            if (!(s->letgo_refused & 1)) { s->letgo_refused |= 1; g_hns_st_letgo_kept++; }
            s->letgo_next = g_hns_now + HNS_LETGO_RETRY_S;
        }
    }
    if (lapse != HNS_LAPSE_LOST || ++g_hns_lines_lost > HNS_LOST_LINES) return;
    float since = hns_lapse_since_last(&g_hns_hm, g_hns_now), span = hns_found_span(&g_hns_hm);
    if (kept)
        LOGI("hns: human hider lost: found lapsed %.1f s after the last detection, tell or hit (found for %.1f s; seekers that "
             "let go: %d; kept it, no safe switch: %d)", since, span, n, kept);
    else
        LOGI("hns: human hider lost: found lapsed %.1f s after the last detection, tell or hit (found for %.1f s; seekers that "
             "let go: %d)", since, span, n);
}
// A gunshot of the local human (H_SHOT, before Tier 3's hearing): the "fired" tell. Knife swings and grenade throws are not
// gunshots (the same return addresses Tier 3 skips); bot weapons (WeaponShoot.isAIPlayer) are ignored.
static void hns_note_shot(void *ws, uintptr_t ra) {
    if (!g_hns_tab.n || !hns_live() || !ws || ((uintptr_t)ws & 7) || !hns_main() || g_hns_ctl_phase != 3) return;
    if (t3_ra_not_gunshot(ra - g_t3_base) || T3_RD(uint8_t, ws, WS_ISAI)) return;
    hns_human_fired(&g_hns_hm, g_hns_now);
}
// Every HNS_HUMAN_EVERY in the seek phase: the human's position (the "moved" tell), HP, and its raw disguise values (one
// line on each change: which of "disguised, not snapped" and "the getters read 0 for the human" the device shows, review
// N2-R1). A drop while it was a hider is a damage event (hns_hit_class): with a bot seeker targeting it (the nearest one,
// if several), or else the seeker of a running T4b episode, a disguised / hidden human's drop is a "T4b hit" (the human
// stays found: normal combat) and an undisguised one's is counted apart; one line is logged; anything else is other damage.
static void hns_human_tick(void) {
    if (g_hns_now < g_hns_hm_next && g_hns_now + 1.f >= g_hns_hm_next) return;
    g_hns_hm_next = g_hns_now + HNS_HUMAN_EVERY;
    uintptr_t hu = hns_human_nc();
    if (!hu) { g_hns_hhp = -1; g_hns_hhp_lvl = -1; return; }
    int32_t rst, rbid;
    int lvl = hns_human_raw(hu, &rst, &rbid);
    if (lvl >= 0 && (rst != g_hns_hraw_st || rbid != g_hns_hraw_bid)) {
        g_hns_hraw_st = rst; g_hns_hraw_bid = rbid;
        if (++g_hns_lines_hstate <= HNS_HSTATE_LINES)
            LOGI("hns: human hider state=%d block=%d (%s)", (int)rst, (int)rbid, hns_hd_name(lvl));
    }
    t3_v3 p = hns_nc_pos(hu);
    if (lvl >= 0 && !t3_is_zero(p)) { float pf[3] = { p.x, p.y, p.z }; hns_human_sample(&g_hns_hm, pf, g_hns_now); }
    int32_t hp = hns_human_hp(hu), prev = g_hns_hhp;
    int prev_lvl = g_hns_hhp_lvl;
    g_hns_hhp = hp; g_hns_hhp_lvl = lvl;
    if (!hns_human_hit(prev, hp, prev_lvl)) return;
    hns_bot_t *by = 0, *ep = 0; float bd = 1e30f;
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *s = &g_hns_tab.b[i];
        if (!s->used || hns_is_hider(s) || !hns_nc_ok(s)) continue;
        if (g_hns_t4b_on && s->pid == g_hns_t4b_by) ep = s;
        void *ai = hns_ai_of(s);
        if (!ai || T3_RD(uintptr_t, ai, AI_TARGET) != hu) continue;
        float d = t3_dxz(hns_nc_pos(s->nc), p);
        if (d < bd) { bd = d; by = s; }
    }
    int hc = hns_hit_class(prev_lvl, by != 0, ep != 0);
    if (hc == HNS_HC_T4B_EPISODE) { by = ep; bd = t3_dxz(hns_nc_pos(ep->nc), p); }
    int found = hns_human_is_found(&g_hns_hm, g_hns_now);
    if (hns_hit_extends_found(hc)) { g_hns_st_t4b_hit++; hns_human_found(&g_hns_hm, 0, g_hns_now); }   // a hit keeps it found
    else if (hc == HNS_HC_UNDISGUISED) g_hns_st_hit_undis++;
    else g_hns_st_hdmg_other++;
    if (++g_hns_lines_t4b > HNS_T4B_LINES) return;
    if (hc == HNS_HC_UNDISGUISED)
        LOGI("hns: bot seeker %d hit the human hider without a disguise (a normal target, not T4b): hp %d->%d, d=%.1f m",
             (int)by->pid, (int)prev, (int)hp, bd);
    else if (by)
        LOGI("hns: T4b: bot seeker %d damaged the human hider: hp %d->%d, %s, d=%.1f m, %s%s", (int)by->pid, (int)prev, (int)hp,
             hns_hd_name(prev_lvl), bd,
             found ? (g_hns_hm.why == HNS_HWHY_CLOSE ? "found (close)" : g_hns_hm.why == HNS_HWHY_MOVED ? "found (moved)" :
                      g_hns_hm.why == HNS_HWHY_SHOT ? "found (shot)" : "found") : "NOT found (stock target kept)",
             hc == HNS_HC_T4B_EPISODE ? " (episode seeker, no longer targeting it)" : "");
    else
        LOGI("hns: human hider lost hp %d->%d (%s) with no bot seeker targeting it (not counted as T4b)", (int)prev, (int)hp,
             hns_hd_name(prev_lvl));
}
// N2 guard for Tier 3's own target switches (B5 re-pick in ai_hooks.c, B3 hearing / damage reaction in aw_tick): -1 = not
// the mode-7 human hider (stock / Tier 3 rules), HNS_HACQ_NO = must not switch to it, else the acquisition kind
// (review N2-R1 / N2-R2). Today these paths read the stock enemy list, which RandomPlayer fills with team 2 / 3 players
// and so stays empty in mode 7 (0x322EFD4: cmp w8,#2; cinc); this is a guard, not an observed path. A re-pick needs a
// tell within HNS_SEE_M (it has its own clear line, no cone); hearing acts on the tell alone (a gunshot it heard).
static int hns_t3_gate(void *ai, void *c, float d, int heard) {
    uintptr_t hu = hns_human_nc();
    if (!hu || (uintptr_t)c != hu) return -1;
    hns_bot_t *b = hns_entry_of_ai(ai);
    if (!b) return -1;
    int lvl = hns_human_disguise(hu);
    if (lvl < 0) return -1;
    if (hns_is_hider(b) || g_hns_ctl_phase != 3 || b->frozen) return HNS_HACQ_NO;
    int acq = hns_human_acq(&g_hns_hm, lvl, g_hns_now);
    if ((acq == HNS_HACQ_MOVED || acq == HNS_HACQ_SHOT) && !heard && !(d < HNS_SEE_M)) return HNS_HACQ_NO;
    return acq;
}
// After such a switch took: counted like hns_chk's (a tell is a human detection with its reason; N3: a FOUND pick extends
// the window only on a current tell).
static void hns_t3_took(void *ai, int acq, float d, int heard) {
    hns_bot_t *b = hns_entry_of_ai(ai);
    if (!b || acq <= HNS_HACQ_NO || acq > HNS_HACQ_SHOT) return;
    g_hns_st_hacq_t3[heard ? 1 : 0]++;
    hns_human_picked(b, acq, d, hns_human_disguise(hns_human_nc()));
}
static void hns_ctl_tick(int phase) {
    if (!g_hns_tab.n || !hns_main() || !g_t3_base) return;   // idle: no draw this match (every non-HnS match)
    int32_t f = T3C(t3_fn_i, T3_RVA_FRAMECOUNT)(0);
    if (f == g_hns_frame && g_hns_now != 0.f) return;        // set_CurPhase can run twice in one frame (Check + Update)
    g_hns_frame = f; g_hns_now = T3C(t3_fn_f, T3_RVA_TIME)(0);
    float now = g_hns_now;
    if (!hns_live()) {                                       // kill switch or cnr_no_hns at run time: voxels out and agents back, once
        if (hns_off_restore_due(&g_hns_tab, g_hns_off_done)) {
            g_hns_off_done = 1;
            int cells = hns_placed_count(&g_hns_tab), frozen = hns_frozen_count(&g_hns_tab);
            hns_cleanup("hns off at run time");
            LOGI("hns: W1 off at run time: %d cell(s) removed, %d frozen agent(s) given back (%d still frozen)", cells, frozen,
                 hns_frozen_count(&g_hns_tab));
            hns_log_stats("off");
        }
        return;
    }
    // The draw (Check) and Update's first set_CurPhase(2) can come in either order, and the controller idles until the
    // table has an entry: the hide clock starts at the first tick that sees phase 2 with roles handed out.
    if (phase == 2 && g_hns_t2 == 0.f) g_hns_t2 = now;
    if (phase != g_hns_ctl_phase) {
        if (phase == 3) {
            g_hns_hm.has_anchor = 0; g_hns_hm.moved_t = g_hns_hm.shot_t = 0.f;   // N2: hide-phase moves are no tell
            g_hns_hraw_st = g_hns_hraw_bid = INT32_MIN;                       // and the first seek sample logs the raw values
            for (int i = 0; i < HNS_MAX_BOTS; i++) {
                hns_bot_t *b = &g_hns_tab.b[i];
                if (!b->used || !hns_nc_ok(b)) continue;
                if (!hns_is_hider(b) && b->frozen) hns_agent(b, 1, "seek phase");
                hns_hidetime_start(b, now);
            }
            hns_sweep_setup();                               // W2: one sweep sector per bot seeker
        }
        if (phase == 4 && !g_hns_cleaned) { g_hns_cleaned = 1; hns_cleanup("round end"); hns_log_stats("round end"); }
        g_hns_ctl_phase = phase;
    }
    if (phase == 4) return;
    if (phase == 3) hns_human_tick();                        // N2: the human's moves and HP (T4b hits)
    if (phase == 3) hns_human_lost_tick();                   // N3: a lapsed window: lost again, seekers let go
    hns_t4b_tick(phase);
    int budget = 1;                                          // at most one managed hide, move, spot or flight per frame
    int dests = 3;                                           // and at most three SetDestination refreshes (W2)
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *b = &g_hns_tab.b[i];
        if (!b->used) continue;
        if (!hns_nc_ok(b)) {                                 // the character is gone: its voxel goes too
            if (b->placed) { int32_t c[3]; memcpy(c, b->cell, sizeof c); hns_unhide(b, HNS_UNHIDE_CLEANUP, f, now); hns_remove_cell(c); }
            continue;
        }
        if (hns_team4_due(b, f)) { hns_set_team(b, HNS_TEAM_SEEKER); LOGI("hns: bot=%d is a seeker now (died as a hider)", (int)b->pid); }
        if (hns_is_hider(b)) {
            uint8_t st = T3_RD(uint8_t, b->nc, NC_STATUS); int32_t hp = T3_RD(int32_t, b->nc, NC_HP);
            if (st == 3 || hp <= 0) {                        // the death rule (ProcessRespawnModeEvent for bots)
                b->frozen = 0;                               // the stock death path disabled the agent; Respawn enables it
                g_hns_st_death++;
                hns_do_unhide(b, HNS_UNHIDE_DEATH);
                b->goal_kind = HNS_GOAL_NONE; b->flee_req = 0;
                continue;
            }
            void *ai = hns_ai_of(b);
            if (phase == 3 && ai) {                          // W2 flee triggers: damaged / found (set by the hooks), nervous
                if (b->placed && !b->flee_req && now >= b->next_detect) {   // (next_detect: a seeker field, free for hiders)
                    b->next_detect = now + HNS_NEAR_EVERY;
                    if (hns_nervous_step(hns_nearest_seeker(hns_nc_pos(b->nc)) < HNS_NEAR_M, now, &b->near_t0, &b->rolled, t3_rand(0.f, 1.f))) {
                        b->flee_req = 1; b->flee_why = HNS_FLEE_NERVOUS;
                    }
                }
                if (b->flee_req && budget > 0) { budget--; hns_flee(b, ai); continue; }
            }
            if (ai && b->goal_kind != HNS_GOAL_NONE && !b->arrived && !b->placed) hns_walk_check(b, ai);
            int has_goal = b->goal_kind != HNS_GOAL_NONE;
            if (budget > 0 && hns_can_hide(b, f) &&
                (hns_hider_hide_due(phase, now, g_hns_t2, b, ai != 0) ||
                 (b->flushed && (!has_goal || b->arrived) &&
                  hns_rehide_due(phase, now, b->unhide_t, hns_nearest_seeker(hns_nc_pos(b->nc)), b->next_try)))) {
                budget--;
                int at_spot = has_goal && b->arrived;
                if (hns_try_hide(b, at_spot ? (b->goal_kind == HNS_GOAL_FLEE ? "flee point" : "spot") : "where it stands")) {
                    if (at_spot) g_hns_st_hid_spot++; else g_hns_st_hid_here++;
                    b->goal_kind = HNS_GOAL_NONE; b->hide_fails = 0;
                } else {
                    b->next_try = now + HNS_HIDE_RETRY_S;
                    if (at_spot && ++b->hide_fails >= HNS_SPOT_HIDE_FAILS) {   // the spot refuses: drop it like a stuck one
                        memcpy(b->bad_goal, b->goal, sizeof b->bad_goal); b->has_bad = 1;
                        b->goal_kind = HNS_GOAL_NONE; b->hide_fails = 0;
                    }
                }
            } else if (phase == 2 && !b->warped && !b->placed && budget > 0) {
                budget--;
                hns_place_hider(b);
            } else if (ai && budget > 0 && hns_spot_due(phase, now, g_hns_t2, b)) {
                budget--;
                if (hns_choose_goal(b, ai, HNS_GOAL_SPOT)) g_hns_st_spot++;
                else { b->spot_tries = HNS_SPOT_REPICKS + 1; g_hns_st_nospot++; }   // no candidate: W1's rule (hide where it stands)
            }
            if (ai && has_goal && b->goal_kind != HNS_GOAL_NONE && !b->arrived && !b->placed && now >= b->next_dest && dests > 0) {
                dests--;
                hns_go(b, ai, b->goal_kind == HNS_GOAL_FLEE ? HNS_SPD_FLEE : HNS_SPD_WALK);
            }
        } else if (phase == 2 && !b->warped && !b->dead && budget > 0) {
            budget--;
            hns_place_seeker(b);
        } else if (phase == 3 && !b->frozen && T3_RD(uint8_t, b->nc, NC_STATUS) != 3) {
            if (now >= b->next_detect) { b->next_detect = now + HNS_DETECT_EVERY; hns_detect(b); }
            if (now >= b->next_onmesh) { b->next_onmesh = now + HNS_ONMESH_EVERY; hns_onmesh_check(b); }
            void *ai = hns_ai_of(b);                         // W2: the sweep, outside a fight
            if (!ai) continue;
            void *stt = T3_RD(void *, ai, AI_STATE);
            if (stt && t3_is(stt, &K_ATTACK)) { b->chase_until = now + HNS_CHASE_S; continue; }
            if (stt && t3_is(stt, &K_PATROL) && now >= b->next_look) {   // blind in stock PatrolState: look ourselves
                b->next_look = now + HNS_LOOK_EVERY;
                hns_patrol_look(ai);
                if (T3_RD(void *, ai, AI_STATE) != stt) { b->chase_until = now + HNS_CHASE_S; continue; }
            }
            if (now < b->chase_until) continue;
            hns_sweep_step(b, ai, &dests);
        }
    }
}
// The battle start (NetworkLogic::Start, from hns_battle_start): the old scene's voxels went with it; free our arrays.
static void hns_w1_reset(void) {
    int n = 0, cells = hns_placed_count(&g_hns_tab);
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *b = &g_hns_tab.b[i];
        if (!b->used) continue;
        n++;
        if (b->pos_gch && g_t3_base) T3C(t3_fn_gfree, T3_RVA_GCH_FREE)(b->pos_gch);
    }
    if (n) LOGI("hns: W1 table reset at the battle start (%d entries, %d cell(s) left with the old scene)", n, cells);
    if (n && !g_hns_cleaned) hns_log_stats("left mid-round");
    memset(&g_hns_tab, 0, sizeof g_hns_tab);
    g_hns_ctl_phase = -1; g_hns_t2 = 0.f; g_hns_human = g_hns_human_native = 0;
    g_hns_nblocks = -1; g_hns_seek_k = 0; g_hns_cleaned = 0; g_hns_now = 0.f;
    g_hns_hide_k = 0; g_hns_nsb = g_hns_nhb = -1; g_hns_off_done = 0;
    g_hns_st_bots = g_hns_st_hide = g_hns_st_hide_fail = g_hns_st_found = g_hns_st_death = g_hns_st_t4fwd = 0;
    g_hns_st_t4body = g_hns_st_warp = g_hns_st_acq = g_hns_st_clean = g_hns_st_offmesh = g_hns_st_hmove = 0;
    g_hns_once_noai = g_hns_lines_t4 = g_hns_lines_body = g_hns_lines_offmesh = 0;
    g_hns_npts = -1; g_hns_nsec = 0; g_hns_sweep_k = 0;
    g_hns_t4b_on = 0; g_hns_t4b_t0 = g_hns_t4b_cool = 0.f; g_hns_t4b_hp0 = g_hns_t4b_by = 0;
    g_hns_st_spot = g_hns_st_nospot = g_hns_st_arrive = g_hns_st_stuck = g_hns_st_hid_spot = g_hns_st_hid_here = 0;
    memset(g_hns_st_flee, 0, sizeof g_hns_st_flee);
    g_hns_st_swept = g_hns_st_sweep_stuck = g_hns_st_hdet = g_hns_st_t4b_hit = g_hns_st_t4b_none = g_hns_st_dest = g_hns_st_goal_ans = g_hns_st_look = 0;
    g_hns_lines_spot = g_hns_lines_flee = g_hns_lines_stuck = 0;
    memset(&g_hns_hm, 0, sizeof g_hns_hm); g_hns_hm_next = 0.f; g_hns_hhp = -1; g_hns_hhp_lvl = -1;
    memset(g_hns_st_hdet_why, 0, sizeof g_hns_st_hdet_why); memset(g_hns_st_hacq, 0, sizeof g_hns_st_hacq);
    g_hns_st_hdmg_other = 0; g_hns_lines_hdet = g_hns_lines_t4b = 0;
    g_hns_st_hit_undis = 0; memset(g_hns_st_hacq_t3, 0, sizeof g_hns_st_hacq_t3);
    g_hns_hraw_st = g_hns_hraw_bid = INT32_MIN; g_hns_lines_hstate = 0;
    g_hns_st_found_tell = g_hns_st_lapse = g_hns_st_letgo = g_hns_st_letgo_kept = 0; g_hns_lines_lost = 0;
    g_hns_st_unfind = g_hns_st_hurt_keep = 0;
}
