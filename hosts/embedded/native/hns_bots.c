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
// And, inside the Tier 3 hooks (ai_hooks.c): H_EXEC skips AttackState for hiders and frozen seekers, H_CHK does the
// mode-7 targeting (hns_chk), H_DMG re-enables a hidden hider's agent before a lethal hit (hns_pre_dmg) and counts hits on a
// hidden bot's own hitbox (T4). The per-frame controller (hns_ctl_tick) runs from hns.c's set_CurPhase handler: the mode's
// Update calls set_CurPhase every frame on the master client, which offline is the local game.
//
// Managed calls happen only on the main thread, only on transitions (the role, a hide, an unhide, a death, a bot placed),
// never per frame per bot, and only after their first word read its decoded value (group sentinels). Every log line starts
// with `hns:`; they are functional (not behind cnr_diag) and rare. Expected; to be confirmed on a device.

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
static t3_v3 hns_nc_pos(uintptr_t nc) { return t3_alive((void *)nc) ? t3_pos((void *)nc) : t3v(0, 0, 0); }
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
}
// H_CHK: -1 = not a tracked mode-7 bot (stock), else the answer (0/1). Seekers in the seek phase acquire the nearest hider
// that is not hidden, in view and in line of sight (SetTarget + true: the caller switches to AttackState).
static int hns_chk(void *ai, float angle) {
    hns_bot_t *b = hns_entry_of_ai(ai);
    if (!b) return -1;
    if (hns_is_hider(b) || g_hns_ctl_phase != 3 || b->frozen || !hns_nc_ok(b)) return 0;
    t3_v3 me = t3_pos(ai);
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);
    if (!t3_alive(tr)) return 0;
    t3_q q = T3C(t3_fn_getq, T3_RVA_GETROT)(tr, 0);
    float fx = 2.f * (q.x * q.z + q.w * q.y), fz = 1.f - 2.f * (q.x * q.x + q.y * q.y);
    int32_t mask = ~T3_RD(int32_t, ai, AI_ENEMYL);
    void *best = 0; float bd = HNS_SEE_M;
    for (int i = 0; i <= HNS_MAX_BOTS; i++) {
        uintptr_t c = 0;
        if (i < HNS_MAX_BOTS) {
            hns_bot_t *h = &g_hns_tab.b[i];
            if (!hns_is_hider(h) || hns_get_state(h, g_hns_frame) || !hns_nc_ok(h)) continue;
            c = h->nc;
        } else {                                     // the human, while a hider and not hidden
            c = g_hns_human;
            uintptr_t nat = 0;
            if (!c || safe_read(c + UO_CACHED, &nat, 8) || !nat || nat != g_hns_human_native) continue;
            if (!hns_fn_ready(HNS_RVA_GETTEAM, HNS_W_GETTEAM) || ((hns_fn_team)(g_t3_base + HNS_RVA_GETTEAM))((void *)c, 0) != HNS_TEAM_HIDER) continue;
            if (o_gst((void *)c, 0) != 0) continue;
        }
        if (T3_RD(uint8_t, c, NC_STATUS) == 3) continue;
        t3_v3 p = hns_nc_pos(c);
        float d = t3_dxz(p, me);
        if (d >= bd || !hns_in_cone(fx, fz, p.x - me.x, p.z - me.z, angle)) continue;
        if (!hns_lc_take(&g_hns_lc, g_hns_frame) || t3_lc_blocked_h(me, p, CV_EYE_H, mask)) continue;
        best = (void *)c; bd = d;
    }
    if (!best) return 0;
    T3C(t3_fn_settgt, T3_RVA_SETTARGET)(ai, best, 0);
    if (T3_RD(void *, ai, AI_TARGET) != best) return 0;
    g_hns_st_acq++;
    return 1;
}

// ---- the controller ---------------------------------------------------------------------------------------------------
static void hns_log_stats(const char *when) {
    LOGI("hns: W1 %s: bots=%u hides=%u (failed %u) found=%u deaths=%u seekers placed=%u acquired=%u T4a forwarded=%u "
         "T4 body hits while hidden=%u cleanup cells=%u off-mesh moves=%u hiders moved off seeker births=%u", when, g_hns_st_bots,
         g_hns_st_hide, g_hns_st_hide_fail, g_hns_st_found, g_hns_st_death, g_hns_st_warp, g_hns_st_acq, g_hns_st_t4fwd,
         g_hns_st_t4body, g_hns_st_clean, g_hns_st_offmesh, g_hns_st_hmove);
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
static int hns_try_hide(hns_bot_t *b) {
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
    LOGI("hns: hide bot=%d id=%d cell=%d,%d,%d ok=1", (int)b->pid, (int)b->block, (int)cell[0], (int)cell[1], (int)cell[2]);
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
        float dx = me.x - hp.x, dz = me.z - hp.z, l = sqrtf(dx * dx + dz * dz);
        t3_v3 front = l > 0.01f ? t3v(hp.x + dx / l * 0.6f, hp.y, hp.z + dz / l * 0.6f) : hp;
        if (!hns_lc_take(&g_hns_lc, g_hns_frame) || t3_lc_blocked_h(me, front, CV_EYE_H, mask)) continue;
        if (t3_rand(0.f, 1.f) >= ch) continue;
        g_hns_st_found++;
        LOGI("hns: detect seeker=%d hider=%d d=%.1f", (int)s->pid, (int)h->pid, d);
        hns_do_unhide(h, HNS_UNHIDE_FLUSH);
        h->next_try = g_hns_now + HNS_REHIDE_AFTER_S;
    }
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
        if (phase == 3)
            for (int i = 0; i < HNS_MAX_BOTS; i++) {
                hns_bot_t *b = &g_hns_tab.b[i];
                if (!b->used || !hns_nc_ok(b)) continue;
                if (!hns_is_hider(b) && b->frozen) hns_agent(b, 1, "seek phase");
                hns_hidetime_start(b, now);
            }
        if (phase == 4 && !g_hns_cleaned) { g_hns_cleaned = 1; hns_cleanup("round end"); hns_log_stats("round end"); }
        g_hns_ctl_phase = phase;
    }
    if (phase == 4) return;
    int budget = 1;                                          // at most one managed hide or seeker move per frame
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
                continue;
            }
            if (budget > 0 && hns_can_hide(b, f) &&
                (hns_hide_due(phase, now, g_hns_t2, b->next_try) ||
                 (b->flushed && hns_rehide_due(phase, now, b->unhide_t, hns_nearest_seeker(hns_nc_pos(b->nc)), b->next_try)))) {
                budget--;
                if (!hns_try_hide(b)) b->next_try = now + HNS_HIDE_RETRY_S;
            } else if (phase == 2 && !b->warped && !b->placed && budget > 0) {
                budget--;
                hns_place_hider(b);
            }
        } else if (phase == 2 && !b->warped && !b->dead && budget > 0) {
            budget--;
            hns_place_seeker(b);
        } else if (phase == 3 && !b->frozen && T3_RD(uint8_t, b->nc, NC_STATUS) != 3) {
            if (now >= b->next_detect) { b->next_detect = now + HNS_DETECT_EVERY; hns_detect(b); }
            if (now >= b->next_onmesh) { b->next_onmesh = now + HNS_ONMESH_EVERY; hns_onmesh_check(b); }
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
}
