using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Cnr.WorkshopArchive.Official;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §17.3 / §5.1 layer 3: no write request type can even be built. Reflection and an IL metadata scan of the
/// tool assembly: no type, method or string literal names a write; the builders are exactly A0-A8 and G1-G3 and take
/// no free method name, type_url, path or raw bytes; the tool references nothing of the server but the protobuf
/// reader / writer; no server project references the tool; only the tool has network code.
/// </summary>
public sealed class NoWriteBuildableTests
{
    private static readonly Assembly Tool = typeof(SendGate).Assembly;

    private static readonly string[] ForbiddenWords =
    [
        .. WorkshopNames.Writes, "SearchShareFile", "Login", "Kbe", "KBE", "Account", "Greetings", "Yidun", "NetworkV2",
        "BytesStorage", "bytes-storage", "Gateway", "GATEWAY", "STORAGE", "DeviceId", "deviceId", "Upload", "WebRequest",
        "SubRequest", "Guest", "Visitor",
    ];

    [Fact]
    public void No_type_or_member_names_a_write_or_an_identity_call()
    {
        var names = new List<string>();
        foreach (var t in Tool.GetTypes())
        {
            names.Add(t.FullName ?? t.Name);
            foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                names.Add(t.Name + "." + m.Name);
        }
        foreach (var n in names)
            foreach (var w in ForbiddenWords)
                Assert.False(n.Contains(w, StringComparison.Ordinal), $"{n} contains {w}");
    }

    [Fact]
    public void No_string_literal_in_the_tool_names_a_write_or_another_service()
    {
        var strings = UserStrings(Tool.Location);
        Assert.Contains(strings, s => s.Contains("/router/ServerCheck"));
        string[] forbidden = [.. WorkshopNames.Writes, "/api/account", "account/", "bytes-storage", "ReqLogin", "/User/", "Check/",
            "Message.", "Payment.", "push/", "dun-163", "KBE", "STORAGE", "GATEWAY", "storage-proxy", "riovox.com"];
        foreach (var s in strings)
            foreach (var w in forbidden)
                Assert.False(s.Contains(w, StringComparison.Ordinal), $"literal \"{s}\" contains {w}");
    }

    [Fact]
    public void Builders_are_exactly_A0_to_A8_and_G1_to_G3_with_typed_parameters_only()
    {
        var methods = typeof(OfficialRequests).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.Name).OrderBy(x => x).ToArray();
        string[] expected =
        [
            "CreatorIcon", "GetRecommends", "GetShadowRank", "GetShareFile", "GetShareFileBySystemTags", "GetShareFileRank",
            "GetShareFileVersionInfo", "GetSystemRecommends", "GetUserInfoByIds", "ServerCheck", "ShadowBlob", "ShareBlob",
        ];
        Assert.Equal(expected.OrderBy(x => x), methods);
        foreach (var m in typeof(OfficialRequests).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Where(m => m.IsPublic))
            foreach (var p in m.GetParameters())
                Assert.False(p.ParameterType == typeof(string) || p.ParameterType == typeof(byte[]) || p.ParameterType == typeof(object),
                    $"{m.Name}({p.Name}) takes a free {p.ParameterType.Name}");
        // the allow list enum is exactly A1-A8
        Assert.Equal(8, Enum.GetValues<ApiMethod>().Length);
        foreach (var n in Enum.GetNames<ApiMethod>()) Assert.Contains(n, WorkshopNames.ReadAllow);
    }

    [Fact]
    public void OutboundRequest_is_only_constructed_by_the_builders()
    {
        // Scan IL for 'newobj OutboundRequest::.ctor' sites per declaring type.
        var sites = NewObjSites(Tool.Location, "OutboundRequest");
        Assert.NotEmpty(sites);
        // (the record's own compiler-generated Clone, used by 'with', is the only other site)
        foreach (var s in sites) Assert.True(s is "OfficialRequests" or "OutboundRequest", $"OutboundRequest constructed in {s}");
    }

    [Fact]
    public void Tool_references_only_the_protobuf_reader_and_writer_from_the_server()
    {
        using var fs = File.OpenRead(Tool.Location);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var serverRefs = new HashSet<string>();
        foreach (var h in md.TypeReferences)
        {
            var tr = md.GetTypeReference(h);
            if (tr.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var asm = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope).Name);
            if (asm is "Cnr.Services" or "Cnr.Core")
                serverRefs.Add($"{asm}:{md.GetString(tr.Namespace)}.{md.GetString(tr.Name)}");
        }
        Assert.Equal(new[] { "Cnr.Services:Cnr.Services.Kbe.ProtoReader", "Cnr.Services:Cnr.Services.Kbe.ProtoWriter" }, serverRefs.Order().ToArray());
    }

    [Fact]
    public void No_server_project_references_the_tool_and_the_tool_references_only_Services()
    {
        string root = RepoRoot();
        foreach (var proj in Directory.GetFiles(Path.Combine(root, "server"), "*.csproj", SearchOption.AllDirectories)
                     .Concat(Directory.GetFiles(Path.Combine(root, "hosts"), "*.csproj", SearchOption.AllDirectories))
                     .Concat([Path.Combine(root, "patcher", "Cnr.Patcher.csproj")]))
            Assert.DoesNotContain("workshop-archive", File.ReadAllText(proj));
        var tool = File.ReadAllText(Path.Combine(root, "tools", "workshop-archive", "Cnr.WorkshopArchive", "Cnr.WorkshopArchive.csproj"));
        var refs = System.Text.RegularExpressions.Regex.Matches(tool, "ProjectReference Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(["../../../server/Services/Cnr.Services.csproj"], refs);
        Assert.DoesNotContain("PackageReference", tool);
    }

    [Fact]
    public void Network_code_lives_only_in_the_tool_and_only_in_GatedTransport()
    {
        // The server assemblies have no outbound client types (design §17.7, the part this slice can check).
        foreach (var asm in new[] { typeof(Cnr.Services.Kbe.ProtoWriter).Assembly, typeof(Cnr.Core.BuildInfo).Assembly })
        {
            var refs = TypeRefNames(asm.Location);
            foreach (var bad in new[] { "System.Net.Http.HttpClient", "System.Net.Http.SocketsHttpHandler", "System.Net.HttpWebRequest", "System.Net.WebRequest", "System.Net.Security.SslStream", "System.Net.Dns", "System.Net.Sockets.UdpClient" })
                Assert.DoesNotContain(bad, refs);
            // accepted (listening) TcpClients are fine; a server never constructs an outbound one
            Assert.Empty(NewObjSites(asm.Location, "TcpClient"));
        }
        // Inside the tool, HttpClient is used by one type only.
        var users = NewObjSites(Tool.Location, "HttpClient");
        Assert.Equal(["HttpClientSender"], users.Distinct().ToArray());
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

    private static HashSet<string> TypeRefNames(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        return md.TypeReferences.Select(h => md.GetTypeReference(h)).Select(t => md.GetString(t.Namespace) + "." + md.GetString(t.Name)).ToHashSet();
    }

    /// <summary>Declaring types (outermost) of every method body containing 'newobj' of a ctor of a type named
    /// <paramref name="typeName"/>.</summary>
    private static List<string> NewObjSites(string path, string typeName)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var res = new List<string>();
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            var outer = td;
            while (!outer.GetDeclaringType().IsNil) outer = md.GetTypeDefinition(outer.GetDeclaringType());
            string owner = md.GetString(outer.Name);
            int lt = owner.IndexOf('<'); // compiler-generated closures and state machines keep the owner's name
            foreach (var mh in td.GetMethods())
            {
                var mdef = md.GetMethodDefinition(mh);
                if (mdef.RelativeVirtualAddress == 0) continue;
                var il = pe.GetMethodBody(mdef.RelativeVirtualAddress).GetILReader();
                while (il.RemainingBytes > 0)
                {
                    var op = ReadOp(ref il);
                    if (op == 0x73) // newobj
                    {
                        var tok = MetadataTokens.EntityHandle(il.ReadInt32());
                        if (CtorTypeName(md, tok) == typeName) res.Add(owner);
                    }
                    else SkipOperand(ref il, op);
                }
            }
        }
        return res;
    }

    private static int ReadOp(ref BlobReader il)
    {
        byte b = il.ReadByte();
        return b == 0xFE ? 0xFE00 | il.ReadByte() : b;
    }

    private static string? CtorTypeName(MetadataReader md, EntityHandle tok)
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
