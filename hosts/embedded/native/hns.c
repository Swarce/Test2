// hns.c -- hide and seek W0 log lines (design DESIGN_browser_hns_polish.md C.3 step 3, checker K3.4/K3.6). #included by
// boot.c after mapsel.c; compiled unchanged by the host test hns_hosttest.c against fake il2cpp objects. The rules are in
// hns_pure.h (host-tested by hns_selftest.c); the label word and the spawn fallbacks are installed by boot.c's gate thread.
//
// One handler on a TF_FUNC | TF_HNS entry-trace stub (trace_targets.h). It returns 0, so the hooked method always runs
// unchanged. Not behind cnr_diag (functional lines, a few per match); off with files/cnr_no_hns.
//   hns_h_phase  HideNSeekMode::set_CurPhase(HideNSeekGamePhase) 0x33528CC (static, w0 = new phase). Update calls it every
//                frame with the current phase: the no-change path is one atomic exchange. On a real change (the static
//                _curPhase differs) it reads the character list with three managed calls on the game's main thread
//                (NetworkCharacter.GetAllCharacters, NetworkCharacter.GetTeam per character, PhotonNetwork.player), each
//                only after its first word reads the decoded value, and logs:
//                  hns: phase A->B (name) after T ms: chars=N bots=.. humans=.. seek=S hide=H noteam=.. local=ID human=..
//                  hns: chars pid:team<a|H> ...            (edges into 2 and 4: every bot's playerId vs the local id)
//                  hns: draw: ...                          (edge into 2: role RPCs, the human's team, the missing-human case)
//                  hns: round end: ...                     (edge into 4: our reading of the counts, time in the seek phase)
//   hns_note_role the role line of each draw call, called by W1's H_ROLE (hns_bots.c) on
//                NetworkLogic::SendHideNSeekModeAllocRoleRPC(PhotonPlayer target, bool roleIsHider) 0x331FB3C (static):
//                  hns: role rpc #k -> none|player id=.. as seeker|hider    (at most HNS_ROLE_LINES per match)
//                (W0 had an entry trace on that first word; W1's H_ROLE replaced it: K3.1, it needs lr and sp.)
//                Without the group (refused, cnr_no_t3/b2/b3, the kill switch) the edge into 2 says so in one line.
// hns_h_phase also drives W1's per-frame controller (hns_ctl_tick in hns_bots.c) before its own no-change check.
// Managed exceptions (S2 review BIN-1): GetAllCharacters is called only once the static dictionary reads non-null (its
// only throw path); get_player has none; GetTeam is a plain byte read for a bot (NetworkCharacter::get_team, +0xC8) and
// can throw only on the human's path (PhotonNetwork.player or its PlayerLogic null, which Check at the same frame would
// hit too). If it ever throws, cnr_trace_common's CFI unwinds the exception into set_CurPhase's caller (Update / Check),
// where Unity logs it as it would a stock one; that frame's phase store is skipped and the next frame retries.
// Expected; to be confirmed on a device.

#ifndef HNS_FN_ADDR
#define HNS_FN_ADDR(rva) (g_il2cpp_base + (rva))   // the host test maps the RVAs to its fakes
#endif
// managed methods (HTProtect-encrypted at rest; decoded first words, dg6 + chk/w.py)
#define HNS_RVA_GETALLCHARS  0x32B4664ULL   // NetworkCharacter::GetAllCharacters() : List<NetworkCharacter> (static)
#define HNS_W_GETALLCHARS    0xF81E0FFEu    //   str x30,[sp,#-0x20]!
#define HNS_RVA_GETTEAM      0x32A8024ULL   // NetworkCharacter::GetTeam() : Team (byte enum, ldrb at 0x32A1E5C)
#define HNS_W_GETTEAM        0xF81E0FFEu
#define HNS_RVA_GETPLAYER    0x2EEEAECULL   // PhotonNetwork::get_player() : PhotonPlayer (static; ID at +0x10, 0x32A8144)
#define HNS_W_GETPLAYER      0xF81E0FFEu
// HideNSeekMode klass: .got slot -> metadata variable -> Il2CppClass* (set_CurPhase 0x3352950: ldr x20,[slot]; ldr x0,[x20]);
// static fields at klass+0xB8, _curPhase at +0x0; cctor-finished flag at klass+0xE0.
#define HNS_RVA_GOT_MODE     0x73057B8ULL
// NetworkCharacter klass, same chain (GetAllCharacters 0x32B46E0: ldr x19,[slot]; ldr x0,[x19]; ldr x8,[x0,#0xb8];
// ldr x0,[x8,#8]; cbz x0 -> NRE): the static networkCharacters dictionary must be non-null before GetAllCharacters runs.
#define HNS_RVA_GOT_NC       0x72F9A58ULL
#define HNS_NC_ST_DICT       0x8
#define HNS_NC_ISAI          0x88           // NetworkCharacter.isAIplayer
#define HNS_NC_PID           0xCC           // NetworkCharacter.playerId
#define HNS_PP_ID            0x10           // PhotonPlayer.ID
#define HNS_LIST_ITEMS       0x10           // List<T>._items (T[]: elements from +0x20)
#define HNS_LIST_SIZE        0x18           // List<T>._size
#define HNS_MAX_CHARS        32
#define HNS_ROLE_LINES       16

typedef void   *(*hns_fn_obj)(const void *mi);
typedef int32_t (*hns_fn_team)(void *nc, const void *mi);

static volatile int g_hns_seen = -1;     // the phase value set_CurPhase was last called with (reset at the battle start)
static int64_t g_hns_edge_ms;            // when the last real phase change was logged (main thread only)
static int64_t g_hns_seek_ms;            // when phase 3 started (0 = not this match)
static int g_hns_edges;                  // real phase changes logged since the loader started (host test reads it)
static hns_sum_t g_hns_last;             // the summary of the last edge (host test reads it)
static hns_rpc_t g_hns_rpc;              // role RPCs of this match

// W1 (hns_bots.c, #included by ai_hooks.c later in boot.c; the host test defines its own): the per-frame controller, driven
// from set_CurPhase (Update calls it every frame with the current phase, on the master client = the local game), and the
// table reset at the battle start.
#ifndef HNS_W1_EXTERNAL
static void hns_ctl_tick(int phase);
static void hns_w1_reset(void);
static int hns_w1_live(void);            // group "hns" installed and not switched off (the kill switch included)
#endif

static int64_t hns_now_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}
static int hns_ptr(uintptr_t addr, uintptr_t *out) {
    *out = 0;
    return safe_read(addr, out, 8) || *out < 0x10000 || (*out & 7) ? -1 : 0;
}
// 1 when the managed method's first word reads its decoded value (decoded, right build): only then is it called.
static int hns_fn_ready(uint64_t rva, uint32_t expect) {
    uint32_t w = 0;
    return read_word(g_il2cpp_base + rva, &w) == 0 && w == expect;
}
// HideNSeekMode._curPhase, or -1 while the class is not resolved / initialised.
static int hns_read_phase(void) {
    uintptr_t var = 0, k = 0, st = 0; uint32_t cctor = 0; int32_t p = -1;
    if (hns_ptr(g_il2cpp_base + HNS_RVA_GOT_MODE, &var) || hns_ptr(var, &k) || safe_read(k + 0xE0, &cctor, 4) || !cctor ||
        hns_ptr(k + 0xB8, &st) || safe_read(st, &p, 4))
        return -1;
    return p;
}
// 1 when NetworkCharacter's class is initialised and its static dictionary is set: GetAllCharacters then has no throw
// path (its only one is the null dictionary, 0x32B4704 cbz -> 0x32B4758 NRE).
static int hns_dict_ready(void) {
    uintptr_t var = 0, k = 0, st = 0, dict = 0; uint32_t cctor = 0;
    return !(hns_ptr(g_il2cpp_base + HNS_RVA_GOT_NC, &var) || hns_ptr(var, &k) || safe_read(k + 0xE0, &cctor, 4) || !cctor ||
             hns_ptr(k + 0xB8, &st) || hns_ptr(st + HNS_NC_ST_DICT, &dict));
}
static int32_t hns_local_id(void) {
    int32_t id = -1;
    if (!hns_fn_ready(HNS_RVA_GETPLAYER, HNS_W_GETPLAYER)) return -1;
    uintptr_t pp = (uintptr_t)((hns_fn_obj)HNS_FN_ADDR(HNS_RVA_GETPLAYER))(0);
    if (pp && safe_read(pp + HNS_PP_ID, &id, 4)) id = -1;
    return id;
}
// The character list; returns its size (may exceed `cap`; only the first `cap` are filled) or -1 if unreadable.
static int hns_gather(hns_char_t *out, int cap, int *filled) {
    *filled = 0;
    if (!hns_fn_ready(HNS_RVA_GETALLCHARS, HNS_W_GETALLCHARS) || !hns_fn_ready(HNS_RVA_GETTEAM, HNS_W_GETTEAM) ||
        !hns_dict_ready())
        return -1;
    uintptr_t list = (uintptr_t)((hns_fn_obj)HNS_FN_ADDR(HNS_RVA_GETALLCHARS))(0), items = 0;
    int32_t size = 0;
    if (!list || hns_ptr(list + HNS_LIST_ITEMS, &items) || safe_read(list + HNS_LIST_SIZE, &size, 4) || size < 0 || size > 4096)
        return -1;
    hns_fn_team team = (hns_fn_team)HNS_FN_ADDR(HNS_RVA_GETTEAM);
    for (int i = 0; i < size && *filled < cap; i++) {
        uintptr_t nc = 0;
        if (hns_ptr(items + 0x20 + (uintptr_t)i * 8, &nc)) continue;
        hns_char_t *c = &out[*filled];
        uint8_t ai = 0; int32_t pid = -1;
        if (safe_read(nc + HNS_NC_ISAI, &ai, 1) || safe_read(nc + HNS_NC_PID, &pid, 4)) continue;
        c->is_ai = ai ? 1 : 0; c->pid = pid; c->team = team((void *)nc, 0) & 0xFF;
        (*filled)++;
    }
    return size;
}

static uintptr_t hns_h_phase(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a1; (void)a2; (void)a3; (void)a4;
    int np = (int)(uint32_t)a0;
    hns_ctl_tick(np);                                // W1: bot roles, hiding, death rule, cleanup (cheap when idle)
    int prev = __atomic_exchange_n(&g_hns_seen, np, __ATOMIC_RELAXED);
    if (prev == np) return 0;                        // every frame: the same phase again
    int cur = hns_read_phase();
    if (!hns_phase_is_change(cur, np)) return 0;     // the stock setter returns early: no change
    int64_t now = hns_now_ms(), since = g_hns_edge_ms ? now - g_hns_edge_ms : 0;
    g_hns_edge_ms = now;
    g_hns_edges++;
    if (np == 3) g_hns_seek_ms = now;
    hns_char_t ch[HNS_MAX_CHARS];
    int filled = 0, n = hns_gather(ch, HNS_MAX_CHARS, &filled);
    int32_t local = hns_local_id();
    hns_summarize(ch, filled, local, &g_hns_last);
    if (n < 0) {
        g_hns_last.n = -1;
        LOGW("hns: phase %d->%d (%s) after %lld ms: character list not readable", cur, np, hns_phase_name(np), (long long)since);
        return 0;
    }
    g_hns_last.n = n;
    const hns_sum_t *s = &g_hns_last;
    LOGI("hns: phase %d->%d (%s) after %lld ms: chars=%d bots=%d humans=%d seek=%d hide=%d noteam=%d local=%d human=%s team=%d%s",
         cur, np, hns_phase_name(np), (long long)since, s->n, s->bots, s->humans, s->seek, s->hide, s->noteam, (int)local,
         s->human_present ? "in-list" : "MISSING", s->human_team, s->collide ? " (a bot has the local actor id)" : "");
    if (np == 2 || np == 4) {
        char buf[400];
        hns_format_chars(ch, filled, local, buf, sizeof buf);
        LOGI("hns: chars %s%s", buf, n > filled ? " (list longer than logged)" : "");
    }
    if (np == 2) {
        hns_rpc_t r = g_hns_rpc;
        LOGI("hns: draw: N=%d -> the stock draw picks %d seeker(s); role rpcs=%d (seeker %d, hider %d; to nobody %d, to the local "
             "player %d); human %s team %d%s", s->n, hns_draw_seekers(s->n), r.n, r.seek, r.hide, r.to_none, r.to_local,
             s->human_present ? "in the list," : "NOT in the list,", s->human_team,
             s->human_present ? "" : " (W1 needs the human fallback: HideNSeekModeAllocRole at the 1->2 edge)");
        // the role lines and these counters come from W1's H_ROLE: without the group they stay empty (S4 review R8)
        if (!hns_w1_live())
            LOGI("hns: W1 group hns not installed or switched off: no bot roles and no role lines this match (the stock draw "
                 "runs; see the t3 group lines at the start)");
    }
    if (np == 4) {
        long long seek_ms = g_hns_seek_ms ? (long long)(now - g_hns_seek_ms) : -1;
        LOGI("hns: round end: %s; seek phase lasted %lld ms (-1 = not reached); role rpcs=%d",
             hns_end_reading(s, g_hns_seek_ms != 0), seek_ms, g_hns_rpc.n);
    }
    return 0;
}

// The role line of one draw call (W1: called by H_ROLE in hns_bots.c, which replaced W0's entry trace on the same first
// word; checker K3.1). Logs and counts what the stock RPC would deliver: target none (a bot) or a player.
static void hns_note_role(uintptr_t target, int hider, int32_t local) {
    int32_t id = -1;
    if (target && safe_read(target + HNS_PP_ID, &id, 4)) id = -1;
    hns_rpc_add(&g_hns_rpc, target != 0, id, local, hider);
    if (g_hns_rpc.n <= HNS_ROLE_LINES)
        LOGI("hns: role rpc #%d -> %s id=%d as %s%s", g_hns_rpc.n, target ? "player" : "none", (int)id, hider ? "hider" : "seeker",
             target && local >= 0 && id == local ? " (the local player)" : "");
}

// A new battle (NetworkLogic::Start): phase and role bookkeeping belong to the previous one.
static void hns_battle_start(void) {
    __atomic_store_n(&g_hns_seen, -1, __ATOMIC_RELAXED);
    g_hns_edge_ms = 0; g_hns_seek_ms = 0;
    memset(&g_hns_rpc, 0, sizeof g_hns_rpc);
    hns_w1_reset();
}
