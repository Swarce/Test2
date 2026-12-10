using System.Text;
using Cnr.Official;

namespace Cnr.Official.Guest;

/// <summary>What the L1 answer said, reduced to what the run may keep (design §6A.3 step 3).</summary>
public sealed class AccountLoginResult
{
    /// <summary>True only for HTTP 200, errorCode 1, the LoginRes type_url, code 1, a token and the echo check.</summary>
    public bool Ok { get; init; }
    /// <summary>"OK", the StateCode name, "http N", "apiErrorCode N ...", "no token" ... (never a value).</summary>
    public string Step { get; init; } = "";
    public int? HttpStatus { get; init; }
    public int? StateCode { get; init; }
    /// <summary>The account name in the answer is not the stored R (verifier V2.2). No value is recorded.</summary>
    public bool NameMismatch { get; init; }
    /// <summary>A lock or ban code (3, 5, 17, 18, 19): the guest is marked unusable for good.</summary>
    public bool MarksUnusable { get; init; }
    /// <summary>Memory only, used within seconds for the game-session LoginReq.</summary>
    public AccountToken? Token { get; init; }
    /// <summary><c>LoginRes.account.createTime</c> (game-session LoginReq field 3; 0 = omitted). Memory only.</summary>
    public ulong CreateTime { get; init; }
}

/// <summary>
/// Parse the L1 answer: <c>APIResponse{1 errorCode, 2 content Any(LoginRes{1 code StateCode, 2 account Account{3
/// accountName, 7 createTime, ...}, 3 token, 4 deviceLockTime})}</c> (V, all.fds). Accept only HTTP 200,
/// errorCode 1 (Success), the LoginRes type_url, code 1 (Success), a non-empty token and
/// <c>account.accountName == R</c>; keep only the token and createTime (in memory). Everything else in the answer
/// (the account id, email, phone, lastDeviceId, ...) is never stored or printed.
/// </summary>
public static class AccountLoginReply
{
    public const int Success = 1;

    /// <summary>The StateCodes that make the guest unusable for good (design §6A.4).</summary>
    public static readonly IReadOnlySet<int> UnusableCodes = new HashSet<int> { 3, 5, 17, 18, 19 };

    /// <summary>account.client StateCode names (V, all.fds).</summary>
    public static string StateCodeName(int c) => c switch
    {
        0 => "SC_Empty", 1 => "Success", 2 => "Param_Error", 3 => "UserName_Password_Error", 4 => "Server_Error",
        5 => "Account_Lock", 6 => "GameVersion_Old", 7 => "Network_Error", 8 => "UserName_Exist", 9 => "Account_NotExist",
        10 => "Email_AlreadyBind", 11 => "Email_Used", 12 => "IdentityCode_Wrong_Format", 13 => "UGC_Init_Error",
        14 => "EmailInvalid", 15 => "RequestDuplicated", 16 => "No_Service_Available", 17 => "Account_Deleting",
        18 => "Device_Lock", 19 => "Account_Processing", 20 => "BinaryNotMatch", _ => "code_" + c,
    };

    public static AccountLoginResult Parse(RawHttpResponse http, GuestIdentity guest)
    {
        if (http.Status != 200) return new() { Step = $"http {http.Status}", HttpStatus = http.Status };
        ApiAnswer a;
        try { a = ResponseParsers.ParseApiResponse(http.Body); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        { return new() { Step = "the answer is not an APIResponse", HttpStatus = 200 }; }
        if (a.ErrorCode != ApiAnswer.Success)
            return new() { Step = $"apiErrorCode {a.ErrorCode} {ApiAnswer.CodeName(a.ErrorCode)}", HttpStatus = 200 };
        if (a.TypeUrl != GuestConstants.LoginResTypeUrl) return new() { Step = "unexpected answer type", HttpStatus = 200 };

        int code = 0; byte[]? account = null; string? token = null;
        try
        {
            foreach (var f in StrictProto.ReadLenient(a.Value))
            {
                if (f.Number == 1 && f.Wire == 0) code = (int)f.Varint;
                else if (f.Number == 2 && f.Wire == 2) account = f.Bytes;
                else if (f.Number == 3 && f.Wire == 2) token = Encoding.UTF8.GetString(f.Bytes!);
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        { return new() { Step = "LoginRes did not decode", HttpStatus = 200 }; }

        if (code != Success)
            return new() { Step = StateCodeName(code), HttpStatus = 200, StateCode = code, MarksUnusable = UnusableCodes.Contains(code) };
        if (!AccountToken.TryCreate(token, out var t))
            return new() { Step = string.IsNullOrEmpty(token) ? "no token" : "the token is not printable ASCII", HttpStatus = 200, StateCode = code };

        string? name = null; ulong createTime = 0;
        if (account != null)
        {
            try
            {
                foreach (var f in StrictProto.ReadLenient(account))
                {
                    if (f.Number == 3 && f.Wire == 2) name = Encoding.UTF8.GetString(f.Bytes!);
                    else if (f.Number == 7 && f.Wire == 0) createTime = f.Varint;
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { name = null; }
        }
        if (name != guest.Id)
            return new() { Step = "ACCOUNT_NAME_MISMATCH", HttpStatus = 200, StateCode = code, NameMismatch = true };
        return new() { Ok = true, Step = "OK", HttpStatus = 200, StateCode = code, Token = t, CreateTime = createTime };
    }
}
