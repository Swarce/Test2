using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Cnr.Services.Kbe;
using Cnr.Official.Guest;
using Cnr.Official;

namespace Cnr.Tests.Workshop.Fakes;

/// <summary>
/// Synthetic guest-login answers in the recorded SHAPE only (field numbers from the descriptor set, values invented;
/// design §17.13): APIResponse / LoginRes / Account for L1, and LoginExtraData for alias 23. No captured reply and
/// no real constant of the game are in the repo: the stock Greetings channel is replaced by
/// <see cref="BusinessId"/>, whose hash the test assembly installs once at load.
/// </summary>
internal static class SyntheticGuest
{
    /// <summary>A synthetic stand-in for the game's Greetings channel (32 lowercase hex, invented).</summary>
    public const string BusinessId = "feedfacecafebeef0123456789abcdef";
    public const string AccountToken = "acct-synthetic-1";
    public const string ApiToken = "tok-synthetic-1";
    public const ulong CreateTime = 1_765_000_000;
    public const string KbeAccountName = "synthetic-account-1";

    [ModuleInitializer]
    internal static void InstallSyntheticHash() =>
        BusinessIdSource.ExpectedSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(BusinessId)));

    /// <summary>The account name (field 2) of an L1 body.</summary>
    public static string RequestAccountName(OutboundRequest q)
    {
        var any = Field(q.Body!, 2)!;
        var login = Field(any, 2)!;
        return Encoding.ASCII.GetString(Field(login, 2)!);
    }

    private static byte[]? Field(byte[] msg, int n)
    {
        var r = new ProtoReader(msg);
        byte[]? res = null;
        while (r.ReadTag(out int f, out int w))
        {
            if (w == 2) { var b = r.Bytes(); if (f == n) res = b; }
            else r.Skip(w);
        }
        return res;
    }

    public static byte[] Account(string? accountName, ulong createTime = CreateTime)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, 900_001);                 // id
        w.OptString(3, accountName);             // accountName
        w.OptString(4, accountName);             // password (echo, as I)
        w.OptVarint(7, createTime);              // createTime
        w.OptVarint(8, createTime);              // lastLoginTime
        w.OptString(15, accountName);            // lastDeviceId
        w.OptVarint(16, 2);                      // platform
        w.OptString(19, "GOOGLEPLAY");           // publishChannel
        return w.ToArray();
    }

    public static byte[] LoginRes(int code, byte[]? account, string? token, ulong deviceLockTime = 0)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)code);
        if (account != null) w.LenField(2, account);
        w.OptString(3, token);
        w.OptVarint(4, deviceLockTime);
        return w.ToArray();
    }

    public static byte[] LoginAnswer(int code, string? accountName, string? token = AccountToken, ulong createTime = CreateTime) =>
        SyntheticUgc.ApiResponse(1, GuestConstants.LoginResTypeUrl, LoginRes(code, accountName == null ? null : Account(accountName, createTime), token));

    /// <summary>The default L1 success: code 1, the request's account name echoed, a synthetic account token.</summary>
    public static byte[] LoginAnswerFor(OutboundRequest q) => LoginAnswer(1, RequestAccountName(q));

    /// <summary>LoginExtraData with field 3 (token) and a few other fields the tool must ignore.</summary>
    public static byte[] LoginExtraData(string? token)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, 7);
        w.OptString(3, token);
        var cr = new ProtoWriter(); cr.OptVarint(1, 1);
        w.LenField(5, cr.ToArray());
        return w.ToArray();
    }
}
