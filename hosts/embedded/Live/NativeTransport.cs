using System.Runtime.InteropServices;

namespace Cnr.Embedded.Live;

// The managed mirror of hosts/embedded/native/https_bridge.h (ABI 1). Layouts are frozen (checker C12) and pinned by
// tests on both sides: the C self-test checks offsetof/sizeof, NativeHttpsSenderTests checks these structs.

/// <summary><c>cnr_https_req</c>: abi@0 size@4 method@8 url@16 hdr_names@24 hdr_values@32 hdr_count@40 body@48
/// body_len@56 connect_ms@60 read_ms@64 max_resp@68, sizeof 72 (LP64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CnrHttpsReq
{
    public uint Abi, Size;
    public nint Method, Url, HdrNames, HdrValues;   // UTF-8, NUL-terminated; arrays of such pointers
    public uint HdrCount;
    public nint Body;
    public uint BodyLen, ConnectMs, ReadMs, MaxResp;
}

/// <summary><c>cnr_https_resp</c>: status@0 error@4 body@8 body_len@16 content_type@20 content_encoding@116
/// location@148, sizeof 408. <c>Body</c> is malloc'd by libcnrboot and released only through the table's free.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CnrHttpsResp
{
    public int Status, Error;
    public nint Body;
    public uint BodyLen;
    public fixed byte ContentType[96];
    public fixed byte ContentEncoding[32];
    public fixed byte Location[256];
}

/// <summary><c>cnr_native_transport_v1</c>: abi@0 size@4 https_request@8 https_free@16 https_state@24, sizeof 32.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CnrNativeTransportV1
{
    public uint Abi, Size;
    public nint Request, Free, State;
}

/// <summary>The bridge's error codes (CNR_HTTPS_E_*).</summary>
internal enum NativeHttpsError
{
    Ok = 0, Unavailable = -1, Args = -2, Busy = -3, Connect = -4, Tls = -5, Timeout = -6, Io = -7, TooLarge = -8,
    Java = -9, Disabled = -10,
}

/// <summary>The three function pointers copied out of the table libcnrboot handed over. Immutable.</summary>
internal sealed class NativeTransportFns(nint request, nint free, nint state)
{
    public nint Request { get; } = request;
    public nint Free { get; } = free;
    public nint State { get; } = state;

    /// <summary>1 ready, 0 not tried yet (the JavaVM is looked up on the first request), -1 unavailable.</summary>
    public unsafe int BridgeState() => ((delegate* unmanaged[Cdecl]<int>)State)();
}

/// <summary>
/// Holder of the native HTTPS transport (design §L.2.4). libcnrboot's server_thread calls the export
/// <c>cnr_set_native_transport</c> (NativeEntry) with its table BEFORE <c>cnr_start</c>; there is deliberately no
/// DllImport of libcnrboot anywhere (checker C1: a DllImport is a second dlopen from libcnrsrv's linker namespace, and
/// if the loaded copy were not recognised a second libcnrboot would run its constructor, and its threads, again). Without a table (an older libcnrboot, the desktop host, the tests) there is no live workshop.
/// </summary>
internal static class NativeTransport
{
    public const uint Abi = 1;
    private static volatile NativeTransportFns? _fns;

    public static NativeTransportFns? Current => _fns;

    /// <summary>Validate and copy the table. 0 ok, -1 null table, -2 wrong ABI, -3 table too small, -4 a null function.
    /// A later valid table replaces an earlier one (the loader calls it once).</summary>
    public static unsafe int Install(nint table)
    {
        if (table == 0) return -1;
        var t = (CnrNativeTransportV1*)table;
        if (t->Abi != Abi) return -2;
        if (t->Size < (uint)sizeof(CnrNativeTransportV1)) return -3;
        if (t->Request == 0 || t->Free == 0 || t->State == 0) return -4;
        _fns = new NativeTransportFns(t->Request, t->Free, t->State);
        return 0;
    }

    /// <summary>Tests only: forget the table.</summary>
    internal static void ResetForTest() => _fns = null;
}
