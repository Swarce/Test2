using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// The end-of-match answer (<see cref="ResultCodec"/>). The client's result screen reads resp.Rewards without a
/// null check, so field 3 must be present in every answer, including the one for an unreadable request.
/// </summary>
public sealed class ResultCodecTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    // CompetitionResultRequest{ result=1 CompetitionResult{ isWin=4, killedNum=5, assistNum=7 } }
    private static byte[] Request(bool win, uint kills, uint assists)
    {
        var r = new ProtoWriter();
        if (win) r.VarintField(4, 1);
        if (kills != 0) r.VarintField(5, kills);
        if (assists != 0) r.VarintField(7, assists);
        var w = new ProtoWriter();
        w.LenField(1, r.ToArray());
        w.VarintField(2, 1); // isNew
        return w.ToArray();
    }

    [Fact]
    public void Unreadable_request_still_answers_success_with_rating_C_and_empty_rewards()
        => Assert.Equal("080110041a00", Hex(ResultCodec.ResultResponse(null)));

    [Fact]
    public void Malformed_body_parses_to_null()
        => Assert.Null(ResultCodec.ParseRequest(new byte[] { 0x0a, 0x7f, 0x01 }));

    [Fact]
    public void Empty_body_is_a_loss_with_base_rewards()
    {
        var m = ResultCodec.ParseRequest(Array.Empty<byte>());
        Assert.Equal(new ResultCodec.MatchResult(false, 0, 0), m);
        // rating C(4); Coin 100 (64), Exp 50 (32)
        Assert.Equal("080110041a0c0a0408011064" + "0a04080c1032", Hex(ResultCodec.ResultResponse(m)));
    }

    [Fact]
    public void Loss_with_five_kills_is_exact()
    {
        var m = ResultCodec.ParseRequest(Request(false, 5, 0));
        Assert.Equal(new ResultCodec.MatchResult(false, 5, 0), m);
        // rating C; Coin 150 (96 01), Exp 75 (4b)
        Assert.Equal("080110041a0d0a050801109601" + "0a04080c104b", Hex(ResultCodec.ResultResponse(m)));
    }

    [Fact]
    public void Win_gets_rating_S_and_bonus()
    {
        var m = ResultCodec.ParseRequest(Request(true, 3, 2))!.Value;
        Assert.True(m.IsWin);
        Assert.Equal(100u + 30 + 10 + 100, ResultCodec.Coins(m));
        Assert.Equal(50u + 15 + 50, ResultCodec.Exp(m));
        Assert.StartsWith("08011001", Hex(ResultCodec.ResultResponse(m)));
    }

    [Fact]
    public void Rewards_are_capped_and_negative_counts_do_not_overflow()
    {
        var m = ResultCodec.ParseRequest(Request(true, uint.MaxValue, uint.MaxValue))!.Value;
        Assert.Equal(ResultCodec.RewardCap, ResultCodec.Coins(m));
        Assert.Equal(ResultCodec.RewardCap, ResultCodec.Exp(m));
    }

    [Fact]
    public void Retry_gives_the_same_body()
        => Assert.Equal(Hex(ResultCodec.ResultResponse(ResultCodec.ParseRequest(Request(true, 4, 1)))),
                        Hex(ResultCodec.ResultResponse(ResultCodec.ParseRequest(Request(true, 4, 1)))));

    [Fact]
    public void Only_display_types_are_rewarded()
    {
        var body = ResultCodec.ResultResponse(ResultCodec.ParseRequest(Request(true, 9, 9)));
        var pr = new ProtoReader(body);
        var types = new List<ulong>();
        while (pr.ReadTag(out int f, out int w))
        {
            if (f != 3) { pr.Skip(w); continue; }
            var list = new ProtoReader(pr.Bytes());
            while (list.ReadTag(out int lf, out int lw))
            {
                var reward = new ProtoReader(list.Bytes());
                while (reward.ReadTag(out int rf, out int rw))
                    if (rf == 1) types.Add(reward.Varint()); else reward.Skip(rw);
            }
        }
        Assert.Equal(new ulong[] { ResultCodec.PropsCoin, ResultCodec.PropsExp }, types);
    }

    [Fact]
    public void CommonResponse_wraps_type_url_and_value()
    {
        var b = EquipCodec.CommonResponse(7, ResultCodec.ResultResponseType, ResultCodec.ResultResponse(null));
        Assert.StartsWith("0807" + "1001" + "1a", Hex(b));
        Assert.EndsWith("1206080110041a00", Hex(b)); // Any.value = 08 01 10 04 1a 00
        Assert.Contains(Hex(System.Text.Encoding.UTF8.GetBytes("riovox.protocol.kbe.client.CompetitionResultResponse")), Hex(b));
    }

    [Fact]
    public void Equip_success_bytes_are_unchanged_by_the_refactor()
        => Assert.Equal(Hex(EquipCodec.CommonResponse(1, EquipCodec.EquipResponseType, new byte[] { 0x08, 0x01 })),
                        Hex(EquipCodec.CommonResponseSuccess(1, EquipCodec.EquipResponseType)));

    [Fact]
    public void Response_type_urls_name_the_client_messages()
    {
        Assert.Equal("type.googleapis.com/riovox.protocol.kbe.client.CompetitionResultResponse", ResultCodec.ResultResponseType);
        Assert.Equal("type.googleapis.com/riovox.protocol.kbe.client.TryAddWeaponRelationResponse", ResultCodec.WeaponRelationResponseType);
        Assert.Equal("type.googleapis.com/riovox.protocol.kbe.client.TryReceiveBattlePassExtraRewardsResponse", ResultCodec.BattlePassExpResponseType);
    }
}
