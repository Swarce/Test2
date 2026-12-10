using System.Text;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Common;

/// <summary>
/// Shared encoders for CommonRequest replies and online pushes. The three success shapes of the response classes
/// (an <c>isSuccess</c> bool, a <c>code</c> enum or an <c>errorCode</c> enum, all field 1, Success = 1) encode the same
/// bytes <c>08 01</c>; <see cref="Ok"/> starts a response with it. <see cref="WriteRewards"/> ALWAYS writes the rewards
/// field on success, even empty: 23 global handlers dereference <c>res.rewards</c> after the success test and throw on
/// null, which hangs the spinner (events verifier corr. 1).
/// </summary>
public static class CommonCodec
{
    public const string TypeUrlBase = "type.googleapis.com/riovox.protocol.";

    /// <summary>type_url of a kbe.client message (every CommonRequest response unless noted).</summary>
    public static string Kbe(string message) => TypeUrlBase + "kbe.client." + message;
    /// <summary>type_url of a task.client message (ReceiveTaskRewardsResponse).</summary>
    public static string Task(string message) => TypeUrlBase + "task.client." + message;
    /// <summary>type_url of a common.client message (CommonNotify payloads for event / battle-pass state).</summary>
    public static string Common(string message) => TypeUrlBase + "common.client." + message;
    /// <summary>type_url of a homeland.client message (HomelandSpace, ColeeShop, AddFishingRodsNotice, OnFishingRecordChanged).</summary>
    public static string Homeland(string message) => TypeUrlBase + "homeland.client." + message;

    /// <summary>The response type_url of a CommonRequest kind: "XRequest" -> kbe.client "XResponse".</summary>
    public static string ResponseFor(string kind)
        => Kbe((kind.EndsWith("Request", StringComparison.Ordinal) ? kind[..^"Request".Length] : kind) + "Response");

    /// <summary>CommonResponse{1 CallId, 2 ErrorCode, 3 Any{1 type_url, 2 value}}. Content is always present (the client
    /// downgrades to failure when the Any is missing or its type_url does not match).</summary>
    public static byte[] Envelope(ulong callId, int errorCode, string typeUrl, byte[] value)
    {
        var any = new ProtoWriter();
        any.LenField(1, Encoding.UTF8.GetBytes(typeUrl));
        any.LenField(2, value);
        var resp = new ProtoWriter();
        resp.VarintField(1, callId);
        resp.VarintField(2, unchecked((ulong)(long)errorCode));
        resp.LenField(3, any.ToArray());
        return resp.ToArray();
    }

    /// <summary>A response writer with field 1 = Success (1) already written: isSuccess=true / code=1 / errorCode=1.</summary>
    public static ProtoWriter Ok()
    {
        var w = new ProtoWriter();
        w.VarintField(1, 1);
        return w;
    }

    /// <summary>A response writer with field 1 = <paramref name="code"/> (a failure enum value; 0 writes nothing, the
    /// proto3 default).</summary>
    public static ProtoWriter Code(int code)
    {
        var w = new ProtoWriter();
        WriteInt32(w, 1, code);
        return w;
    }

    /// <summary>The bytes of a bare success response (<c>08 01</c>).</summary>
    public static byte[] OkBytes() => Ok().ToArray();

    /// <summary>Write a RewardList field, ALWAYS (an empty list is a zero-length field, never absent).</summary>
    public static void WriteRewards(ProtoWriter w, int field, IEnumerable<Reward> rewards)
        => w.LenField(field, RewardList.Encode(rewards));

    /// <summary>An int32 field written only when non-zero; negative values are the 10-byte sign-extended varint
    /// (protobuf int32, e.g. map&lt;PropertyType, int32&gt; values in SystemWeaponModifiedRecord).</summary>
    public static void WriteInt32(ProtoWriter w, int field, int value)
    {
        if (value != 0) w.VarintField(field, unchecked((ulong)(long)value));
    }

    /// <summary>An int32 field written even when zero (map values, where the entry needs both key and value).</summary>
    public static void WriteInt32Always(ProtoWriter w, int field, int value) => w.VarintField(field, unchecked((ulong)(long)value));

    /// <summary>map&lt;uint32, uint32&gt; entries {1 key, 2 value} in ascending key order, key and value always written.
    /// <paramref name="skipZero"/> drops entries whose value is 0.</summary>
    public static void WriteU32Map(ProtoWriter w, int field, IReadOnlyDictionary<uint, uint> map, bool skipZero = true)
    {
        foreach (var (k, v) in map.OrderBy(kv => kv.Key))
        {
            if (skipZero && v == 0) continue;
            var e = new ProtoWriter();
            e.VarintField(1, k);
            e.VarintField(2, v);
            w.LenField(field, e.ToArray());
        }
    }

    /// <summary>map&lt;uint32, int32&gt; entries (int32 values sign-extended), ascending keys.</summary>
    public static void WriteI32Map(ProtoWriter w, int field, IReadOnlyDictionary<uint, int> map, bool skipZero = false)
    {
        foreach (var (k, v) in map.OrderBy(kv => kv.Key))
        {
            if (skipZero && v == 0) continue;
            var e = new ProtoWriter();
            e.VarintField(1, k);
            WriteInt32Always(e, 2, v);
            w.LenField(field, e.ToArray());
        }
    }

    /// <summary>map&lt;uint32, Message&gt; entries: the value message is always written, even when empty.</summary>
    public static void WriteMessageMap<T>(ProtoWriter w, int field, IEnumerable<KeyValuePair<uint, T>> map, Func<T, byte[]> encode)
    {
        foreach (var (k, v) in map.OrderBy(kv => kv.Key))
        {
            var e = new ProtoWriter();
            e.VarintField(1, k);
            e.LenField(2, encode(v));
            w.LenField(field, e.ToArray());
        }
    }

    /// <summary>A packed repeated uint32 field of a set (deduplicated, in insertion order); nothing when empty.</summary>
    public static void WritePackedSet(ProtoWriter w, int field, IEnumerable<uint> ids)
        => w.PackedUInt32(field, ids.Distinct().ToList());

    /// <summary>The fields of one message, read into a tag-ordered list of (field, wire, varint, bytes); a tolerant
    /// reader for request bodies. Throws FormatException on malformed bytes.</summary>
    public static List<(int Field, int Wire, ulong Varint, byte[] Bytes)> ReadFields(byte[] body)
    {
        var r = new List<(int, int, ulong, byte[])>();
        var pr = new ProtoReader(body);
        while (pr.ReadTag(out int f, out int wire))
        {
            switch (wire)
            {
                case 0: r.Add((f, 0, pr.Varint(), [])); break;
                case 2: r.Add((f, 2, 0, pr.Bytes())); break;
                case 5: r.Add((f, 5, pr.Fixed32(), [])); break;
                default: pr.Skip(wire); break;
            }
        }
        return r;
    }

    /// <summary>The varint fields of a request body: field -> last value (repeated fields keep the last).</summary>
    public static Dictionary<int, ulong> Varints(byte[] body)
    {
        var d = new Dictionary<int, ulong>();
        foreach (var (f, wire, v, _) in ReadFields(body)) if (wire == 0) d[f] = v;
        return d;
    }

    /// <summary>The varint fields of a request body, or null when it is malformed.</summary>
    public static Dictionary<int, ulong>? TryVarints(byte[] body)
    {
        try { return Varints(body); }
        catch (FormatException) { return null; }
    }
}
