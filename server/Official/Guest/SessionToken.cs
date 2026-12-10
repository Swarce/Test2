using System.Text;
using Cnr.Services.Kbe;

namespace Cnr.Official.Guest;

/// <summary>
/// The /api browsing token (LoginExtraData field 3, pushed by the baseapp in alias 23; design §6A.3 step 6). Opaque:
/// there is no public string getter and <see cref="ToString"/> prints only its length. It is written into
/// APIRequest field 1 with <see cref="Write"/>, compared with <see cref="Matches"/>, and stored only by
/// <see cref="SessionStore"/> in guest/session.json (the git-ignored work dir; never packed, never printed).
/// </summary>
public sealed class SessionToken
{
    private readonly string _value;

    private SessionToken(string value) { _value = value; }

    /// <summary>1..4096 printable ASCII characters (I), else false.</summary>
    public static bool TryCreate(string? value, out SessionToken? token)
    {
        token = TokenText.IsValid(value, GuestConstants.TokenMaxLength) ? new SessionToken(value!) : null;
        return token != null;
    }

    public int Length => _value.Length;

    /// <summary>Write the token as a protobuf string field (APIRequest.token).</summary>
    internal void Write(ProtoWriter w, int field) => w.OptString(field, _value);

    /// <summary>True when <paramref name="utf8"/> is exactly this token.</summary>
    internal bool Matches(ReadOnlySpan<byte> utf8) => utf8.SequenceEqual(Encoding.ASCII.GetBytes(_value));

    internal bool SameAs(SessionToken? other) => other != null && other._value == _value;

    /// <summary>Only <see cref="SessionStore"/> persists the value.</summary>
    internal string ValueForStore => _value;

    /// <summary>Tests and leak checks only: the bytes as they would appear on the wire or in a file.</summary>
    internal byte[] Utf8 => Encoding.ASCII.GetBytes(_value);

    public override string ToString() => $"token: present ({Length} chars)";
}

/// <summary>
/// The account token from L1 (<c>LoginRes.token</c>). It is NOT the /api token: it goes only into the game-session
/// LoginReq field 1 within seconds and is then dropped. Memory only; never logged or stored (design §6A.4).
/// </summary>
public sealed class AccountToken
{
    private readonly string _value;
    private AccountToken(string value) { _value = value; }

    public static bool TryCreate(string? value, out AccountToken? token)
    {
        token = TokenText.IsValid(value, GuestConstants.TokenMaxLength) ? new AccountToken(value!) : null;
        return token != null;
    }

    public int Length => _value.Length;
    internal void Write(ProtoWriter w, int field) => w.OptString(field, _value);
    internal byte[] Utf8 => Encoding.ASCII.GetBytes(_value);
    public override string ToString() => $"account token: present ({Length} chars)";
}

/// <summary>
/// The account name the loginapp returned in 502, the only value <c>loginBaseapp</c> may carry besides the fixed
/// password (design §6A.3 step 5): non-empty printable ASCII without NUL, at most 64 bytes. Memory only.
/// </summary>
public sealed class KbeAccountName
{
    private readonly string _value;
    private KbeAccountName(string value) { _value = value; }

    public static bool TryCreate(string? value, out KbeAccountName? name)
    {
        name = TokenText.IsValid(value, GuestConstants.KbeMaxAccountName) ? new KbeAccountName(value!) : null;
        return name != null;
    }

    internal string Value => _value;
    internal bool SameAs(KbeAccountName? other) => other != null && other._value == _value;
    public override string ToString() => $"account name: present ({_value.Length} chars)";
}

internal static class TokenText
{
    /// <summary>Non-empty, at most <paramref name="max"/> characters, printable ASCII (0x21..0x7E) only.</summary>
    public static bool IsValid(string? v, int max)
    {
        if (string.IsNullOrEmpty(v) || v.Length > max) return false;
        foreach (char c in v) if (c is < (char)0x21 or > (char)0x7E) return false;
        return true;
    }
}
