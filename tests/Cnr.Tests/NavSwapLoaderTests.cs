using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Services;

namespace Cnr.Tests;

/// <summary>The per-battle nav-mesh swap (embNAV2, docs/design/navmesh.md "Nav-mesh swap"): the loader's hook row, its
/// session-lock rule and state file, read as text from hosts/embedded/native so the C side and these checks cannot drift;
/// the status page following the loader's reported state; and one real-game test that checks every libunity word, the
/// build-id, the NavMeshData vtable slot and the libil2cpp words against the player's own copy (CNR_XAPK; reads only,
/// skips without it).</summary>
public sealed partial class NavSwapLoaderTests
{
    private static string Native(string file) => File.ReadAllText(LoaderPools.RepoFile("hosts", "embedded", "native", file));
    private static uint Hex(string s) => uint.Parse(s.AsSpan(2).TrimEnd('u').TrimEnd('L').TrimEnd('U'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static HttpRequest Req(string method, string path) => new() { Method = method, Path = path, Headers = new() };

    [Fact]
    public void The_AddNavMeshData_row_is_a_functional_hook_outside_the_diagnostics_gate()
    {
        var t = Native("trace_targets.h");
        var table = t[t.IndexOf("TRACE_TARGETS[] = {", StringComparison.Ordinal)..];
        var rows = Regex.Matches(table, @"\{\s*""NavMesh::AddNavMeshData""\s*,\s*0x6C68CECULL\s*,\s*0xA9BE57FEu\s*,\s*TF_FUNC \| TF_ARM\s*,\s*ms_h_addnav\s*\}");
        Assert.Single(rows);                                                        // one entry per site
        Assert.Single(Regex.Matches(table, @"0x6C68CECULL"));
        Assert.Matches(new Regex(@"#define\s+CNR_TRACE_FUNC_EXPECTED\s+12\b"), t);
        Assert.Matches(new Regex(@"#define\s+CNR_TRACE_DIAG_EXPECTED\s+42\b"), t);
        Assert.Matches(new Regex(@"#include\s+""mapsel_nav\.c"""), Native("mapsel.c"));
        Assert.Matches(new Regex(@"mapsel_nav_install\(\);"), Native("boot.c"));
        // READY waits for the hook: boot.c reports the row's install result, a refusal, an unwanted row and a row never hooked
        var boot = Native("boot.c");
        Assert.Matches(new Regex(@"handler == ms_h_addnav\) mapsel_nav_hook_result\(r > 0,"), boot);
        Assert.Matches(new Regex(@"handler == ms_h_addnav\) mapsel_nav_hook_result\(0, ""row not wanted""\)"), boot);
        Assert.Matches(new Regex(@"NOT hooked[^\n]*\n[^\n]*handler == ms_h_addnav\) mapsel_nav_hook_result\(0,"), boot);
        var nav = Native("mapsel_nav.c");
        Assert.Contains("if (g_nav_hook > 0) { nav_set_state(NAV_READY, why);", nav, StringComparison.Ordinal);
    }

    [Fact]
    public void The_session_lock_follows_the_swap_in_the_picker_and_the_room_list()
    {
        var pure = Native("navswap_pure.h");
        Assert.Contains("static inline int ms_nav_session_lock(int m_lock, int m_multi, int nav_state)", pure, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"if \(m_lock\) return 1;\s*if \(nav_state == NAV_READY\) return 0;\s*return !m_multi;"), pure);
        foreach (var f in new[] { "mapsel.c", "browser.c" })
        {
            var c = Native(f);
            Assert.Contains(".session_lock = ms_session_lock_now()", c, StringComparison.Ordinal);
            Assert.DoesNotContain("session_lock = access(MS_MARKER_MULTI", c, StringComparison.Ordinal);
        }
        var nav = Native("mapsel_nav.c");
        Assert.Contains($"MS_FILES \"{LoaderSwitches.NavStateFile}\"", nav, StringComparison.Ordinal);
        Assert.Contains("MS_FILES \"cnr_nav_lock\"", nav, StringComparison.Ordinal);
        Assert.Contains("MS_FILES \"cnr_nav_slot2\"", nav, StringComparison.Ordinal);
        Assert.Contains("\"pid %d\\nstate %s\\nwhy %s\\n\"", nav, StringComparison.Ordinal);
        // validate first: the native pointer is read and checked before any engine or managed call
        var h = nav[nav.IndexOf("static uintptr_t ms_h_addnav(", StringComparison.Ordinal)..];
        Assert.True(h.IndexOf("!native", StringComparison.Ordinal) < h.IndexOf("g_nav_eng.getmgr()", StringComparison.Ordinal));
        Assert.True(h.IndexOf("nav_vptr_ok(native)", StringComparison.Ordinal) is var v && v >= 0 && v < h.IndexOf("nav_swap_engine(", StringComparison.Ordinal));   // the engine calls (incl. the add) live there
    }

    [Fact]
    public void The_state_file_is_read_only_for_this_run()
    {
        int pid = Environment.ProcessId;
        Assert.Equal(new NavSwapState("ready", "libunity f1ffdb3a3a4ea748 words ok"),
            NavSwapState.Parse($"pid {pid}\nstate ready\nwhy libunity f1ffdb3a3a4ea748 words ok\n", pid));
        Assert.True(NavSwapState.Parse($"pid {pid}\r\nstate ready\r\nwhy \r\n", pid)!.Active);
        Assert.False(NavSwapState.Parse($"pid {pid}\nstate failed\nwhy x\n", pid)!.Active);
        Assert.Null(NavSwapState.Parse($"pid {pid + 1}\nstate ready\nwhy x\n", pid));   // an earlier run's file
        Assert.Null(NavSwapState.Parse("state ready\n", pid));
        Assert.Null(NavSwapState.Parse($"pid {pid}\nstate maybe\n", pid));
        Assert.Null(NavSwapState.Parse($"pid -{pid}\nstate ready\n", pid));
        Assert.Null(NavSwapState.Parse("", pid));
    }

    [Fact]
    public async Task The_status_page_drops_the_restart_caveat_only_while_the_swap_is_active()
    {
        string files = TestData.TempDir();
        var settings = new ServerSettings { DataDir = Path.Combine(files, "cnr-data"), LoaderFilesDir = files };
        await using var server = new GameServer(settings, new OnlineKit.Clock(OnlineKit.T0));
        async Task<string> Page() => Encoding.UTF8.GetString((await server.Handle(Req("GET", "/cnr/status"))).Body);
        string state = Path.Combine(files, LoaderSwitches.NavStateFile);

        var page = await Page();                                                  // nothing reported: caveat
        Assert.Contains("Restart the game before a team match", page);
        Assert.Contains("Bot map swap: <b>not reported by the loader in this run</b>", page);

        File.WriteAllText(state, $"pid {Environment.ProcessId}\nstate ready\nwhy libunity f1ffdb3a3a4ea748 words ok\n");
        page = await Page();
        Assert.DoesNotContain("Restart the game before a team match", page);
        Assert.Contains(GameServer.HideAndSeekSwapNote, page);
        Assert.Contains("Bot map swap: <b>active</b>", page);
        Assert.Contains("should keep their bots after a Hide and Seek match (expected; not yet confirmed on a device)", page);
        Assert.DoesNotContain("every mode keeps its bots", page);                  // no device claim while unconfirmed

        File.WriteAllText(state, $"pid {Environment.ProcessId}\nstate failed\nwhy a removal did not verify (a surface survived): one AI map per session again, map 32 pinned\n");
        page = await Page();
        Assert.Contains("Restart the game before a team match", page);
        Assert.Contains("Bot map swap: <b>failed (a removal did not verify", page);

        File.WriteAllText(state, $"pid {Environment.ProcessId + 1}\nstate ready\nwhy old run\n");   // stale file
        page = await Page();
        Assert.Contains("Restart the game before a team match", page);

        File.WriteAllText(state, $"pid {Environment.ProcessId}\nstate off\nwhy <b>x</b>\n");          // encoded
        page = await Page();
        Assert.Contains("off (&lt;b&gt;x&lt;/b&gt;)", page);
    }

    [Fact]
    public async Task The_status_page_switches_the_swap_off_and_on_through_the_lock_marker()
    {
        string files = TestData.TempDir();
        var settings = new ServerSettings { DataDir = Path.Combine(files, "cnr-data"), LoaderFilesDir = files };
        await using var server = new GameServer(settings, new OnlineKit.Clock(OnlineKit.T0));
        string lockFile = Path.Combine(files, LoaderSwitches.NavLockMarker);
        Assert.Equal("cnr_nav_lock", LoaderSwitches.NavLockMarker);
        Assert.Contains($"MS_FILES \"{LoaderSwitches.NavLockMarker}\"", Native("mapsel_nav.c"), StringComparison.Ordinal);

        var page = Encoding.UTF8.GetString((await server.Handle(Req("GET", "/cnr/status"))).Body);
        Assert.Contains("Bot map swap switch: <b>on</b>", page);
        Assert.Contains("action=\"/cnr/navswap/off\"", page);

        page = Encoding.UTF8.GetString((await server.Handle(Req("POST", "/cnr/navswap/off"))).Body);
        Assert.True(File.Exists(lockFile));
        Assert.Contains("Bot map swap switched off", page);
        Assert.Contains("Bot map swap switch: <b>off</b> from the next start of the game (Bot map swap switched off from the status page", page);
        Assert.Contains("action=\"/cnr/navswap/on\"", page);

        page = Encoding.UTF8.GetString((await server.Handle(Req("POST", "/cnr/navswap/on"))).Body);
        Assert.False(File.Exists(lockFile));
        Assert.Contains("Bot map swap switched on", page);
        Assert.Contains("Bot map swap switch: <b>on</b>", page);

        // the loader wrote the marker after a run that stopped inside a swap: the page says so (encoded)
        File.WriteAllText(lockFile, "Bot map swap switched off by the loader: the previous run stopped inside a nav swap <x>.\nsecond line\n");
        page = Encoding.UTF8.GetString((await server.Handle(Req("GET", "/cnr/status"))).Body);
        Assert.Contains("(Bot map swap switched off by the loader: the previous run stopped inside a nav swap &lt;x&gt;.)", page);
        Assert.DoesNotContain("second line", page);
        Assert.Equal(404, (await server.Handle(Req("GET", "/cnr/navswap/on"))).Status);

        await using var plain = new GameServer(new ServerSettings { DataDir = Path.Combine(files, "plain") }, new OnlineKit.Clock(OnlineKit.T0));
        Assert.Contains("no loader", Encoding.UTF8.GetString((await plain.Handle(Req("POST", "/cnr/navswap/off"))).Body));
        Assert.False(plain.Loader.SetNavSwap(false));
    }

    [Fact]
    public void A_run_that_stopped_inside_a_swap_switches_it_off_at_the_next_start()
    {
        var nav = Native("mapsel_nav.c");
        Assert.Contains("#define MS_NAV_INFLIGHT     MS_FILES \"cnr_nav_inflight\"", nav, StringComparison.Ordinal);
        // every engine call (UnloadData, slot 2, AddNavMeshDataInternal) lives in nav_swap_engine, which ms_h_addnav calls
        // only between writing and removing the breadcrumb
        var eng = nav[nav.IndexOf("static uintptr_t nav_swap_engine(", StringComparison.Ordinal)..nav.IndexOf("static uintptr_t ms_h_addnav(", StringComparison.Ordinal)];
        foreach (var call in new[] { "g_nav_eng.unload(", "g_nav_eng.cleanup(", "g_nav_eng.addnav(" })
        {
            Assert.Single(Regex.Matches(nav, Regex.Escape(call)));
            Assert.Contains(call, eng, StringComparison.Ordinal);
        }
        var h = nav[nav.IndexOf("static uintptr_t ms_h_addnav(", StringComparison.Ordinal)..];
        Assert.Matches(new Regex(@"nav_inflight_set\(map\);\s*uintptr_t r = nav_swap_engine\([^;]*\);\s*nav_inflight_clear\(\);\s*return r;"), h);
        // the resolution: breadcrumb found -> deleted, cnr_nav_lock written, off with the reason
        var inst = nav[nav.IndexOf("static void mapsel_nav_install(void)", StringComparison.Ordinal)..];
        Assert.Matches(new Regex(@"int crashed = access\(MS_NAV_INFLIGHT, F_OK\) == 0;[\s\S]*nav_after_crash\(\);"), inst);
        Assert.Contains("\"the previous run stopped inside a nav swap (files/cnr_nav_lock written)\"", inst, StringComparison.Ordinal);
        var crash = nav[nav.IndexOf("static void nav_after_crash(void)", StringComparison.Ordinal)..];
        Assert.True(crash.IndexOf("unlink(MS_NAV_INFLIGHT)", StringComparison.Ordinal) < crash.IndexOf("open(MS_MARKER_NAV_LOCK", StringComparison.Ordinal));
        // the battle-start cost is on the added line (the add's own share is the stock method's work)
        Assert.Contains("\" in %.1f ms (removal %.1f ms, add %.1f ms)\"", nav, StringComparison.Ordinal);
    }

    // ---- the player's own copy --------------------------------------------------------------------------------------
    [GeneratedRegex(@"\{\s*(0x[0-9A-F]+)u,\s*(\d),\s*\{([^}]*)\},\s*""([^""]*)""\s*\}")]
    private static partial Regex WordRowRx();

    [Fact]
    public void The_libunity_and_libil2cpp_words_match_the_players_copy()
    {
        var pure = Native("navswap_pure.h");
        var table = pure[pure.IndexOf("NAV_LU_WORDS[] = {", StringComparison.Ordinal)..];
        table = table[..table.IndexOf("};", StringComparison.Ordinal)];
        var rows = WordRowRx().Matches(table).Select(m => (Va: Hex(m.Groups[1].Value), N: int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            W: m.Groups[3].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Hex).ToArray(), What: m.Groups[4].Value)).ToList();
        Assert.Equal(14, rows.Count);
        Assert.All(rows, r => Assert.Equal(r.N, r.W.Length));

        var unity = ReadLib("lib/arm64-v8a/libunity.so");
        Assert.Equal("f1ffdb3a3a4ea748", BuildId(unity));
        foreach (var r in rows)
            for (var i = 0; i < r.N; i++) Assert.True(Word(unity, r.Va + 4UL * (ulong)i) == r.W[i], $"{r.What} word {i} at {r.Va + 4 * i:X}");
        Assert.Equal(0x836FF4UL, RelativeAddend(unity, 0x13845B8));               // NavMeshData vtable slot 2
        Assert.Equal(0x837B88UL, RelativeAddend(unity, 0x13845A8));               // slot 0 (the vtable is where the ctor stores it)

        var il = ReadLib("lib/arm64-v8a/libil2cpp.so");
        Assert.Equal(0xA9BE57FEu, Word(il, 0x6C68CEC));                           // AddNavMeshData (hook site, clear at rest)
        uint[] internalWords = [0xF81E0FFEu, 0xA9014FF4u, 0x90005FF4u, 0xF946AE81u];
        Assert.Matches(new Regex(@"NAV_IL_ADDNAV_INTERNAL_WORDS\[4\] = \{ 0xF81E0FFEu, 0xA9014FF4u, 0x90005FF4u, 0xF946AE81u \}"), pure);
        for (var i = 0; i < 4; i++) Assert.Equal(internalWords[i], Word(il, 0x6C68DC4UL + 4UL * (ulong)i));
        // The caller (LoadNavMeshScenes 0x330AE94 bl AddNavMeshData; 0x330AE98 mov x0,x19 drops w0) lies in the
        // HTProtect-encrypted range 0x2CC6000..0x36C6000, so its disk words are not the code; checked on the decrypted
        // dump with dg6 (docs/design/navmesh.md "Nav-mesh swap").
    }

    private static byte[] ReadLib(string so)
    {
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

    private static IEnumerable<(uint Type, ulong Off, ulong Va, ulong FileSz)> Phdrs(byte[] elf)
    {
        var phoff = BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(0x20));
        var phnum = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(0x38));
        for (var i = 0; i < phnum; i++)
        {
            var h = elf.AsSpan((int)phoff + i * 56);
            yield return (BinaryPrimitives.ReadUInt32LittleEndian(h), BinaryPrimitives.ReadUInt64LittleEndian(h[8..]),
                BinaryPrimitives.ReadUInt64LittleEndian(h[16..]), BinaryPrimitives.ReadUInt64LittleEndian(h[32..]));
        }
    }

    private static long FileOff(byte[] elf, ulong va, int len)
    {
        foreach (var p in Phdrs(elf))
            if (p.Type == 1 && va >= p.Va && va + (ulong)len <= p.Va + p.FileSz) return (long)(p.Off + va - p.Va);
        throw new InvalidDataException($"vaddr {va:X} not in a PT_LOAD segment");
    }

    private static uint Word(byte[] elf, ulong va) => BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan((int)FileOff(elf, va, 4)));

    private static string BuildId(byte[] elf)
    {
        foreach (var p in Phdrs(elf).Where(p => p.Type == 4))
        {
            var o = (int)p.Off; var end = o + (int)p.FileSz;
            while (o + 12 <= end)
            {
                var namesz = (int)BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o));
                var descsz = (int)BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 4));
                var type = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 8));
                var name = o + 12; var desc = name + ((namesz + 3) & ~3);
                if (type == 3 && namesz == 4 && Encoding.ASCII.GetString(elf, name, 3) == "GNU")
                    return Convert.ToHexStringLower(elf.AsSpan(desc, descsz));
                o = desc + ((descsz + 3) & ~3);
            }
        }
        return "";
    }

    /// <summary>The addend of the R_AARCH64_RELATIVE relocation at `at` (DT_RELA / DT_RELASZ from PT_DYNAMIC).</summary>
    private static ulong RelativeAddend(byte[] elf, ulong at)
    {
        var dyn = Phdrs(elf).First(p => p.Type == 2);
        ulong rela = 0, relasz = 0;
        for (var o = (int)dyn.Off; o + 16 <= (int)(dyn.Off + dyn.FileSz); o += 16)
        {
            var tag = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(o));
            var val = BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(o + 8));
            if (tag == 7) rela = val; else if (tag == 8) relasz = val; else if (tag == 0) break;
        }
        Assert.True(rela != 0 && relasz != 0, "no DT_RELA");
        var start = FileOff(elf, rela, 24);
        for (var o = start; o + 24 <= start + (long)relasz; o += 24)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan((int)o)) != at) continue;
            Assert.Equal(0x403UL, BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan((int)o + 8)));   // R_AARCH64_RELATIVE
            return BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan((int)o + 16));
        }
        throw new InvalidDataException($"no relocation at {at:X}");
    }
}
