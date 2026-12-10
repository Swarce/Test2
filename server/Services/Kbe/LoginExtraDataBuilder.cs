using Cnr.Services.Account;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Kbe;

/// <summary>
/// Builds the <c>LoginExtraData</c> protobuf that goes in the 4th argument (BLOB <c>extra</c>) of alias 23
/// onConnectInitSuccessNew(UINT64 avatarId, UINT64 now, BLOB datas, BLOB extra) (avatar_table.txt:128). Only field 5
/// <c>clientRecord</c> is written: the custom user flags the client set through OperateUserFlagsRequest, which it reads
/// back from this store (TryGetCustomFlag / TryGetDailyCustomFlag / TryGetWeeklyCustomFlag) and, on an equal value, stops
/// re-sending. Field numbers are from the client's own descriptors:
/// <c>LoginExtraData{5 clientRecord ClientRecord}</c>, <c>ClientRecord{3 customFlags map&lt;int32,int64&gt;,
/// 4 dailyFlags FlagsWithTime, 5 weeklyFlags FlagsWithTime}</c>, <c>FlagsWithTime{1 timestamp uint64,
/// 2 customFlags map&lt;int32,int64&gt;}</c>. ClientRecord 1 (daily record) and 2 (specialIapPurchased) and every other
/// LoginExtraData field stay absent (the client's defaults, as with today's empty blob).
/// Expected to be read by the client at login; to be confirmed on a device.
/// </summary>
public static class LoginExtraDataBuilder
{
    private const int FClientRecord = 5;     // LoginExtraData.clientRecord
    private const int FCustomFlags = 3;      // ClientRecord.customFlags (permanent, FlagType 0)
    private const int FDailyFlags = 4;       // ClientRecord.dailyFlags (FlagType 1)
    private const int FWeeklyFlags = 5;      // ClientRecord.weeklyFlags (FlagType 2)
    private const int FStamp = 1;            // FlagsWithTime.timestamp
    private const int FStampFlags = 2;       // FlagsWithTime.customFlags

    /// <summary>OperateUserFlagsRequest.FlagType.</summary>
    public const int Permanent = 0, Daily = 1, Weekly = 2;

    /// <summary>The bucket the client files a flagType under (SetUserFlagLocally): 1 daily, 2 weekly, anything else
    /// permanent.</summary>
    public static int NormalizeFlagType(int flagType) => flagType is Daily or Weekly ? flagType : Permanent;

    /// <summary>The client's GetStartServerTime(0) on a non-CN build (IsCNVersion is false): 00:00 UTC of
    /// <paramref name="now"/>'s day, in unix seconds. Unsigned arithmetic, as in the client.</summary>
    public static ulong DayStart(ulong now) => Periods.DayStart(now);

    /// <summary>The client's GetStartWeekTime(0) on a non-CN build: Monday 00:00 UTC of <paramref name="now"/>'s week
    /// (offset 259200 = 3 days, because unix day 0 is a Thursday).</summary>
    public static ulong WeekStart(ulong now) => Periods.WeekStart(now);

    /// <summary>The period stamp the client compares a bucket with: <see cref="DayStart"/> for daily,
    /// <see cref="WeekStart"/> for weekly.</summary>
    public static ulong PeriodStart(int flagType, ulong now) => flagType == Daily ? DayStart(now) : WeekStart(now);

    /// <summary>
    /// The <c>extra</c> blob for this account at <paramref name="now"/> (the same unix seconds sent as alias 23's
    /// <c>now</c>, from which the client derives its own period stamps). Permanent flags always; the daily / weekly
    /// bucket only when it has flags and its stamp is the current period (a stale bucket reads as empty on the client
    /// anyway). Entries ascending by key, both key and value written. Nothing to emit gives an empty array, so the wire
    /// stays byte-identical to the old empty blob.
    /// </summary>
    public static byte[] Build(LocalAccount a, ulong now) => Build(a, LoginContext.Default(now));

    /// <summary>The clientRecord below plus every online feature's LoginExtraData fields
    /// (<see cref="OnlineContributors.LoginExtra"/>, ascending; nothing added for an untouched account).</summary>
    public static byte[] Build(LocalAccount a, LoginContext ctx) => Build(a, ctx, OnlineContributors.LoginExtra);

    /// <summary>As above with explicit contributors. Each writes into its own chunks; one that throws is logged and skipped
    /// (review LOGIN-1), and a failed merge falls back to the clientRecord alone, so the login reply never depends on a
    /// feature.</summary>
    public static byte[] Build(LocalAccount a, LoginContext ctx, IReadOnlyList<ILoginExtraContributor> contributors)
    {
        var extra = new FieldChunks();
        foreach (var c in contributors)
        {
            var own = new FieldChunks();
            if (FeatureGuard.Run($"login LoginExtraData contributor {FeatureGuard.Name(c)}", () => c.Contribute(a, ctx, own)))
                foreach (var (f, r) in own.Items) extra.AddRaw(f, r);
        }
        var record = BuildClientRecord(a, ctx.Now);
        return FeatureGuard.Run("login LoginExtraData merge", () => AvatarDataMerge.MergeFields(record, extra), record);
    }

    /// <summary>LoginExtraData{5 clientRecord} alone.</summary>
    public static byte[] BuildClientRecord(LocalAccount a, ulong now)
    {
        // Last row wins for a duplicate (bucket, key) (only possible from a hand-edited save or a raw flagType row;
        // AvatarProfileHandlers.OperateUserFlags collapses them on its next write to that key).
        var buckets = new SortedDictionary<int, long>[3];
        for (int i = 0; i < 3; i++) buckets[i] = new SortedDictionary<int, long>();
        foreach (var f in a.UserFlags) buckets[NormalizeFlagType(f.FlagType)][f.Key] = f.Value;

        var cr = new ProtoWriter();
        WriteEntries(cr, FCustomFlags, buckets[Permanent]);
        WriteBucket(cr, FDailyFlags, buckets[Daily], a.DailyFlagsStamp, DayStart(now));
        WriteBucket(cr, FWeeklyFlags, buckets[Weekly], a.WeeklyFlagsStamp, WeekStart(now));
        if (cr.Length == 0) return [];

        var w = new ProtoWriter();
        w.LenField(FClientRecord, cr.ToArray());
        return w.ToArray();
    }

    private static void WriteBucket(ProtoWriter cr, int field, SortedDictionary<int, long> flags, ulong stamp, ulong period)
    {
        if (flags.Count == 0 || stamp != period) return;
        var fwt = new ProtoWriter();
        fwt.VarintField(FStamp, stamp);
        WriteEntries(fwt, FStampFlags, flags);
        cr.LenField(field, fwt.ToArray());
    }

    /// <summary>map&lt;int32,int64&gt; entries {1 key, 2 value}; a negative key or value is the 10-byte varint.</summary>
    private static void WriteEntries(ProtoWriter w, int field, SortedDictionary<int, long> flags)
    {
        foreach (var (key, value) in flags)
        {
            var e = new ProtoWriter();
            e.VarintField(1, unchecked((ulong)(long)key));
            e.VarintField(2, unchecked((ulong)value));
            w.LenField(field, e.ToArray());
        }
    }
}
