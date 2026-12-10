using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Ugc;
using Cnr.Services.Profile;
using static Cnr.Tests.Workshop.NoWriteBuildableTests;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §L.4.4 for the live gallery (Cnr.WorkshopLive, part c): the project that runs inside the game process has no
/// crypto, no .NET outbound client, no socket, no DNS and no P/Invoke of its own; it never builds a request itself (only
/// the library's typed builders do) and names no write; Cnr.Services keeps "no outbound code" (it references neither
/// Cnr.Official nor Cnr.WorkshopLive; IOfficialGallery has no network type); and only the embedded host wires it.
/// </summary>
public sealed class LiveReferenceTests
{
    private static readonly Assembly Live = typeof(Cnr.WorkshopLive.LiveWorkshop).Assembly;
    private static readonly Assembly Services = typeof(UgcApi).Assembly;

    [Fact]
    public void The_live_gallery_has_no_crypto_no_outbound_client_no_socket_and_no_native_imports()
    {
        var refs = TypeRefNames(Live.Location);
        Assert.DoesNotContain(refs, r => r.StartsWith("System.Security.Cryptography.", StringComparison.Ordinal));
        foreach (var bad in new[] { "System.Net.Http.HttpClient", "System.Net.Http.SocketsHttpHandler", "System.Net.HttpWebRequest",
                     "System.Net.WebRequest", "System.Net.Security.SslStream", "System.Net.Sockets.TcpClient", "System.Net.Sockets.UdpClient",
                     "System.Net.Sockets.Socket", "System.Net.Dns" })
            Assert.DoesNotContain(bad, refs);
        using var fs = File.OpenRead(Live.Location);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        Assert.Equal(0, md.GetTableRowCount(TableIndex.ModuleRef));
        Assert.Equal(0, md.GetTableRowCount(TableIndex.ImplMap));
        foreach (var h in md.AssemblyReferences)
            Assert.DoesNotContain("Cryptography", md.GetString(md.GetAssemblyReference(h).Name));
    }

    [Fact]
    public void The_live_gallery_never_builds_a_request_or_a_transport_of_its_own_and_names_no_write()
    {
        Assert.Empty(NewObjSites(Live.Location, "OutboundRequest"));
        Assert.Empty(NewObjSites(Live.Location, "GatedTransport"));          // the host's factory makes it
        Assert.Equal(["LiveSession"], NewObjSites(Live.Location, "SendGate").Distinct().ToArray());
        Assert.Empty(NewObjSites(Live.Location, "TcpKbeConnector"));          // the host hands the connector in
        var names = new List<string>();
        foreach (var t in Live.GetTypes())
        {
            names.Add(t.FullName ?? t.Name);
            foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                names.Add(t.Name + "." + m.Name);
        }
        foreach (var n in names)
            foreach (var w in WorkshopNames.Writes.Concat(["Upload", "Purchase", "Mail", "Chat", "Reward"]))
                Assert.False(n.Contains(w, StringComparison.Ordinal), $"{n} contains {w}");
    }

    [Fact]
    public void Services_keeps_no_outbound_code_and_only_the_embedded_host_wires_the_live_gallery()
    {
        var asmRefs = Services.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain("Cnr.Official", asmRefs);
        Assert.DoesNotContain("Cnr.WorkshopLive", asmRefs);
        foreach (var m in typeof(IOfficialGallery).GetMethods())
            foreach (var t in m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType))
                Assert.False(t.Namespace?.StartsWith("System.Net", StringComparison.Ordinal) == true, $"{m.Name} uses {t}");
        string root = RepoRoot();
        foreach (var proj in Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories).Where(p => !p.Contains("/bin/") && !p.Contains("/obj/")))
        {
            string text = File.ReadAllText(proj);
            bool refsLive = text.Contains("WorkshopLive/Cnr.WorkshopLive.csproj", StringComparison.Ordinal);
            string name = Path.GetFileName(proj);
            Assert.True(!refsLive || name is "Cnr.Embedded.csproj" or "Cnr.Tests.csproj", $"{name} references Cnr.WorkshopLive");
        }
        var live = File.ReadAllText(Path.Combine(root, "server", "WorkshopLive", "Cnr.WorkshopLive.csproj"));
        Assert.Contains("<IsAotCompatible>true</IsAotCompatible>", live);
        Assert.DoesNotContain("PackageReference", live);
    }

    [Fact]
    public async Task Profile_answers_for_an_official_creator_id_are_benign()
    {
        // checker C13: an official creator's page may ask the local profile services about the mapped avatar id
        var k = new OnlineKit();
        var fe = new FrontendService();
        ProfileApiHandlers.Register(fe, k.Store, null, k.Time);
        ulong creator = OfficialIds.Base + 7002;
        var packed = new ProtoWriter(); packed.Varint(creator);
        foreach (var (svc, method) in new[] { ("social", "GetAvatarsAllData"), ("social", "GetAvatarsShareData"),
                     ("battle-statistic", "GetAvatarsBattleLevel"), ("battle-statistic", "GetAvatarsBattleSoloLevel"),
                     ("rank", "GetRankByIds"), ("battle-statistic", "GetAvatarLastBattleResultList") })
        {
            foreach (var body in new[] { Msg(w => w.LenField(1, packed.ToArray())), Msg(w => w.VarintField(1, creator)), Msg(w => w.VarintField(2, creator)) })
            {
                var r = await fe.DispatchAsync(new ApiCall(svc, method, "", method + "Request", body));
                Assert.Equal(ApiErrorCode.Success, r.Code);
            }
        }
    }

    private static byte[] Msg(Action<ProtoWriter> f) { var w = new ProtoWriter(); f(w); return w.ToArray(); }
}
