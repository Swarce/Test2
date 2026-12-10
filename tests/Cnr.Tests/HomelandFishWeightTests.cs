using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Homeland;

namespace Cnr.Tests;

/// <summary>
/// The committed fish weight, end to end from synthetic AllHomelandFishAttribute bytes (no game data): the config
/// decoder reads minWeight / maxWeight (fields 8 / 9, fixed32 floats), CommitFish draws a weight inside that range,
/// stores it as the fish record, returns it (HomelandCommitFishResponse 2) and pushes it (OnFishingRecordChanged).
/// A row without a weight range commits weight 0 (the client's catch popup then shows no weight). Expected; to be
/// confirmed on a device.
/// </summary>
public sealed class HomelandFishWeightTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);

    /// <summary>HomelandFishAttribute{1 id, 2 name, 5 quality, 6 minDistance, 7 maxDistance, 8 minWeight, 9 maxWeight,
    /// 10 homelandCoins}; weights omitted when 0 (proto3), like the client table does for its junk rows.</summary>
    private static byte[] FishRowBytes(uint id, string name, float minWeight, float maxWeight, uint coins)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, id);
        w.OptString(2, name);
        w.OptVarint(5, 3);                 // Grade_B
        w.OptVarint(7, 20);                // maxDistance (minDistance 0 omitted)
        w.OptFloat(8, minWeight);
        w.OptFloat(9, maxWeight);
        w.OptVarint(10, coins);
        return w.ToArray();
    }

    /// <summary>AllHomelandFishAttribute{1 map&lt;u32, HomelandFishAttribute&gt;} written to a config directory.</summary>
    private static GameConfig ConfigWith(params (uint Id, string Name, float Min, float Max, uint Coins)[] rows)
    {
        var all = new ProtoWriter();
        foreach (var r in rows)
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, r.Id);
            entry.LenField(2, FishRowBytes(r.Id, r.Name, r.Min, r.Max, r.Coins));
            all.LenField(1, entry.ToArray());
        }
        var dir = TestData.TempDir();
        File.WriteAllBytes(Path.Combine(dir, "AllHomelandFishAttribute.bytes"), all.ToArray());
        return new GameConfig(new DirectoryConfigSource(dir));
    }

    private static string F32(float f) => Hex(BitConverter.GetBytes(f));

    private static CommonReply TryFish(OnlineKit k)
        => k.Common("HomelandTryFishRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); });

    [Fact]
    public void The_decoder_reads_the_weight_floats_of_the_fish_table()
    {
        var cfg = ConfigWith((5, "SynthFish", 4.5f, 7.25f, 8), (2, "SynthJunk", 0, 0, 5));
        var fish = cfg.HomelandFish[5];
        Assert.Equal(4.5f, fish.MinWeight);
        Assert.Equal(7.25f, fish.MaxWeight);
        Assert.Equal(20f, fish.MaxDistance);
        Assert.Equal(8u, fish.SellCoins);
        Assert.Equal(0f, cfg.HomelandFish[2].MinWeight);
        Assert.Equal(0f, cfg.HomelandFish[2].MaxWeight);
    }

    [Fact]
    public void A_committed_weight_lies_in_the_fish_range_and_is_stored_returned_and_pushed()
    {
        var k = new OnlineKit(ConfigWith((5, "SynthFish", 0.25f, 0.75f, 8)));
        float best = 0;
        for (int i = 1; i <= 10; i++)
        {
            Assert.Equal(5ul, CommonCodec.Varints(TryFish(k).Value)[2]);   // the only fish in the table
            var c = k.Common("HomelandCommitFishRequest", w => w.VarintField(1, 5));

            // Returned: HomelandCommitFishResponse{1 true, 2 weight fixed32}.
            Assert.Equal(7, c.Value.Length);
            Assert.StartsWith("080115", Hex(c.Value));
            float weight = BitConverter.ToSingle(c.Value, 3);
            Assert.InRange(weight, 0.25f, 0.75f);
            Assert.Equal(MathF.Round(weight, 2), weight);
            Assert.Contains($"weight {weight}", c.Log);
            best = Math.Max(best, weight);

            // Stored: the record keeps the count and the best weight.
            var rec = k.Acc.Online.Homeland.FishingRecords[5];
            Assert.Equal((uint)i, rec.Count);
            Assert.Equal(best, rec.MaxWeight);
            Assert.Equal((uint)i, k.Acc.Online.Homeland.Fishes[5]);

            // Pushed: OnFishingRecordChanged{1 fishId 5, 2 FishingRecord{1 count, 2 maxWeight}} After the reply.
            string record = "08" + ((byte)i).ToString("x2") + "15" + F32(best);
            string changed = "0805" + "12" + (record.Length / 2).ToString("x2") + record;
            Assert.Equal(changed, Hex(HomelandCodec.RecordChanged(5, rec)));
            var push = Hex(Assert.Single(c.After).Args);
            Assert.Contains(Hex("homeland.client.OnFishingRecordChanged"u8.ToArray()), push);
            Assert.Contains(changed, push);
        }

        // The login HomelandSpace carries the same record (fishingRecords 8 = {5: FishingRecord}).
        string rec10 = "080a" + "15" + F32(best);
        string entry = "0805" + "12" + (rec10.Length / 2).ToString("x2") + rec10;
        Assert.Contains("42" + (entry.Length / 2).ToString("x2") + entry, Hex(HomelandCodec.Space(k.Acc.Online.Homeland, k.Config)));
    }

    [Fact]
    public void A_row_without_a_weight_range_commits_weight_zero_and_says_so()
    {
        var k = new OnlineKit(ConfigWith((2, "SynthJunk", 0, 0, 5)));
        Assert.Equal(2ul, CommonCodec.Varints(TryFish(k).Value)[2]);
        var c = k.Common("HomelandCommitFishRequest", w => w.VarintField(1, 2));
        Assert.Equal("0801", Hex(c.Value));                               // isSuccess, weight 0 omitted
        Assert.Contains("no weight range", c.Log);
        var rec = k.Acc.Online.Homeland.FishingRecords[2];
        Assert.Equal(1u, rec.Count);
        Assert.Equal(0f, rec.MaxWeight);
        Assert.Contains("0802" + "1202" + "0801", Hex(Assert.Single(c.After).Args));
    }

    [Fact]
    public void A_reversed_or_negative_range_is_ordered_and_floored_at_zero()
    {
        var k = new OnlineKit(ConfigWith((6, "SynthOdd", 3.0f, -1.0f, 4)));
        TryFish(k);
        var c = k.Common("HomelandCommitFishRequest", w => w.VarintField(1, 6));
        float weight = c.Value.Length == 7 ? BitConverter.ToSingle(c.Value, 3) : 0;
        Assert.InRange(weight, 0f, 3.0f);
        Assert.Equal(weight, k.Acc.Online.Homeland.FishingRecords[6].MaxWeight);
    }
}
