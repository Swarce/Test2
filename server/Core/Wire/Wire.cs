using System.Text;
using Google.Protobuf;

namespace Cnr.Core.Wire;

/// <summary>One protobuf field as it appeared on the wire (schema-free).</summary>
public readonly record struct WireField(int Number, WireFormat.WireType Type, ulong Varint, byte[]? Bytes)
{
    public string AsString() => Bytes == null ? "" : Encoding.UTF8.GetString(Bytes);
}

/// <summary>
/// Schema-free protobuf decoding. Used for logging any payload and for reading the few fields
/// the server needs before typed handlers exist.
/// </summary>
public sealed class WireMessage
{
    public IReadOnlyList<WireField> Fields { get; }

    private WireMessage(List<WireField> fields) => Fields = fields;

    public static WireMessage Parse(byte[] data)
    {
        var list = new List<WireField>();
        var input = new CodedInputStream(data);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var num = WireFormat.GetTagFieldNumber(tag);
            var type = WireFormat.GetTagWireType(tag);
            switch (type)
            {
                case WireFormat.WireType.Varint: list.Add(new(num, type, input.ReadUInt64(), null)); break;
                case WireFormat.WireType.Fixed64: list.Add(new(num, type, input.ReadFixed64(), null)); break;
                case WireFormat.WireType.Fixed32: list.Add(new(num, type, input.ReadFixed32(), null)); break;
                case WireFormat.WireType.LengthDelimited: list.Add(new(num, type, 0, input.ReadBytes().ToByteArray())); break;
                default: throw new FormatException($"unsupported wire type {type} for field {num}");
            }
        }
        return new WireMessage(list);
    }

    public static bool TryParse(byte[] data, out WireMessage msg)
    {
        try { msg = Parse(data); return true; }
        catch (Exception e) when (e is InvalidProtocolBufferException or FormatException) { msg = new WireMessage([]); return false; }
    }

    public WireField? First(int number)
    {
        foreach (var f in Fields) if (f.Number == number) return f;
        return null;
    }

    public string String(int number) => First(number)?.AsString() ?? "";
    public ulong Varint(int number) => First(number)?.Varint ?? 0;
    public byte[] Bytes(int number) => First(number)?.Bytes ?? [];
    public IEnumerable<WireField> All(int number) => Fields.Where(f => f.Number == number);

    /// <summary>Field numbers, wire types and sizes only, without values: safe to log for sensitive messages.</summary>
    public static string Outline(byte[] data)
    {
        if (!TryParse(data, out var m)) return $"<{data.Length} bytes, not protobuf>";
        var parts = m.Fields.Select(f => f.Type == WireFormat.WireType.LengthDelimited ? $"{f.Number}:len{f.Bytes?.Length ?? 0}" : $"{f.Number}:{f.Type.ToString().ToLowerInvariant()}");
        return "{ " + string.Join(' ', parts) + " }";
    }

    /// <summary>Compact one-line rendering for logs: field numbers with values, nested messages guessed.</summary>
    public static string Describe(byte[] data, int maxLen = 600, int depth = 0)
    {
        if (data.Length == 0) return "{}";
        if (!TryParse(data, out var m)) return $"<{data.Length} bytes, not protobuf>";
        var sb = new StringBuilder("{");
        foreach (var f in m.Fields)
        {
            if (sb.Length > maxLen) { sb.Append(" …"); break; }
            sb.Append(' ').Append(f.Number).Append('=');
            if (f.Bytes == null) sb.Append(f.Varint);
            else if (LooksLikeText(f.Bytes, out bool control) && !control) sb.Append('"').Append(Truncate(Encoding.UTF8.GetString(f.Bytes), 80)).Append('"');
            // a nested message whose bytes also read as text with control characters ("\n\tAbyssRank" is {1="AbyssRank"})
            else if (depth < 3 && f.Bytes.Length > 0 && TryParse(f.Bytes, out _)) sb.Append(Describe(f.Bytes, maxLen / 2, depth + 1));
            else if (control) sb.Append('"').Append(Escape(Truncate(Encoding.UTF8.GetString(f.Bytes), 80))).Append('"');
            else sb.Append('<').Append(f.Bytes.Length).Append("b>");
        }
        return sb.Append(" }").ToString();
    }

    /// <summary>True when <paramref name="b"/> is valid UTF-8 without control characters other than \n, \r and \t;
    /// <paramref name="control"/> tells whether one of those three occurs (the dump escapes them, so one request never
    /// spans two log lines).</summary>
    private static bool LooksLikeText(byte[] b, out bool control)
    {
        control = false;
        if (b.Length == 0) return true;
        try
        {
            var s = new UTF8Encoding(false, true).GetString(b);
            if (!s.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t')) return false;
            control = s.Any(c => c is '\n' or '\r' or '\t');
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }

    /// <summary>Control characters (below 0x20, and 0x7F) as \n, \r, \t or \xNN.</summary>
    public static string Escape(string s)
    {
        if (!s.Any(char.IsControl)) return s;
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
            sb.Append(c switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\x{(int)c:X2}",
                _ => c.ToString(),
            });
        return sb.ToString();
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

/// <summary>Fluent protobuf writer. Fields are written in call order; proto3 parsers accept any order.</summary>
public sealed class WireWriter
{
    private readonly MemoryStream _ms = new();
    private readonly CodedOutputStream _out;

    public WireWriter() => _out = new CodedOutputStream(_ms, leaveOpen: true);

    public WireWriter Varint(int field, ulong value)
    {
        if (value == 0) return this; // proto3 default
        _out.WriteTag(field, WireFormat.WireType.Varint);
        _out.WriteUInt64(value);
        return this;
    }

    public WireWriter Enum(int field, int value) => Varint(field, unchecked((ulong)(long)value));

    public WireWriter Bool(int field, bool value) => Varint(field, value ? 1UL : 0UL);

    public WireWriter String(int field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return this;
        _out.WriteTag(field, WireFormat.WireType.LengthDelimited);
        _out.WriteString(value);
        return this;
    }

    /// <summary>Length-delimited bytes. Written even when empty if <paramref name="always"/> (presence matters for sub-messages).</summary>
    public WireWriter Bytes(int field, byte[] value, bool always = false)
    {
        if (value.Length == 0 && !always) return this;
        _out.WriteTag(field, WireFormat.WireType.LengthDelimited);
        _out.WriteBytes(ByteString.CopyFrom(value));
        return this;
    }

    /// <summary>A sub-message. Always written (an empty sub-message still marks the field as present).</summary>
    public WireWriter Message(int field, Action<WireWriter> build)
    {
        var inner = new WireWriter();
        build(inner);
        return Bytes(field, inner.ToArray(), always: true);
    }

    /// <summary>One map entry (map fields are repeated key=1/value=2 messages).</summary>
    public WireWriter MapEntry(int field, string key, Action<WireWriter> value) =>
        Message(field, e => e.String(1, key).Message(2, value));

    public byte[] ToArray()
    {
        _out.Flush();
        return _ms.ToArray();
    }
}

/// <summary>google.protobuf.Any helpers. The client packs with the type.googleapis.com prefix.</summary>
public static class AnyWire
{
    public const string Prefix = "type.googleapis.com/";

    public static byte[] Pack(string fullName, byte[] value) =>
        new WireWriter().String(1, Prefix + fullName).Bytes(2, value).ToArray();

    /// <summary>Returns (fullName, value). The full name is the part after the last '/'.</summary>
    public static (string FullName, byte[] Value) Unpack(byte[] any)
    {
        var m = WireMessage.Parse(any);
        var url = m.String(1);
        var slash = url.LastIndexOf('/');
        return (slash >= 0 ? url[(slash + 1)..] : url, m.Bytes(2));
    }
}
