using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using static Cnr.Tests.Workshop.NoWriteBuildableTests;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §L.4.4 and checker C1, for the embedded host (Cnr.Embedded, libcnrsrv.so): libcnrboot is never imported
/// (its table comes through cnr_set_native_transport), the native transport's function pointers are called only by
/// NativeHttpsSender / NativeTransportFns, the native sender exists only inside a GatedTransport, and the host has no
/// .NET outbound client of its own (no HttpClient, SslStream, TcpClient, WebRequest, no outbound socket).
/// </summary>
public sealed class EmbeddedLiveReferenceTests
{
    private static readonly string Host = typeof(Cnr.Embedded.NativeEntry).Assembly.Location;

    [Fact]
    public void Libcnrboot_is_never_imported_or_loaded_by_name()
    {
        using var fs = File.OpenRead(Host);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var modules = Enumerable.Range(1, md.GetTableRowCount(TableIndex.ModuleRef))
            .Select(i => md.GetString(md.GetModuleReference(MetadataTokens.ModuleReferenceHandle(i)).Name)).ToArray();
        Assert.Equal(["liblog.so"], modules);                     // the logcat sink only
        Assert.DoesNotContain(modules, m => m.Contains("cnrboot", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(CallSites(Host, "NativeLibrary"));
    }

    [Fact]
    public void Native_function_pointers_are_called_only_by_the_transport_types()
    {
        var calli = new List<string>();
        WalkIl(Host, (_, owner, op, _) => { if (op == 0x29) calli.Add(owner); });
        Assert.NotEmpty(calli);
        Assert.All(calli, o => Assert.True(o is "NativeHttpsSender" or "NativeTransportFns", $"calli in {o}"));
    }

    [Fact]
    public void The_native_sender_exists_only_inside_a_gated_transport_and_never_builds_requests()
    {
        Assert.Equal(["NativeHttpsSender"], NewObjSites(Host, "NativeHttpsSender").Distinct().ToArray());
        Assert.Equal(["NativeHttpsSender"], NewObjSites(Host, "GatedTransport").Distinct().ToArray());
        Assert.Empty(NewObjSites(Host, "OutboundRequest"));
    }

    [Fact]
    public void The_host_has_no_dotnet_outbound_client()
    {
        var refs = TypeRefNames(Host);
        foreach (var bad in new[] { "System.Net.Http.HttpClient", "System.Net.Http.SocketsHttpHandler", "System.Net.HttpWebRequest",
                     "System.Net.WebRequest", "System.Net.Security.SslStream", "System.Net.Sockets.TcpClient", "System.Net.Sockets.UdpClient" })
            Assert.DoesNotContain(bad, refs);
        Assert.DoesNotContain(refs, r => r.StartsWith("System.Security.Cryptography.", StringComparison.Ordinal));
        Assert.Empty(NewObjSites(Host, "Socket"));
    }
}
