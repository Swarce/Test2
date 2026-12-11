using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Cnr.Tests;

/// <summary>The room list in the loader (embROOM1, docs/design/server-browser.md): the room-list words and browser modes
/// of hosts/embedded/native/mapsel_pure.h and the two TF_ROOM rows of trace_targets.h, read as text so the C side and
/// these checks cannot drift; plus one real-game test that checks every patched or hooked word (all clear at rest)
/// against the player's own libil2cpp.so (CNR_XAPK; reads words, writes nothing, skips without it).</summary>
public sealed partial class ServerBrowserLoaderTests
{
    private const ulong EncLo = 0x2CC6000, EncHi = 0x36C6000;   // HTProtect-encrypted at rest

    private static string Native(string file) => File.ReadAllText(LoaderPools.RepoFile("hosts", "embedded", "native", file));
    private static uint Hex(string s) => uint.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static ulong Hex64(string s) => ulong.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static uint B(ulong from, ulong to) => 0x14000000u | (uint)(((long)(to - from) >> 2) & 0x03FFFFFF);

    /// <summary>MS_ROOM_WORD_PATCHES rows; a macro RVA is resolved through its #define.</summary>
    private static List<(ulong Rva, uint Expect, uint Word)> WordRows()
    {
        var h = Native("mapsel_pure.h");
        var table = h[h.IndexOf("MS_ROOM_WORD_PATCHES[] = {", StringComparison.Ordinal)..];
        table = table[..table.IndexOf("};", StringComparison.Ordinal)];
        var rows = new List<(ulong, uint, uint)>();
        foreach (Match m in WordRx().Matches(table))
        {
            var rv = m.Groups[1].Value;
            var rva = rv.StartsWith("0x", StringComparison.Ordinal) ? Hex64(rv.TrimEnd('U', 'L'))
                : Hex64(new Regex(@"#define\s+" + rv + @"\s+(0x[0-9A-F]+)ULL").Match(h).Groups[1].Value);
            rows.Add((rva, Hex(m.Groups[2].Value), Hex(m.Groups[3].Value)));
        }
        return rows;
    }

    private static readonly (ulong Rva, uint Expect, uint Word)[] Want =
    [
        (0x44036F4, 0x97ABB04A, 0x52800020),   // Create shown: bl get_insideLobby -> mov w0,#1
        (0x4403724, 0x97ABB03E, 0x52800020),   // Join shown
        (0x4403740, 0x97ABB037, 0x52800000),   // no _LobbyMatch Disconnect + hide: -> mov w0,#0
        (0x440384C, 0x540000C1, 0xD503201F),   // refresh in every connection state: b.ne -> nop
        (0x43F6E9C, 0xD102C3FF, 0x1400059A),   // create-room Create = Match
        (0x3FAB58C, 0x54000101, 0x14000008),   // create-room HnS Match via MatchingJoinRoom
    ];

    [Fact]
    public void The_room_list_words_are_the_checked_four_plus_the_two_create_room_redirects()
    {
        var rows = WordRows();
        Assert.Equal(Want, rows);
        foreach (var (rva, _, _) in rows) Assert.True(rva >= EncHi || rva < EncLo, $"{rva:X} is clear at rest");
        // the three get_insideLobby calls: bl to the same getter 0x2EEF81C
        foreach (var (rva, expect, _) in rows.Take(3))
        {
            Assert.Equal(0x25u, expect >> 26);
            var off = (long)((int)(expect << 6) >> 6) * 4;
            Assert.Equal(0x2EEF81CUL, (ulong)((long)rva + off));
        }
        Assert.Equal(B(0x43F6E9C, 0x43F8504), rows[4].Word);                    // b PressMathingButton
        Assert.Equal(B(0x3FAB58C, 0x3FAB5AC), rows[5].Word);                    // b to the MatchingJoinRoom tail
        Assert.Equal(0x3FAB5ACUL, 0x3FAB58CUL + ((rows[5].Expect >> 5) & 0x7FFFF) * 4);   // the b.ne's own target
        // the dropped design words (0x4404478/0x440447C) are not used: the stock m_Test_A flag replaces them (checker K2.1)
        var h = Native("mapsel_pure.h");
        Assert.DoesNotContain("0x4404478", h);
        Assert.DoesNotContain("0x440447C", h);
    }

    [Fact]
    public void The_browser_lists_the_user_decision_modes()
    {
        var m = new Regex(@"MS_BROWSER_MODES\[\]\s*=\s*\{([^}]*)\}").Match(Native("mapsel_pure.h"));
        Assert.True(m.Success);
        var modes = m.Groups[1].Value.Split(',').Select(x => int.Parse(x.Trim(), CultureInfo.InvariantCulture)).ToList();
        // Team, FFA, ArmRace, Ghost, PartyWars + Hide and Seek, Peace, Parkour (user decision 2026-12-10); no Stronghold
        Assert.Equal([2, 3, 14, 5, 20, 7, 4, 10], modes);
        Assert.Matches(new Regex(@"#define\s+MS_RECENT_MAX\s+8\b"), Native("mapsel_pure.h"));
    }

    [Fact]
    public void The_room_list_hooks_are_functional_and_switchable()
    {
        var t = Native("trace_targets.h");
        var table = t[t.IndexOf("TRACE_TARGETS[] = {", StringComparison.Ordinal)..];
        var fill = Row(table, "LobbyRoomWindow::OnEnable");
        Assert.Equal((0x4402BA0UL, 0xF81E0FFEu, "br_h_fill"), (fill.Rva, fill.Expect, fill.Handler));
        Assert.Equal(["TF_FUNC", "TF_ROOM"], fill.Flags);
        var join = Row(table, "LobbyRoomCtrl::JoinRoomAndStart");
        Assert.Equal((0x3FADC80UL, 0xD10143FFu, "br_h_join"), (join.Rva, join.Expect, join.Handler));
        Assert.Equal(["TF_FUNC", "TF_ROOM"], join.Flags);
        Assert.Equal(["TF_DIAG"], Row(table, "LobbyRoomWindow::GetAllSortedRoomList").Flags);
        Assert.Equal(["TF_DIAG"], Row(table, "LobbyCreateRoomCtrl::Enter").Flags);
        Assert.Matches(new Regex(@"#define\s+CNR_TRACE_ROOM_EXPECTED\s+2\b"), t);
        Assert.Matches(new Regex(@"#define\s+CNR_MARKER_NO_ROOMS\s+""cnr_no_rooms"""), t);
        Assert.DoesNotMatch(new Regex(@"TF_DIAG[^}\n]*TF_ROOM|TF_ROOM[^}\n]*TF_DIAG"), table);   // never behind cnr_diag
        var boot = Native("boot.c");
        Assert.Matches(new Regex(@"cnr_trace_wanted\(\s*TRACE_TARGETS\[i\]\.flags\s*,\s*g_diag\s*,\s*g_no_hns\s*,\s*g_no_rooms\s*\)"), boot);
        Assert.Matches(new Regex(@"if\s*\(\s*!\s*ms_rooms_wanted\(\s*g_no_rooms\s*\)\s*\)"), boot);
        Assert.Matches(new Regex(@"apply_early_words\(\s*MS_ROOM_WORD_PATCHES\s*,"), boot);
        Assert.Matches(new Regex(@"#include\s+""browser\.c"""), boot);
        // the handlers use the window's own flag and dictionary, and never overwrite a room name (checker K2.3)
        var br = Native("browser.c");
        Assert.Matches(new Regex(@"#define\s+BR_WIN_TEST_A\s+0x144\b"), br);
        Assert.Matches(new Regex(@"#define\s+BR_WIN_ROOMLIST\s+0x148\b"), br);
        Assert.DoesNotMatch(new Regex(@"safe_write\w*\(\s*\w+\s*\+\s*BR_RI_NAME"), br);
        // review S3-R2: the display order caches are rebuilt by the fill (mLastAllRoomNameList / mLastAllRoomInfoDic)
        Assert.Matches(new Regex(@"#define\s+BR_WIN_NAMES\s+0xF8\b"), br);
        Assert.Matches(new Regex(@"#define\s+BR_WIN_NAMEDIC\s+0x100\b"), br);
        Assert.Matches(new Regex(@"=\s*br_order_cache\(\s*win\s*,\s*added\s*\)"), br);
        // review S3-R1 / S3-BIN-1/2: the create-room path leaves the Match button's LobbyMatchCtrl state while the room
        // list is on (PressMathingButton is a functional TF_FUNC hook, outside cnr_diag)
        var ms = Native("mapsel.c");
        Assert.Matches(new Regex(@"#define\s+MS_CRW_MODE\s+0x218\b"), ms);
        Assert.Matches(new Regex(@"if\s*\(\s*__atomic_load_n\(\s*&g_ms_rooms_on\s*,[^)]*\)\s*\)\s*ms_press_room_state\(\s*a0\s*\)"), ms);
        Assert.Matches(new Regex(@"g_ms_rooms_on\s*=\s*ms_rooms_wanted\(\s*g_no_rooms\s*\)"), boot);
        var press = Row(table, "LobbyCreateRoomWindow::PressMathingButton");
        Assert.Equal((0x43F8504UL, 0xA9BE57FEu, "ms_h_press"), (press.Rva, press.Expect, press.Handler));
        Assert.Equal(["TF_FUNC"], press.Flags);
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
    public void The_words_match_the_players_libil2cpp()
    {
        var lib = ReadLibIl2cpp();
        foreach (var (rva, expect, _) in WordRows()) Assert.Equal(expect, Word(lib, rva));
        Assert.Equal(0xF81E0FFEu, Word(lib, 0x4402BA0));     // LobbyRoomWindow::OnEnable: str x30,[sp,#-0x20]!
        Assert.Equal(0xD10143FFu, Word(lib, 0x3FADC80));     // LobbyRoomCtrl::JoinRoomAndStart: sub sp,sp,#0x50
        Assert.Equal(0xD103C3FFu, Word(lib, 0x4404208));     // GetAllSortedRoomList (diagnostic trace)
        Assert.Equal(0xD10203FFu, Word(lib, 0x3FA9EC4));     // LobbyCreateRoomCtrl::Enter (diagnostic trace)
        Assert.Equal(0x39451268u, Word(lib, 0x44044A0));     // GetAllSortedRoomList reads m_Test_A: ldrb w8,[x19,#0x144]
        Assert.Equal(0x7100081Fu, Word(lib, 0x4403848));     // cmp w0,#2 before the refresh b.ne
        Assert.Equal(0xA9BE57FEu, Word(lib, 0x43F8504));     // PressMathingButton (the Create redirect's target)
    }

    // ---- the player's own copy (same reader as HideAndSeekLoaderTests) ------------------------------------------------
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

    [GeneratedRegex(@"\n\s*(0x[0-9A-F]+ULL|MS_ROOM_\w+)\s*,\s*(0x[0-9A-F]+)u\s*,\s*(0x[0-9A-F]+)u\s*\}")]
    private static partial Regex WordRx();
}
