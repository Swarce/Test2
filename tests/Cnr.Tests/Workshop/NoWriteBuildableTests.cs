using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §17.3 / §5.1 layer 3 / §L.4.4: no write request type can even be built, and the outbound code sits where the
/// design says. Reflection and an IL metadata scan of the shared library (Cnr.Official) and the PC tool: no type,
/// method or string literal names a write; the ugc builders are exactly A0-A9 and G1-G3 and the account builder is
/// exactly L1, all with typed parameters only; the account and game-session literals live in GuestConstants and
/// RouterReply only; the library references nothing of the server but the protobuf / KBE wire primitives, no crypto,
/// no HttpClient and no P/Invoke; Socket.Connect only in TcpKbeConnector; HttpClient only in the tool's sender; no
/// server project references the library or the tool.
/// </summary>
public sealed class NoWriteBuildableTests
{
    private static readonly Assembly Lib = typeof(SendGate).Assembly;
    private static readonly Assembly Tool = typeof(Cnr.WorkshopArchive.Net.HttpClientSender).Assembly;

    private static readonly string[] ForbiddenWords =
    [
        .. WorkshopNames.Writes, "Yidun", "NetworkV2", "BytesStorage", "bytes-storage", "Gateway", "GATEWAY", "STORAGE",
        "Upload", "WebRequest", "SubRequest", "Visitor", "Register", "Password", "Purchase", "Mail", "Chat", "Reward",
    ];

    [Fact]
    public void No_type_or_member_names_a_write_or_another_service()
    {
        foreach (var asm in new[] { Lib, Tool })
        {
            var names = new List<string>();
            foreach (var t in asm.GetTypes())
            {
                names.Add(t.FullName ?? t.Name);
                foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    names.Add(t.Name + "." + m.Name);
            }
            foreach (var n in names)
                foreach (var w in ForbiddenWords)
                    Assert.False(n.Contains(w, StringComparison.Ordinal), $"{asm.GetName().Name}: {n} contains {w}");
        }
    }

    [Fact]
    public void No_string_literal_names_a_write_or_another_service()
    {
        string[] forbidden = [.. WorkshopNames.Writes, "bytes-storage", "/User/", "Check/", "Message.", "Payment.", "push/",
            "dun-163", "STORAGE", "GATEWAY", "storage-proxy", "riovox.com", "ReqCreate", "ReqBind", "ReqRebind", "ResetPassword"];
        foreach (var asm in new[] { Lib, Tool })
        {
            var strings = UserStrings(asm.Location);
            foreach (var s in strings)
                foreach (var w in forbidden)
                    Assert.False(s.Contains(w, StringComparison.Ordinal), $"{asm.GetName().Name}: literal \"{s}\" contains {w}");
        }
        Assert.Contains(UserStrings(Lib.Location), s => s.Contains("/router/ServerCheck"));
    }

    [Fact]
    public void Account_and_game_session_literals_live_only_in_GuestConstants_and_RouterReply()
    {
        // the one account path, its type_urls and the handshake strings are static readonly fields of GuestConstants
        // (not const, so the compiler cannot copy them elsewhere); the router keys KBE / KBE_PROXY sit in RouterReply.
        foreach (var (owner, lit) in LiteralSites(Lib.Location))
        {
            if (lit.Contains("/api/account", StringComparison.Ordinal) || lit.Contains("riovox.protocol.account", StringComparison.Ordinal)
                || lit is "Riovox" or "1.1.10" or "0.1.0")
                Assert.True(owner == nameof(GuestConstants), $"account / handshake literal \"{lit}\" in {owner}");
            if (lit is "KBE" or "KBE_PROXY") Assert.True(owner == nameof(RouterReply), $"router key literal \"{lit}\" in {owner}");
        }
        Assert.Contains(LiteralSites(Lib.Location), x => x.Owner == nameof(GuestConstants) && x.Literal == "/api/account/ReqLogin");
        // the tool never names the account service itself (it only prints what the library builds)
        foreach (var s in UserStrings(Tool.Location))
            Assert.False(s.Contains("/api/account", StringComparison.Ordinal) || s.Contains("riovox.protocol.account", StringComparison.Ordinal), s);
    }

    [Fact]
    public void Builders_are_exactly_A0_to_A9_G1_to_G3_and_L1_with_typed_parameters_only()
    {
        var methods = typeof(OfficialRequests).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.Name).OrderBy(x => x).ToArray();
        string[] expected =
        [
            "CreatorIcon", "GetRecommends", "GetShadowRank", "GetShareFile", "GetShareFileBySystemTags", "GetShareFileRank",
            "GetShareFileVersionInfo", "GetSystemRecommends", "GetUserInfoByIds", "SearchShareFile", "ServerCheck", "ShadowBlob", "ShareBlob",
        ];
        Assert.Equal(expected.OrderBy(x => x), methods);
        Assert.Equal(["ReqLogin"], typeof(GuestRequests).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
        foreach (var m in typeof(OfficialRequests).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Concat(typeof(GuestRequests).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)))
            foreach (var p in m.GetParameters())
                Assert.False(p.ParameterType == typeof(string) || p.ParameterType == typeof(byte[]) || p.ParameterType == typeof(object),
                    $"{m.Name}({p.Name}) takes a free {p.ParameterType.Name}");
        // the allow-list enum is exactly the nine public reads A1-A9, all from R-ALLOW
        Assert.Equal(9, Enum.GetValues<ApiMethod>().Length);
        foreach (var n in Enum.GetNames<ApiMethod>()) Assert.Contains(n, WorkshopNames.ReadAllow);
        // the PC policies never enable A9; only the live policy does
        Assert.DoesNotContain(ApiMethod.SearchShareFile, GatePolicy.Probe(null).Methods);
        Assert.DoesNotContain(ApiMethod.SearchShareFile, GatePolicy.Crawl(null, true, true).Methods);
        Assert.Contains(ApiMethod.SearchShareFile, GatePolicy.Live().Methods);
        // the game-session gate knows exactly the six handshake ids
        Assert.Equal(new ushort[] { 3, 4, 10, 200, 202, 206 }, KbeGate.AllowedIds.Order().ToArray());
    }

    [Fact]
    public void OutboundRequest_is_only_constructed_by_the_builders()
    {
        var sites = NewObjSites(Lib.Location, "OutboundRequest");
        Assert.NotEmpty(sites);
        // (the record's own compiler-generated Clone, used by 'with', is the only other site)
        foreach (var s in sites) Assert.True(s is "OfficialRequests" or "GuestRequests" or "OutboundRequest", $"OutboundRequest constructed in {s}");
        Assert.Empty(NewObjSites(Tool.Location, "OutboundRequest"));
    }

    [Fact]
    public void Library_references_only_the_wire_primitives_from_the_server_and_the_tool_nothing()
    {
        Assert.Equal(new[]
        {
            "Cnr.Services:Cnr.Services.Kbe.KbeReader", "Cnr.Services:Cnr.Services.Kbe.KbeShort", "Cnr.Services:Cnr.Services.Kbe.KbeWriter",
            "Cnr.Services:Cnr.Services.Kbe.ProtoReader", "Cnr.Services:Cnr.Services.Kbe.ProtoWriter",
        }, ServerRefs(Lib.Location).Order().ToArray());
        Assert.Empty(ServerRefs(Tool.Location));
    }

    [Fact]
    public void No_server_project_references_the_library_or_the_tool()
    {
        string root = RepoRoot();
        foreach (var proj in Directory.GetFiles(Path.Combine(root, "server"), "*.csproj", SearchOption.AllDirectories)
                     .Concat(Directory.GetFiles(Path.Combine(root, "hosts"), "*.csproj", SearchOption.AllDirectories))
                     .Concat([Path.Combine(root, "patcher", "Cnr.Patcher.csproj")]))
        {
            var refs = ProjectRefs(File.ReadAllText(proj));
            Assert.DoesNotContain(refs, r => r.Contains("workshop-archive", StringComparison.Ordinal));
            if (Path.GetFileName(proj) is "Cnr.Services.csproj" or "Cnr.Core.csproj" or "Cnr.Standalone.csproj" or "Cnr.Patcher.csproj")
                Assert.DoesNotContain(refs, r => r.Contains("Cnr.Official", StringComparison.Ordinal));
        }
        var tool = File.ReadAllText(Path.Combine(root, "tools", "workshop-archive", "Cnr.WorkshopArchive", "Cnr.WorkshopArchive.csproj"));
        Assert.Equal(["../../../server/Official/Cnr.Official.csproj"], ProjectRefs(tool));
        Assert.DoesNotContain("PackageReference", tool);
        var lib = File.ReadAllText(Path.Combine(root, "server", "Official", "Cnr.Official.csproj"));
        Assert.Equal(["../Services/Cnr.Services.csproj"], ProjectRefs(lib));
        Assert.DoesNotContain("PackageReference", lib);
        Assert.Contains("<IsAotCompatible>true</IsAotCompatible>", lib);
    }

    [Fact]
    public void Library_has_no_crypto_no_http_client_and_no_native_imports()
    {
        // design §L.1.1: no System.Security.Cryptography inside the game process (the OpenSSL shim aborts); §L.4.4:
        // no HttpClient / SslStream / TcpClient / UdpClient in the library; checker C1: no DllImport (of libcnrboot or
        // anything else).
        var refs = TypeRefNames(Lib.Location);
        Assert.DoesNotContain(refs, r => r.StartsWith("System.Security.Cryptography.", StringComparison.Ordinal));
        foreach (var bad in new[] { "System.Net.Http.HttpClient", "System.Net.Http.SocketsHttpHandler", "System.Net.HttpWebRequest",
                     "System.Net.WebRequest", "System.Net.Security.SslStream", "System.Net.Sockets.TcpClient", "System.Net.Sockets.UdpClient" })
            Assert.DoesNotContain(bad, refs);
        using var fs = File.OpenRead(Lib.Location);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        Assert.Equal(0, md.GetTableRowCount(TableIndex.ModuleRef));
        Assert.Equal(0, md.GetTableRowCount(TableIndex.ImplMap));
        foreach (var h in md.MethodDefinitions)
            Assert.False((md.GetMethodDefinition(h).Attributes & MethodAttributes.PinvokeImpl) != 0, "P/Invoke in the library");
        foreach (var h in md.AssemblyReferences)
            Assert.DoesNotContain("Cryptography", md.GetString(md.GetAssemblyReference(h).Name));
    }

    [Fact]
    public void Network_code_sits_only_in_TcpKbeConnector_and_the_tools_HttpClientSender()
    {
        // The server assemblies have no outbound client types (design §17.7 / §L.4.4).
        foreach (var asm in new[] { typeof(Cnr.Services.Kbe.ProtoWriter).Assembly, typeof(Cnr.Core.BuildInfo).Assembly })
        {
            var refs = TypeRefNames(asm.Location);
            foreach (var bad in new[] { "System.Net.Http.HttpClient", "System.Net.Http.SocketsHttpHandler", "System.Net.HttpWebRequest", "System.Net.WebRequest", "System.Net.Security.SslStream", "System.Net.Dns", "System.Net.Sockets.UdpClient" })
                Assert.DoesNotContain(bad, refs);
            Assert.Empty(NewObjSites(asm.Location, "TcpClient"));
        }
        // the library: one outbound socket user (the game-session connector), DNS only there too
        Assert.Equal(["TcpKbeConnector"], NewObjSites(Lib.Location, "Socket").Distinct().ToArray());
        Assert.Equal(["TcpKbeConnector"], CallSites(Lib.Location, "Dns").Distinct().ToArray());
        Assert.Empty(NewObjSites(Lib.Location, "HttpClient"));
        // the tool: HttpClient and its connect socket in HttpClientSender only
        Assert.Equal(["HttpClientSender"], NewObjSites(Tool.Location, "HttpClient").Distinct().ToArray());
        Assert.Equal(["HttpClientSender"], NewObjSites(Tool.Location, "Socket").Distinct().ToArray());
    }

    [Fact]
    public void The_PC_tool_has_no_login_path_of_any_kind()
    {
        // User decisions (1) and (2): one guest per install, its random id made and stored by the embedded server; live
        // on the phone only, the PC side kept to the probe. The tool therefore references no guest, session, login,
        // game-session or random-source type of the library, declares no guest type of its own and names no account
        // path or game-session literal.
        var refs = TypeRefNames(Tool.Location);
        // (SessionToken appears only as the type of the builders' optional token parameter, which the probe leaves null)
        Assert.DoesNotContain(refs, r => r.StartsWith("Cnr.Official.Guest.", StringComparison.Ordinal) && r != "Cnr.Official.Guest.SessionToken");
        Assert.DoesNotContain(refs, r => r.StartsWith("Cnr.Official.Kbe.", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, r => r.StartsWith("Cnr.Official.Platform.", StringComparison.Ordinal));
        Assert.DoesNotContain("System.Security.Cryptography.RandomNumberGenerator", refs);
        foreach (var t in Tool.GetTypes())
        {
            Assert.DoesNotContain("Guest", t.FullName ?? t.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Login", t.FullName ?? t.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Kbe", t.FullName ?? t.Name, StringComparison.OrdinalIgnoreCase);
        }
        foreach (var s in UserStrings(Tool.Location))
        {
            Assert.DoesNotContain("/api/account", s, StringComparison.Ordinal);
            Assert.DoesNotContain("guest.json", s, StringComparison.Ordinal);
            Assert.DoesNotContain("session.json", s, StringComparison.Ordinal);
        }
        Assert.Equal(["ProbeRunner"], NewObjSites(Tool.Location, "SendGate").Distinct().ToArray());
        // no session is ever attached to a gate (the L1 rule cannot even be enabled)
        using var fs = File.OpenRead(Tool.Location);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        Assert.DoesNotContain(md.MemberReferences.Select(h => md.GetString(md.GetMemberReference(h).Name)), n => n == "UseSession");
    }

    private static string[] ProjectRefs(string csproj) =>
        System.Text.RegularExpressions.Regex.Matches(csproj, "ProjectReference Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();

    private static HashSet<string> ServerRefs(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var res = new HashSet<string>();
        foreach (var h in md.TypeReferences)
        {
            var tr = md.GetTypeReference(h);
            if (tr.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var asm = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope).Name);
            if (asm is "Cnr.Services" or "Cnr.Core")
                res.Add($"{asm}:{md.GetString(tr.Namespace)}.{md.GetString(tr.Name)}");
        }
        return res;
    }

    // ------------------------------------------------------------------ metadata helpers

    private static List<string> UserStrings(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var res = new List<string>();
        var h = MetadataTokens.UserStringHandle(1);
        while (!h.IsNil)
        {
            res.Add(md.GetUserString(h));
            h = md.GetNextHandle(h);
        }
        return res;
    }

    internal static HashSet<string> TypeRefNames(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        return md.TypeReferences.Select(h => md.GetTypeReference(h)).Select(t => md.GetString(t.Namespace) + "." + md.GetString(t.Name)).ToHashSet();
    }

    /// <summary>Declaring types (outermost) of every method body containing 'newobj' of a ctor of a type named
    /// <paramref name="typeName"/>.</summary>
    internal static List<string> NewObjSites(string path, string typeName)
    {
        var res = new List<string>();
        WalkIl(path, (md, owner, op, tok) => { if (op == 0x73 && MemberParentName(md, MetadataTokens.EntityHandle(tok)) == typeName) res.Add(owner); });
        return res;
    }

    /// <summary>Declaring types of every 'call' / 'callvirt' of a method of a type named <paramref name="typeName"/>.</summary>
    internal static List<string> CallSites(string path, string typeName)
    {
        var res = new List<string>();
        WalkIl(path, (md, owner, op, tok) => { if (op is 0x28 or 0x6F && MemberParentName(md, MetadataTokens.EntityHandle(tok)) == typeName) res.Add(owner); });
        return res;
    }

    /// <summary>Every 'ldstr' with the outermost declaring type of its method.</summary>
    private static List<(string Owner, string Literal)> LiteralSites(string path)
    {
        var res = new List<(string, string)>();
        WalkIl(path, (md, owner, op, tok) =>
        {
            if (op == 0x72) res.Add((owner, md.GetUserString(MetadataTokens.UserStringHandle(tok & 0xFFFFFF))));
        });
        return res;
    }

    /// <summary>Visit every opcode with a 4-byte token operand (newobj, call, callvirt, calli, ldstr) of every method body.</summary>
    internal static void WalkIl(string path, Action<MetadataReader, string, int, int> visit)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            var outer = td;
            while (!outer.GetDeclaringType().IsNil) outer = md.GetTypeDefinition(outer.GetDeclaringType());
            string owner = md.GetString(outer.Name); // compiler-generated closures and state machines keep the owner's name
            foreach (var mh in td.GetMethods())
            {
                var mdef = md.GetMethodDefinition(mh);
                if (mdef.RelativeVirtualAddress == 0) continue;
                var il = pe.GetMethodBody(mdef.RelativeVirtualAddress).GetILReader();
                while (il.RemainingBytes > 0)
                {
                    var op = ReadOp(ref il);
                    if (op is 0x73 or 0x28 or 0x6F or 0x72 or 0x29) visit(md, owner, op, il.ReadInt32());
                    else SkipOperand(ref il, op);
                }
            }
        }
    }

    private static int ReadOp(ref BlobReader il)
    {
        byte b = il.ReadByte();
        return b == 0xFE ? 0xFE00 | il.ReadByte() : b;
    }

    private static string? MemberParentName(MetadataReader md, EntityHandle tok)
    {
        EntityHandle parent;
        if (tok.Kind == HandleKind.MemberReference) parent = md.GetMemberReference((MemberReferenceHandle)tok).Parent;
        else if (tok.Kind == HandleKind.MethodDefinition) parent = md.GetMethodDefinition((MethodDefinitionHandle)tok).GetDeclaringType();
        else return null;
        return parent.Kind switch
        {
            HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name),
            HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)parent).Name),
            _ => null,
        };
    }

    /// <summary>Skip the operand of a CIL opcode (ECMA-335 III).</summary>
    private static void SkipOperand(ref BlobReader il, int op)
    {
        switch (op)
        {
            case 0x20: case 0x22: case 0x28: case 0x29: case 0x6F: case 0x70: case 0x71: case 0x72: case 0x74: case 0x75:
            case 0x79: case 0x7B: case 0x7C: case 0x7D: case 0x7E: case 0x7F: case 0x80: case 0x81: case 0x8C: case 0x8D:
            case 0x8F: case 0xA3: case 0xA4: case 0xA5: case 0xC2: case 0xC6: case 0xD0: case 0xDD: case 0x27: case 0x38:
            case 0x39: case 0x3A: case 0x3B: case 0x3C: case 0x3D: case 0x3E: case 0x3F: case 0x40: case 0x41: case 0x42:
            case 0x43: case 0x44: case 0xFE06: case 0xFE07: case 0xFE15: case 0xFE16: case 0xFE1C:
                il.Offset += 4; break;
            case 0x21: case 0x23: il.Offset += 8; break;
            case 0x0E: case 0x0F: case 0x10: case 0x11: case 0x12: case 0x13: case 0x1F: case 0x2B: case 0x2C: case 0x2D:
            case 0x2E: case 0x2F: case 0x30: case 0x31: case 0x32: case 0x33: case 0x34: case 0x35: case 0x36: case 0x37:
            case 0xDE: case 0xFE12:
                il.Offset += 1; break;
            case 0xFE09: case 0xFE0A: case 0xFE0B: case 0xFE0C: case 0xFE0D: case 0xFE0E:
                il.Offset += 2; break;
            case 0x45: { int n = il.ReadInt32(); il.Offset += 4 * n; break; }
        }
    }

    internal static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "Cnr.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
