using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Cnr.Tests;

/// <summary>Hide and seek W0, W1 and W2 in the loader (docs/design/hide-and-seek.md): the tables of
/// hosts/embedded/native/hns_pure.h and the two TF_HNS rows of trace_targets.h, read as text so the C side and these
/// checks cannot drift; plus one real-game test that checks the clear-at-rest words against the player's own
/// libil2cpp.so (CNR_XAPK; reads four words in memory, writes nothing, skips without it).</summary>
public sealed partial class HideAndSeekLoaderTests
{
    private const ulong EncLo = 0x2CC6000, EncHi = 0x36C6000;   // HTProtect-encrypted at rest (decoded words in the tables)

    private static string Native(string file) => File.ReadAllText(LoaderPools.RepoFile("hosts", "embedded", "native", file));

    private static uint Hex(string s) => uint.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static ulong Hex64(string s) => ulong.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static (ulong Rva, uint Expect, uint Word) LabelRow()
    {
        var m = LabelRx().Match(Native("hns_pure.h"));
        Assert.True(m.Success, "HNS_WORD_PATCHES row not found");
        return (0x44C7D34UL, Hex(m.Groups[1].Value), Hex(m.Groups[2].Value));
    }

    private static List<(int List, ulong Rva, uint Expect)> SpawnRows() =>
        SpawnRx().Matches(Native("hns_pure.h"))
            .Select(m => (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Hex64(m.Groups[2].Value), Hex(m.Groups[3].Value)))
            .ToList();

    private static uint B(ulong from, ulong to) => 0x14000000u | (uint)(((long)(to - from) >> 2) & 0x03FFFFFF);

    [Fact]
    public void The_wait_label_word_turns_the_b_le_into_a_b_to_the_countdown_block()
    {
        var (rva, expect, word) = LabelRow();
        Assert.Matches(new Regex(@"#define\s+HNS_LABEL_RVA\s+0x44C7D34ULL"), Native("hns_pure.h"));
        Assert.Equal(0x5400030Du, expect);                                    // b.le 0x44C7D94
        Assert.Equal(0xDu, expect & 0xF);                                      // cond le
        Assert.Equal(0x44C7D94UL, rva + ((expect >> 5) & 0x7FFFF) * 4);
        Assert.Equal(B(rva, 0x44C7D94UL), word);                               // b 0x44C7D94 (user decision: countdown)
        Assert.True(rva >= EncHi, "the label site is clear at rest");
    }

    [Fact]
    public void The_spawn_fallbacks_cover_the_seeker_hider_and_wait_lists()
    {
        var rows = SpawnRows();
        Assert.Equal([4, 5, 6], rows.Select(r => r.List));
        foreach (var (list, rva, expect) in rows)
        {
            Assert.Equal(0xF9400261u, expect & 0xFFC003FFu);                    // ldr x1, [x19, #imm]
            var field = ((expect >> 10) & 0xFFF) * 8;
            Assert.Equal(0x78u + 8u * (uint)(list - 4), field);                // seeker_Spawn +0x78, hider +0x80, wait +0x88
            Assert.Equal(0x32FCCC8UL + 0x0CUL * (ulong)(list - 2), rva);        // the switch cases are 12 bytes apart
            Assert.InRange(rva, EncLo, EncHi - 1);                              // decoded words; the loader waits for them
        }
    }

    [Fact]
    public void The_hide_and_seek_log_hooks_are_functional_and_switchable()
    {
        var t = Native("trace_targets.h");
        var table = t[t.IndexOf("TRACE_TARGETS[] = {", StringComparison.Ordinal)..];
        var phase = Row(table, "HideNSeekMode::set_CurPhase");
        Assert.Equal((0x33528CCUL, 0xA9BE57FEu, "hns_h_phase"), (phase.Rva, phase.Expect, phase.Handler));
        Assert.Equal(["TF_FUNC", "TF_HNS", "TF_NOHITLOG"], phase.Flags);   // per-frame site: no per-hit trace lines
        // W1 replaced W0's role trace row with the Tier 3 hook H_ROLE on the same first word: no trace row may remain
        Assert.DoesNotContain("0x331FB3CULL, 0xD10103FFu", table, StringComparison.Ordinal);
        Assert.DoesNotContain("hns_h_role", t, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"#define\s+CNR_TRACE_HNS_EXPECTED\s+1\b"), t);
        Assert.Matches(new Regex(@"#define\s+CNR_MARKER_NO_HNS\s+""cnr_no_hns"""), t);
        // never behind cnr_diag: no TF_DIAG row carries TF_HNS
        Assert.DoesNotMatch(new Regex(@"TF_DIAG[^}\n]*TF_HNS|TF_HNS[^}\n]*TF_DIAG"), table);
        // the gate thread follows the same switch for the hooks, the label word and the spawn fallbacks
        var boot = Native("boot.c");
        Assert.Matches(new Regex(@"cnr_trace_wanted\(\s*TRACE_TARGETS\[i\]\.flags\s*,\s*g_diag\s*,\s*g_no_hns\s*,\s*g_no_rooms\s*\)"), boot);
        Assert.Matches(new Regex(@"if\s*\(\s*!\s*hns_w0_wanted\(\s*g_no_hns\s*\)\s*\)"), boot);
        Assert.Matches(new Regex(@"apply_early_words\(\s*HNS_WORD_PATCHES\s*,"), boot);
        Assert.Matches(new Regex(@"install_spawn_case\("), boot);
        Assert.Matches(new Regex(@"#include\s+""hns\.c"""), boot);
    }

    private static (ulong Rva, uint Expect, string[] Flags, string Handler) Row(string table, string name)
    {
        var m = new Regex(@"\{\s*""" + Regex.Escape(name) + @"""\s*,\s*(0x[0-9A-F]+)ULL\s*,\s*(0x[0-9A-F]+)u\s*,\s*([A-Z_|\s]+?)\s*,\s*(\w+)\s*\}")
            .Match(table);
        Assert.True(m.Success, $"TRACE_TARGETS row {name} not found");
        var flags = m.Groups[3].Value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Array.Sort(flags, StringComparer.Ordinal);
        return (Hex64(m.Groups[1].Value), Hex(m.Groups[2].Value), flags, m.Groups[4].Value);
    }

    [Fact]
    public void The_clear_words_match_the_players_libil2cpp()
    {
        var lib = ReadLibIl2cpp();
        var (rva, expect, _) = LabelRow();
        Assert.Equal(0x71004E9Fu, Word(lib, rva - 4));                          // cmp w20, #0x13
        Assert.Equal(expect, Word(lib, rva));                                   // b.le 0x44C7D94
        Assert.Equal(0x900174A8u, Word(lib, 0x44C7D94UL));                      // adrp x8 (the countdown block's key load)
        // the encrypted sites must NOT read their decoded words on disk (else the range note above is wrong)
        foreach (var (_, srva, sexpect) in SpawnRows()) Assert.NotEqual(sexpect, Word(lib, srva));
    }

    // ---- W1: the Tier 3 group "hns" (ai_hooks.c + hns_bots.c) ---------------------------------------------------------

    private static List<(string Name, ulong Rva, uint Expect, string Fn, int Shape)> HnsHooks()
    {
        var a = Native("ai_hooks.c");
        var block = a[a.IndexOf("static t3_hook_t g_t3_hooks_hns[] = {", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("};", StringComparison.Ordinal)];
        var p = Native("hns_pure.h");
        ulong Val(string tok)
        {
            if (tok.StartsWith("0x", StringComparison.Ordinal)) return Hex64(tok.TrimEnd('u', 'U', 'L'));
            var m = new Regex(@"#define\s+" + Regex.Escape(tok) + @"\s+(0x[0-9A-F]+)").Match(p);
            Assert.True(m.Success, $"{tok} not defined in hns_pure.h");
            return Hex64(m.Groups[1].Value);
        }
        return HookRx().Matches(block).Select(m => (m.Groups[1].Value, Val(m.Groups[2].Value.Replace("(uint32_t)", "", StringComparison.Ordinal).Trim()),
            (uint)Val(m.Groups[3].Value), m.Groups[4].Value, int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture))).ToList();
    }

    [Fact]
    public void The_hns_group_hooks_the_role_rpc_the_four_getters_the_disguise_hitbox_and_the_patrol_goal()
    {
        var hooks = HnsHooks();
        Assert.Equal(
        [
            ("NetworkLogic::SendHideNSeekModeAllocRoleRPC", 0x331FB3CUL, 0xD10103FFu, "h_role", 1),   // mov x4,sp slot (K3.1)
            ("NetworkCharacter::GetHideNSeekState", 0x32AABECUL, 0xF81E0FFEu, "h_gst", 0),
            ("NetworkCharacter::GetHideNSeekBlockPosition", 0x32AACC0UL, 0xF81E0FFEu, "h_gpos", 0),
            ("NetworkCharacter::GetHideNSeekBlockID", 0x32AADACUL, 0xF81E0FFEu, "h_gid", 0),
            ("NetworkCharacter::GetHideNSeekHideTime", 0x32AAE80UL, 0xF81E0FFEu, "h_ght", 0),
            ("HitBox_Player::TakeDamage", 0x320D840UL, 0xD106C3FFu, "h_hbx", 0),
            ("AILogic::FindFarTarget", 0x322EA68UL, 0xD102C3FFu, "h_far", 0),            // W2: PatrolState's goal
        ], hooks);
        Assert.All(hooks, h => Assert.InRange(h.Rva, EncLo, EncHi - 1));      // decoded words: the install waits for them
        var a = Native("ai_hooks.c");
        // the group needs core, b2 (targeting) and b3 (damage), and cnr_no_hns turns it off with W0
        Assert.Matches(new Regex(@"\{\s*""hns"",\s*T3_MARKER_HNS,\s*g_t3_hooks_hns,.*&g_hns_w1,\s*0,\s*T3G_B3,\s*T3G_B2\s*\}"), a);
        Assert.Matches(new Regex(@"#define\s+T3_MARKER_HNS\s+""/data/data/com\.joydo\.minestrikenew/files/""\s+CNR_MARKER_NO_HNS"), a);
        Assert.Matches(new Regex(@"#include\s+""hns_bots\.c"""), a);
        Assert.Matches(new Regex(@"hns_encode_role_slot\(\s*s\s*,"), a);
        // the hooks inside Tier 3: AttackState skipped for hiders, mode-7 targeting, the pre-damage step
        Assert.Matches(new Regex(@"if\s*\(\s*hns_exec_skip_ai\(\s*ai\s*\)\s*\)\s*return;"), a);
        Assert.Matches(new Regex(@"int\s+r\s*=\s*hns_chk\(\s*ai\s*,\s*angle\s*\)"), a);
        Assert.Matches(new Regex(@"hns_pre_dmg\(\s*ai\s*,\s*a\s*\)"), a);
        // the controller runs from the per-frame set_CurPhase handler
        Assert.Matches(new Regex(@"hns_ctl_tick\(\s*np\s*\)"), Native("hns.c"));
        // W2: SearchState's FindClosetTarget (core's H_CLOSE) answers a tracked bot's goal first, as H_FAR does
        Assert.Matches(new Regex(@"h_closest\([^)]*\)\s*\{\s*g_st_close\+\+;\s*\{\s*t3_v3\s+g;\s*if\s*\(\s*hns_goal_of\(\s*ai\s*,\s*&g\s*\)\s*\)\s*return\s+g;"), a);
        Assert.Matches(new Regex(@"static\s+t3_v3\s+h_far\([^)]*\)\s*\{\s*t3_v3\s+g;\s*if\s*\(\s*hns_goal_of\(\s*ai\s*,\s*&g\s*\)\s*\)\s*return\s+g;\s*return\s+o_far\("), Native("hns_bots.c"));
        // W2: a seeker in PatrolState (blind in stock) runs the mode-7 acquisition and enters AttackState itself
        Assert.Matches(new Regex(@"t3_is\(\s*stt\s*,\s*&K_PATROL\s*\)"), Native("hns_bots.c"));
        Assert.Matches(new Regex(@"#define\s+HNS_RVA_GOT_ATTACK\s+0x7304AE0ULL"), Native("hns_pure.h"));
        // the W2 site is one a trace row may never take (trace_targets.h forbidden list)
        Assert.Contains("0x322EA68ULL", Native("trace_targets.h"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_slab_window_test_counts_every_trace_row_and_every_tier3_slot()
    {
        // boot_selftest's slab window takes the entry traces and the hns sites from trace_targets.h itself; the core / b2 /
        // b3 Tier 3 sites are listed there by hand, so each hook row of ai_hooks.c outside the hns group (and outside the
        // default-off T3_ENABLE_HOP block) must have its 0x28 slot in that list.
        var b = Native("boot_selftest.c");
        Assert.Matches(new Regex(@"#include\s+""trace_targets\.h"""), b);
        Assert.Matches(new Regex(@"total\s*=\s*N_TRACE_TARGETS\s*\+\s*n_other\s*\+\s*N_CNR_TRACE_FORBIDDEN"), b);
        Assert.Matches(new Regex(@"rva\s*=\s*TRACE_TARGETS\[i\]\.rva;\s*size\s*=\s*0x38;"), b);
        var a = Regex.Replace(Native("ai_hooks.c"), @"#if\s+T3_ENABLE_HOP.*?#endif", "", RegexOptions.Singleline);
        var defs = Regex.Matches(a, @"#define\s+(T3_RVA_\w+)\s+(0x[0-9A-F]+)u")
            .ToDictionary(m => m.Groups[1].Value, m => Hex64(m.Groups[2].Value));
        var rows = Regex.Matches(a, @"\{\s*""[^""]+"",\s*(T3_RVA_\w+),\s*0x[0-9A-F]+u,\s*[01],\s*\(void \*\)h_\w+")
            .Select(m => defs[m.Groups[1].Value]).ToList();
        Assert.Equal(10, rows.Count);                                          // core 5, b2 2, b3 3
        foreach (var rva in rows)
            Assert.Matches(new Regex(@"\{\s*0x" + rva.ToString("X", CultureInfo.InvariantCulture) + @"\s*,\s*0x28\s*\}"), b);
        Assert.Equal(HnsHooks().Count, Regex.Matches(Native("trace_targets.h").Split("CNR_TRACE_FORBIDDEN_RVAS[] =")[1].Split(';')[0], @"0x[0-9A-F]+ULL").Count);
    }

    [Fact]
    public void The_w1_sites_are_encrypted_on_disk_and_the_clear_helpers_match_the_players_libil2cpp()
    {
        var lib = ReadLibIl2cpp();
        foreach (var h in HnsHooks()) Assert.NotEqual(h.Expect, Word(lib, h.Rva));   // encrypted at rest: decoded words differ
        // the clear helpers W1 calls (sentinels of the group): Behaviour.set_enabled, Transform.set_position, il2cpp exports
        Assert.Equal(0xA9BE57FEu, Word(lib, 0x6CD758CUL));
        Assert.Equal(0xD100C3FFu, Word(lib, 0x6CE6AE0UL));
        Assert.Equal(0x1400C5CDu, Word(lib, 0x2BF4474UL));   // il2cpp_array_new
        Assert.Equal(0x12000021u, Word(lib, 0x2BF4C2CUL));   // il2cpp_gchandle_new
        Assert.Equal(0x14002F44u, Word(lib, 0x2BF4454UL));   // il2cpp_get_corlib
        Assert.Equal(0x14007DABu, Word(lib, 0x2BF44C4UL));   // il2cpp_class_from_name
        // W2's PatrolState look enters AttackState as SearchState does: the klass slot load, the delay store, object_new
        Assert.Equal(0xF9457108u, Word(lib, 0x4140E58UL));   // ldr x8,[x8,#0xae0]
        Assert.Equal(0xB9001808u, Word(lib, 0x4140E74UL));   // str w8,[x0,#0x18]
        Assert.Equal(0x1401912Cu, Word(lib, 0x2BC1CDCUL));   // b Object::New
        // the live words the look decodes (stock on disk; the loader's Tier 1/2 rows rewrite 0x4140E3C and 0x4140E68)
        Assert.Equal(0x52A84908u, Word(lib, 0x4140E3CUL));   // mov w8,#50.0 (SearchState CheckEnemy angle)
        Assert.Equal(0x529999A8u, Word(lib, 0x4140E64UL));   // mov w8,#0xcccd
        Assert.Equal(0x72A7C988u, Word(lib, 0x4140E68UL));   // movk w8,#0x3e4c,lsl #16 (delay 0.2)
        Assert.Equal(0x52A86908u, Word(lib, 0x4141570UL));   // mov w8,#200.0 (PatrolState SetAngleSpeed, HNS_ANGLE_SPD)
        // N3's let-go copies AttackState's dead-target branch: SetAttackState(false), the SearchState slot, delay 2.0, ChangeState
        Assert.Equal(0x97C3BA14u, Word(lib, 0x4140F34UL));   // bl AILogic::SetAttackState (0x322F784)
        Assert.Equal(0xF9453508u, Word(lib, 0x4140F3CUL));   // ldr x8,[x8,#0xa68] (HNS_RVA_GOT_SEARCH 0x7304A68)
        Assert.Equal(0x52A80008u, Word(lib, 0x4140F48UL));   // mov w8,#0x40000000 (2.0, HNS_LOST_SEARCH_DELAY)
        Assert.Equal(0xB9001808u, Word(lib, 0x4140F54UL));   // str w8,[x0,#0x18] (SearchState.delay)
        Assert.Equal(0x17C3AEFDu, Word(lib, 0x4140F74UL));   // b AILogic::ChangeState (0x322CB68)
    }

    [Fact]
    public void N2_bot_seekers_acquire_a_disguised_human_only_close_on_a_tell_or_once_found()
    {
        var p = Native("hns_pure.h");
        var b = Native("hns_bots.c");
        var a = Native("ai_hooks.c");
        // the values: the close range is the bot hiders' detection range (5 m); a small move, a few seconds, a found window
        Assert.Matches(new Regex(@"#define\s+HNS_DETECT_M\s+5\.0f"), p);
        Assert.Matches(new Regex(@"#define\s+HNS_HMOVE_M\s+1\.0f"), p);
        Assert.Matches(new Regex(@"#define\s+HNS_HTELL_S\s+3\.0f"), p);
        Assert.Matches(new Regex(@"#define\s+HNS_HFOUND_S\s+10\.0f"), p);
        // a disguised, still, unfound human is never acquired in view; an undisguised one is a normal target
        Assert.Matches(new Regex(@"if\s*\(\s*lvl\s*==\s*HNS_HD_NONE\s*\)\s*return\s+HNS_HACQ_NORMAL;"), p);
        // hns_chk's human branch goes through the N2 rule (no more "state 0 = normal target"), and a tell is a detection
        Assert.Matches(new Regex(@"acq\s*=\s*hns_human_acq\(\s*&g_hns_hm\s*,\s*lvl\s*,\s*g_hns_now\s*\);\s*if\s*\(\s*acq\s*==\s*HNS_HACQ_NO\s*\)\s*continue;"), b);
        Assert.DoesNotMatch(new Regex(@"if\s*\(\s*o_gst\(\s*\(void \*\)c\s*,\s*0\s*\)\s*!=\s*0\s*\)\s*continue;"), b);
        // (N3: hns_chk and hns_t3_took both count the pick through hns_human_picked, where a tell is a detection)
        Assert.Matches(new Regex(@"if\s*\(\s*hacq\s*!=\s*HNS_HACQ_NO\s*\)\s*hns_human_picked\(\s*b\s*,\s*hacq\s*,\s*bd\s*,\s*hlvl\s*\);"), b);
        Assert.Matches(new Regex(@"if\s*\(\s*why\s*\)\s*\{\s*hns_human_detect\(\s*s\s*,\s*why\s*,\s*d\s*,\s*lvl\s*\);\s*return;\s*\}"), b);
        // the close-range detection covers a disguised human (not only state 1) and is a human detection with its reason
        Assert.Matches(new Regex(@"hns_human_close_due\(\s*&g_hns_hm\s*,\s*lvl\s*,"), b);
        Assert.Matches(new Regex(@"hns_human_detect\(\s*s\s*,\s*HNS_HWHY_CLOSE\s*,\s*d\s*,\s*lvl\s*\);"), b);
        Assert.Matches(new Regex(@"g_hns_st_hdet\+\+;"), b);
        Assert.Contains("hns: human detection seeker=%d reason=%s d=%.1f", b, StringComparison.Ordinal);
        // T4b: one line per seeker hit on the human hider, counted; the HP watcher runs in the seek phase
        Assert.Contains("hns: T4b: bot seeker %d damaged the human hider", b, StringComparison.Ordinal);
        // only a disguised / hidden human's hit is a T4b hit (also by the running episode's seeker); undisguised apart
        Assert.Matches(new Regex(@"if\s*\(\s*hns_hit_extends_found\(\s*hc\s*\)\s*\)\s*\{\s*g_hns_st_t4b_hit\+\+;\s*hns_human_found\("), b);
        Assert.Matches(new Regex(@"return\s+hc\s*==\s*HNS_HC_T4B\s*\|\|\s*hc\s*==\s*HNS_HC_T4B_EPISODE;"), p);
        Assert.Matches(new Regex(@"else\s+if\s*\(\s*hc\s*==\s*HNS_HC_UNDISGUISED\s*\)\s*g_hns_st_hit_undis\+\+;"), b);
        Assert.Matches(new Regex(@"if\s*\(\s*prev_lvl\s*==\s*HNS_HD_NONE\s*\)\s*return\s+targeter\s*\?\s*HNS_HC_UNDISGUISED\s*:\s*HNS_HC_OTHER;"), p);
        // the T4b verdict reads the watcher's sample, so a HIT is always counted by the watcher first
        Assert.Matches(new Regex(@"int32_t\s+hp\s*=\s*g_hns_hhp;\s*//[^\n]*\n\s*int\s+v\s*=\s*hns_t4b_verdict\("), b);
        // the human hider's raw state / block id, one line on change (which explanation of embROOM1 holds)
        Assert.Contains("hns: human hider state=%d block=%d (%s)", b, StringComparison.Ordinal);
        // a hidden human: the in-view line ends in front of its cell, as detection's
        Assert.Matches(new Regex(@"t3_v3\s+lp\s*=\s*lvl\s*==\s*HNS_HD_HIDDEN\s*\?\s*hns_front_of\(\s*p\s*,\s*me\s*\)\s*:\s*p;"), b);
        // Tier 3's own switches (B5 re-pick, hearing) go through the N2 rule and are counted
        Assert.Matches(new Regex(@"int\s+q\s*=\s*hns_t3_gate\(\s*ai\s*,\s*c\s*,\s*d\s*,\s*0\s*\);\s*if\s*\(\s*q\s*==\s*HNS_HACQ_NO\s*\)\s*continue;"), a);
        Assert.Matches(new Regex(@"if\s*\(\s*bq\[k\]\s*>\s*0\s*\)\s*hns_t3_took\(\s*ai\s*,\s*bq\[k\]\s*,\s*bdst\[k\]\s*,\s*0\s*\);"), a);
        Assert.Matches(new Regex(@"int\s+hq\s*=\s*hns_t3_gate\(\s*ai\s*,\s*who\s*,\s*hd\s*,\s*1\s*\);\s*if\s*\(\s*hq\s*==\s*HNS_HACQ_NO\s*\)\s*return;"), a);
        Assert.Matches(new Regex(@"if\s*\(\s*hq\s*>\s*0\s*\)\s*hns_t3_took\(\s*ai\s*,\s*hq\s*,\s*hd\s*,\s*1\s*\);"), a);
        Assert.Matches(new Regex(@"hns_human_picked\(\s*b\s*,\s*acq\s*,\s*d\s*,\s*hns_human_disguise\(\s*hns_human_nc\(\)\s*\)\s*\);"), b);
        Assert.Matches(new Regex(@"if\s*\(\s*phase\s*==\s*3\s*\)\s*hns_human_tick\(\);"), b);
        // the "fired" tell: both shot hooks report the human's gunshots before Tier 3's hearing (independent of b3's switch)
        Assert.Equal(2, Regex.Matches(a, @"hns_note_shot\(\s*ws\s*,\s*ra\s*\);\s*t3_shot_event\(\s*ws\s*,\s*ra\s*\);").Count);
        Assert.Matches(new Regex(@"if\s*\(\s*t3_ra_not_gunshot\(\s*ra\s*-\s*g_t3_base\s*\)\s*\|\|\s*T3_RD\(\s*uint8_t\s*,\s*ws\s*,\s*WS_ISAI\s*\)\s*\)\s*return;"), b);
        // functional, not diagnostic: none of it sits behind the cnr_diag gate
        Assert.DoesNotMatch(new Regex(@"\bg_diag\b"), b);
    }

    [Fact]
    public void N3_a_found_disguised_human_is_lost_again_without_a_new_tell_or_hit()
    {
        var p = Native("hns_pure.h");
        var b = Native("hns_bots.c");
        // sight alone no longer extends "found": the old refresh on every FOUND pick is gone from hns_chk and hns_t3_took
        Assert.DoesNotMatch(new Regex(@"else\s+if\s*\(\s*hacq\s*==\s*HNS_HACQ_FOUND\s*\)\s*hns_human_found\("), b);
        Assert.DoesNotMatch(new Regex(@"else\s+if\s*\(\s*acq\s*==\s*HNS_HACQ_FOUND\s*\)\s*hns_human_found\("), b);
        Assert.Matches(new Regex(@"if\s*\(\s*!hns_pick_extends_found\(\s*acq\s*,\s*tell\s*\)\s*\)\s*return;"), b);
        Assert.Matches(new Regex(@"return\s+acq\s*==\s*HNS_HACQ_FOUND\s*&&\s*tell\s*!=\s*HNS_HWHY_NONE;"), p);
        // the lapse and the let-go decision are pure helpers; the controller runs them every seek-phase tick
        Assert.Matches(new Regex(@"static\s+inline\s+int\s+hns_human_lapse\("), p);
        Assert.Matches(new Regex(@"return\s+h->lost\s*&&\s*lvl\s*>=\s*HNS_HD_DISGUISED\s*&&\s*!hns_human_is_found\(\s*h\s*,\s*now\s*\)\s*&&"), p);
        Assert.Matches(new Regex(@"if\s*\(\s*phase\s*==\s*3\s*\)\s*hns_human_lost_tick\(\);"), b);
        // the let-go: AttackState is left first the stock way (SearchState slot, delay 2.0), then SetTarget(null), each checked
        Assert.Matches(new Regex(@"#define\s+HNS_RVA_GOT_SEARCH\s+0x7304A68ULL"), p);
        Assert.Matches(new Regex(@"#define\s+HNS_LOST_SEARCH_DELAY\s+2\.0f"), p);
        Assert.Matches(new Regex(@"hns_state_klass\(\s*HNS_RVA_GOT_SEARCH\s*,\s*""SearchState""\s*,"), b);
        Assert.Matches(new Regex(@"if\s*\(\s*T3_RD\(\s*void \*\s*,\s*ai\s*,\s*AI_STATE\s*\)\s*!=\s*ns\s*\)\s*return 0;[^\n]*\n\s*\}\s*\n\s*T3C\(\s*t3_fn_settgt\s*,\s*T3_RVA_SETTARGET\s*\)\(\s*ai\s*,\s*0\s*,\s*0\s*\);"), b);
        Assert.Matches(new Regex(@"hns_seeker_letgo\(\s*letgo\s*,\s*hns_is_hider\(\s*s\s*\)\s*,"), b);
        // the logs: one line per lapse (capped), the round-end counters, FOUND labelled as picks
        Assert.Contains("hns: human hider lost: found lapsed %.1f s after the last detection, tell or hit (found for %.1f s; seekers that ", b, StringComparison.Ordinal);
        // review fixes: a run-out window closes while undisguised; a seeker the human hurt keeps its retaliation; kept counts seekers
        Assert.Matches(new Regex(@"if\s*\(\s*hns_human_unfind\(\s*&g_hns_hm\s*,\s*lvl\s*,\s*g_hns_now\s*\)\s*\)"), b);
        Assert.Matches(new Regex(@"T3_RD\(\s*int32_t\s*,\s*a\s*,\s*DEA_ID\s*\)\s*==\s*T3_RD\(\s*int32_t\s*,\s*hu\s*,\s*NC_PID\s*\)"), b);
        Assert.Matches(new Regex(@"return\s+letgo\s*&&\s*!is_hider\s*&&\s*targets_human\s*&&\s*!hurt;"), p);
        Assert.Matches(new Regex(@"if\s*\(\s*!\(s->letgo_refused\s*&\s*1\)\s*\)\s*\{\s*s->letgo_refused\s*\|=\s*1;\s*g_hns_st_letgo_kept\+\+;"), b);
        Assert.Matches(new Regex(@"#define\s+HNS_LOST_LINES\s+16"), p);
        Assert.Contains("found picks=%u (extended on a tell %u)", b, StringComparison.Ordinal);
        Assert.Contains("N3 found lapses=%u let-gos=%u", b, StringComparison.Ordinal);
        Assert.DoesNotContain("undisguised=%u found=%u", b, StringComparison.Ordinal);
        // functional, not diagnostic
        Assert.DoesNotMatch(new Regex(@"\bg_diag\b"), b);
    }

    [GeneratedRegex(@"\{\s*""([^""]+)"",\s*([^,]+),\s*([^,]+),\s*1,\s*\(void \*\)(\w+),\s*\(void \*\)&o_\w+,\s*0,\s*0,\s*([01])\s*\}")]
    private static partial Regex HookRx();

    // ---- the player's own copy ---------------------------------------------------------------------------------------
    private static byte[] ReadLibIl2cpp()
    {
        const string so = "lib/arm64-v8a/libil2cpp.so";
        var path = Environment.GetEnvironmentVariable("CNR_XAPK");
        if (string.IsNullOrEmpty(path) || !(File.Exists(path) || Directory.Exists(path))) Assert.Skip("CNR_XAPK not set");
        IEnumerable<Stream> Apks()
        {
            if (Directory.Exists(path))
            {
                foreach (var f in Directory.EnumerateFiles(path!, "*.apk")) yield return File.OpenRead(f);
                yield break;
            }
            if (path!.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) { yield return File.OpenRead(path); yield break; }
            using var outer = ZipFile.OpenRead(path);
            foreach (var e in outer.Entries.Where(e => e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)))
            {
                var ms = new MemoryStream();
                using (var s = e.Open()) s.CopyTo(ms);
                ms.Position = 0;
                yield return ms;
            }
        }
        foreach (var apk in Apks())
        {
            using (apk)
            using (var z = new ZipArchive(apk, ZipArchiveMode.Read))
            {
                var e = z.GetEntry(so);
                if (e is null) continue;
                var buf = new byte[e.Length];
                using var s = e.Open();
                s.ReadExactly(buf);
                return buf;
            }
        }
        Assert.Skip($"{so} not in the game copy");
        return [];
    }

    // RVA -> file offset through the PT_LOAD headers (ELF64 little endian).
    private static uint Word(byte[] elf, ulong rva)
    {
        var phoff = BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(0x20));
        var phnum = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(0x38));
        for (var i = 0; i < phnum; i++)
        {
            var h = elf.AsSpan((int)phoff + i * 56);
            if (BinaryPrimitives.ReadUInt32LittleEndian(h) != 1) continue;
            var off = BinaryPrimitives.ReadUInt64LittleEndian(h[8..]);
            var va = BinaryPrimitives.ReadUInt64LittleEndian(h[16..]);
            var fsz = BinaryPrimitives.ReadUInt64LittleEndian(h[32..]);
            if (rva >= va && rva + 4 <= va + fsz) return BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan((int)(off + rva - va)));
        }
        throw new InvalidDataException($"rva {rva:X} not in a PT_LOAD segment");
    }

    [GeneratedRegex(@"HNS_LABEL_RVA\s*,\s*(0x[0-9A-F]+)u\s*,\s*(0x[0-9A-F]+)u\s*\}")]
    private static partial Regex LabelRx();

    [GeneratedRegex(@"\{\s*(\d)\s*,\s*(0x[0-9A-F]+)ULL\s*,\s*(0x[0-9A-F]+)u\s*,\s*""\w+""\s*\}")]
    private static partial Regex SpawnRx();
}
