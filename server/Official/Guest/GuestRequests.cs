using Cnr.Services.Kbe;
using Cnr.Official;

namespace Cnr.Official.Guest;

/// <summary>
/// The ONE account request the tool can build (design §4 row L1, §6A.3 step 2): the stock visitor login of the stored
/// guest, byte for byte the shape a fresh install sends (V, device byte counts):
/// <code>
/// APIRequest (field 1 token ABSENT)
///   2 content = Any{1 type_url ".../riovox.protocol.account.client.LoginReq", 2 value = LoginReq}
///     LoginReq{2 accountName = R, 3 password = R, 5 autoCreate = true, [6 countryCode = US(1)],
///              7 deviceId = R, 8 platform = GooglePlay(2), 9 extraData = Greetings{3 channel = businessId},
///              10 publishChannel = "GOOGLEPLAY"}
/// </code>
/// 223 bytes in the first-launch shape (with field 6, until one run completed L1 and the game-session login), 221
/// bytes in the later ReqSignIn shape. Never the 219-byte ReLogin shape (autoCreate false), never a token, never an
/// idp other than Visitor (0, not on the wire), never mrData. The only parameters are the router's FRONTEND and the
/// stored guest: nothing free-form can reach the body. The SendGate's L1 rule (<see cref="GuestLoginRule"/>)
/// re-checks the final bytes independently.
/// </summary>
public static class GuestRequests
{
    /// <summary>L1: POST {FRONTEND}/api/account/ReqLogin with the stored guest's visitor login.</summary>
    public static OutboundRequest ReqLogin(ServerTarget frontend, GuestIdentity guest) =>
        new("POST", frontend.Origin + GuestConstants.ReqLoginPath, OfficialRequests.FixedHeaders(post: true), Body(guest),
            guest.KbeLoginCompleted ? "L1 account login (sign-in shape)" : "L1 account login (first-launch shape)");

    /// <summary>The canonical L1 body for <paramref name="guest"/> (first-launch shape while
    /// <see cref="GuestIdentity.KbeLoginCompleted"/> is false).</summary>
    internal static byte[] Body(GuestIdentity guest)
    {
        var greetings = new ProtoWriter();
        greetings.OptString(3, guest.BusinessId); // Greetings.channel; 4 mrData and 6 extData are empty (V)
        var login = new ProtoWriter();
        login.OptString(2, guest.Id);             // accountName
        login.OptString(3, guest.Id);             // password (clear text, as stock)
        login.OptBool(5, true);                   // autoCreate
        if (!guest.KbeLoginCompleted) login.OptVarint(6, GuestConstants.CountryUs);
        login.OptString(7, guest.Id);             // deviceId
        login.OptVarint(8, GuestConstants.PlatformGooglePlay);
        login.LenField(9, greetings.ToArray());   // extraData (34 bytes)
        login.OptString(10, GuestConstants.PublishChannel);
        var any = new ProtoWriter();
        any.OptString(1, GuestConstants.LoginReqTypeUrl);
        any.LenField(2, login.ToArray());
        var req = new ProtoWriter();
        req.LenField(2, any.ToArray());           // APIRequest field 1 (token) is never written
        return req.ToArray();
    }

    /// <summary>The body length of each shape (V, device byte counts).</summary>
    public const int FirstLaunchLength = 223, SignInLength = 221;
}

/// <summary>
/// The SendGate's rule L1 (design §6A.5), checked on the final bytes: POST to the exact FRONTEND origin of this
/// run's accepted router answer at exactly /api/account/ReqLogin (the SendGate checks scheme, host, port, path and
/// headers), the body parses as APIRequest without field 1 and with exactly one Any of the account LoginReq type,
/// LoginReq has exactly fields 2, 3, 5, [6], 7, 8, 9, 10 in that order with 2 == 3 == 7 == the stored R, 5 == true,
/// 6 present (== 1) iff kbeLoginCompleted is false, 8 == 2, 9 == the 34-byte Greetings of the stored guest, 10 ==
/// "GOOGLEPLAY", the total is 223 / 221 bytes, and the canonical re-encoding equals the bytes. Last, the run budget
/// must permit a login; the slot is consumed here, right before the send.
/// </summary>
public sealed class GuestLoginRule(GuestIdentity guest, RunBudget budget)
{
    public void Check(byte[] body)
    {
        var outer = StrictProto.ReadStrict(body);
        if (outer.Any(f => f.Number == 1)) throw new GateRefused("L1: APIRequest.token must be absent");
        if (outer.Count != 1 || outer[0].Number != 2 || outer[0].Wire != 2) throw new GateRefused("L1: APIRequest must hold exactly one Any");
        var any = StrictProto.ReadStrict(outer[0].Bytes!);
        if (any.Count != 2 || any[0].Number != 1 || any[0].Wire != 2 || any[1].Number != 2 || any[1].Wire != 2)
            throw new GateRefused("L1: the Any must be exactly {1 type_url, 2 value}");
        if (!any[0].Bytes!.AsSpan().SequenceEqual(System.Text.Encoding.ASCII.GetBytes(GuestConstants.LoginReqTypeUrl)))
            throw new GateRefused("L1: the type_url is not the account LoginReq");

        var fields = StrictProto.ReadStrict(any[1].Bytes!);
        int[] expected = guest.KbeLoginCompleted ? [2, 3, 5, 7, 8, 9, 10] : [2, 3, 5, 6, 7, 8, 9, 10];
        if (!fields.Select(f => f.Number).SequenceEqual(expected))
            throw new GateRefused($"L1: LoginReq fields must be exactly {string.Join(",", expected)} in this order (got {string.Join(",", fields.Select(f => f.Number))})");
        var id = System.Text.Encoding.ASCII.GetBytes(guest.Id);
        foreach (var f in fields)
        {
            bool ok = f.Number switch
            {
                2 or 3 or 7 => f.Wire == 2 && f.Bytes!.AsSpan().SequenceEqual(id),
                5 => f.Wire == 0 && f.Varint == 1,
                6 => f.Wire == 0 && f.Varint == GuestConstants.CountryUs,
                8 => f.Wire == 0 && f.Varint == GuestConstants.PlatformGooglePlay,
                9 => f.Wire == 2 && GreetingsOk(f.Bytes!),
                10 => f.Wire == 2 && f.Bytes!.AsSpan().SequenceEqual(System.Text.Encoding.ASCII.GetBytes(GuestConstants.PublishChannel)),
                _ => false,
            };
            if (!ok) throw new GateRefused($"L1: LoginReq field {f.Number} is not the stored guest's stock value");
        }
        int len = guest.KbeLoginCompleted ? GuestRequests.SignInLength : GuestRequests.FirstLaunchLength;
        if (body.Length != len) throw new GateRefused($"L1: the body must be {len} bytes (got {body.Length})");
        if (!body.AsSpan().SequenceEqual(GuestRequests.Body(guest))) throw new GateRefused("L1: the body is not the canonical encoding");
        budget.ConsumeL1();
    }

    private bool GreetingsOk(byte[] g)
    {
        var fs = StrictProto.ReadStrict(g);
        return g.Length == 34 && fs.Count == 1 && fs[0].Number == 3 && fs[0].Wire == 2
               && BusinessIdSource.IsStock(System.Text.Encoding.ASCII.GetString(fs[0].Bytes!))
               && fs[0].Bytes!.AsSpan().SequenceEqual(System.Text.Encoding.ASCII.GetBytes(guest.BusinessId));
    }
}
