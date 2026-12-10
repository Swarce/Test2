using Cnr.Core.Wire;
using Cnr.Patcher.Steps;
using Cnr.Patcher.Zip;
using Google.Protobuf.Reflection;

namespace Cnr.Tests;

/// <summary>
/// Tests against the player's own copy of the game. They read local files through environment variables
/// and skip when those are not set:
///   CNR_XAPK     the game (.xapk, or a folder with base + split APKs)
///   CNR_FF_LATE  the ff_late fast-follow pack copied from the phone (folder or zip)
///   CNR_PROTOS   a FileDescriptorSet rebuilt from the game by tools/research (build/protos/all.fds)
/// </summary>
public class RealGameTests
{
    private static string Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(v) || !(File.Exists(v) || Directory.Exists(v))) Assert.Skip($"{name} not set");
        return v!;
    }

    [Fact]
    public void Patches_the_real_game_without_touching_anything_else()
    {
        var xapk = Env("CNR_XAPK");
        var pack = Environment.GetEnvironmentVariable("CNR_FF_LATE");
        var o = new PatchOptions { OutDir = Path.Combine(TestData.TempDir(), "deliver"), Sign = false };
        o.Inputs.Add(xapk);
        if (!string.IsNullOrEmpty(pack)) o.FastFollowSource = pack; else o.SkipAssetPacks = true;
        var log = new List<string>();
        var outputs = new ApkPatcher(o, log.Add).Run();

        Assert.Contains(log, l => l.Contains("known build"));
        Assert.Equal(3, log.Count(l => l.StartsWith("router literal #")));
        var work = Path.Combine(TestData.TempDir(), "in");
        var inputs = ApkSet.Resolve([xapk], work);
        using var orig = ZipReader.Open(inputs.Single(i => i.IsBase).Path);
        using var patched = ZipReader.Open(outputs.Single(p => p.Contains("-base")));
        var changed = new HashSet<string> { MetadataPatcher.MetadataPath, ApkPatcher.AppGuidPath, FastFollowMerger.PackConfigPath, PadOff.SettingsPath, Cnr.NavGen.GameAssets.CatalogJson };
        foreach (var e in orig.Entries.Where(e => !ApkSet.IsSignatureFile(e.Name) && !changed.Contains(e.Name)))
        {
            var p = patched.Find(e.Name);
            Assert.NotNull(p);
            Assert.Equal(e.Crc, p.Crc);
            Assert.Equal(e.Method, p.Method);
            Assert.Equal(e.CompressedSize, p.CompressedSize);
        }
        Assert.Empty(PadOff.Problems(patched)); // Play Asset Delivery off together with the nav assets
        Assert.Equal("{\"Entries\":[]}", System.Text.Encoding.UTF8.GetString(patched.ReadAll(patched.Find(FastFollowMerger.PackConfigPath)!)));
        // the generated nav bundle (stored) is the one addition besides the asset pack's bundles
        var navBundle = Assert.Single(patched.Entries, e => e.Name.StartsWith("assets/aa/Android/cnrnav_assets_all_", StringComparison.Ordinal));
        Assert.Equal((ushort)ZipMethod.Stored, navBundle.Method);
        Assert.Contains(log, l => l.StartsWith("nav: 64 maps generated and validated; 62 delivered", StringComparison.Ordinal));
        // the loader's nav-ready marker: stored, bound to that bundle and the patched catalog, all 64 maps ready
        var me = patched.Find(Cnr.NavGen.NavReadyMarker.Path);
        Assert.NotNull(me);
        Assert.Equal((ushort)ZipMethod.Stored, me.Method);
        var marker = Cnr.NavGen.NavReadyMarker.Parse(patched.ReadAll(me));
        Assert.NotNull(marker);
        Assert.Equal(navBundle.Name, marker.BundlePath);
        Assert.Equal(navBundle.UncompressedSize, marker.BundleSize);
        Assert.Equal(patched.Find(Cnr.NavGen.GameAssets.CatalogJson)!.Crc, marker.CatalogCrc);
        Assert.Equal(Enumerable.Range(1, 64), marker.Maps);
        Assert.Equal(string.IsNullOrEmpty(pack) ? 2 : 55, patched.Entries.Count(e => orig.Find(e.Name) is null)); // + nav bundle + nav-ready marker
    }

    [Fact]
    public async Task Server_replies_conform_to_the_games_own_schemas()
    {
        var schema = new Schema(File.ReadAllBytes(Env("CNR_PROTOS")));
        await using var f = new ServerFixture();

        var routerReq = new WireWriter().String(2, "GooglePlay").String(3, "v18.6.0").ToArray();
        schema.Check(routerReq, "riovox.protocol.serverrouter.client.GetServerAddrRequest");
        var router = f.Post("/router/ServerCheck", routerReq);
        schema.Check(router.Body, "riovox.protocol.serverrouter.client.GetServerAddrResponse");

        var login = new WireWriter().String(2, "v").String(7, "d").Enum(8, 2).ToArray();
        schema.Check(login, "riovox.protocol.account.client.LoginReq"); // the test's own request is valid too
        var api = f.Post("/api/account/ReqLogin", ServerFixture.ApiRequest("", "riovox.protocol.account.client.LoginReq", login)).Body;
        schema.Check(api, "riovox.frontend.protocol.client.APIResponse");
        var (type, value) = AnyWire.Unpack(WireMessage.Parse(api).Bytes(2));
        schema.Check(value, type);

        // Every request type in the game must map to a response type that exists in the game's schema.
        var names = f.Server.Api.Names;
        var requests = schema.Messages.Keys.Where(n => n.EndsWith("Request", StringComparison.Ordinal) || n.EndsWith("Req", StringComparison.Ordinal)).ToList();
        var unresolved = requests.Where(r => names.Resolve("", "", r) is not { } resp || !schema.Messages.ContainsKey(resp)).ToList();
        Assert.True(unresolved.Count <= requests.Count / 50, $"{unresolved.Count} of {requests.Count} request types have no response type: {string.Join(", ", unresolved.Take(10))}");
    }

    [Fact]
    public void Profile_screen_replies_conform_to_the_games_own_schemas()
    {
        // Every typed profile / rank / record answer, with a populated history, checked field by field against the
        // game's descriptors (including the Any inside each rank row).
        var schema = new Schema(File.ReadAllBytes(Env("CNR_PROTOS")));
        using var _ = new ServerFixtureScope(out var f);
        var login = new WireWriter().String(2, "v").String(7, "d").Enum(8, 2).ToArray();
        f.Post("/api/account/ReqLogin", ServerFixture.ApiRequest("", "riovox.protocol.account.client.LoginReq", login));
        var acc = f.Server.Accounts.ForApi("")!;
        f.Server.Accounts.Mutate(acc.AccountId, a => { a.Nickname = "Tester"; a.IconId = 3; a.Introduction = "hello"; });
        Cnr.Services.Account.MatchHistory.Record(f.Server.Accounts, acc.AccountId, new Cnr.Services.Kbe.ResultCodec.MatchResult(true, 4, 1)
            { Mode = 8, MapName = "m", Deaths = 1, CreateTime = 5, LastTime = 60, Rating = 1, IsMvp = true });
        ulong id = acc.AvatarId;

        byte[] Basic(string board) => new WireWriter().String(1, board).ToArray();
        var calls = new (string Path, string Req, byte[] Body)[]
        {
            ("ugc/SetUserIcon", "riovox.protocol.ugc.client.SetUserIconRequest", new WireWriter().Varint(1, 4).ToArray()),
            ("ugc/SetGuildIcon", "riovox.protocol.ugc.client.SetGuildIconRequest", new WireWriter().Varint(2, 4).ToArray()),
            ("rank/GetAvailableRank", "riovox.protocol.rank.client.GetAvailableRankRequest", new WireWriter().Bytes(1, Basic("AvatarLevel")).ToArray()),
            ("rank/GetRankRewards", "riovox.protocol.rank.client.GetRankRewardsRequest", new WireWriter().Bytes(1, Basic("AvatarLevel")).ToArray()),
            ("rank/GetRankByIds", "riovox.protocol.rank.client.GetRankByIdsRequest", new WireWriter().Bytes(1, Basic("AvatarLevel")).Varint(2, id).ToArray()),
            ("rank/GetBattleSeasonSoloRank", "riovox.protocol.rank.client.GetBattleSeasonSoloRankRequest", new WireWriter().Varint(1, id).ToArray()),
            ("social/GetAvatarsAllData", "riovox.protocol.social.client.GetAvatarsAllDataRequest", new WireWriter().Varint(1, id).ToArray()),
            ("social/GetAvatarsShareData", "riovox.protocol.social.client.GetAvatarsShareDataRequest", new WireWriter().Varint(1, id).ToArray()),
            ("battle-statistic/GetAvatarsBattleLevel", "riovox.protocol.battle_statistic.client.GetAvatarsBattleLevelRequest", new WireWriter().Varint(1, id).Varint(2, 1).ToArray()),
            ("battle-statistic/GetAvatarsBattleSoloLevel", "riovox.protocol.battle_statistic.client.GetAvatarsBattleSoloLevelRequest", new WireWriter().Varint(1, id).ToArray()),
            ("battle-statistic/GetAvatarLastCompetitionList", "riovox.protocol.battle_statistic.client.GetAvatarLastCompetitionListRequest", new WireWriter().Varint(1, id).Varint(3, 50).ToArray()),
            ("battle-statistic/GetAvatarLastBattleResultList", "riovox.protocol.battle_statistic.client.GetAvatarLastBattleResultListRequest", new WireWriter().Varint(1, id).Varint(3, ulong.MaxValue).Varint(4, 10).ToArray()),
            ("battle-statistic/GetSurvivalInfo", "riovox.protocol.battle_statistic.client.GetSurvivalInfoRequest", new WireWriter().Varint(2, id).ToArray()),
        };
        var rankLists = new[] { "AvatarLevel", "AvatarBattleSeasonLevel", "AvatarBattleSoloSeasonLevel", "AvatarBattleSeasonLevel_1",
                                "AvatarSurvivalSeasonInfo", "BattleMonthlyKills", "BattleMonthlyWins", "AbyssRank" };
        var all = calls.Concat(rankLists.SelectMany(b => new[]
        {
            ("rank/GetRankList", "riovox.protocol.rank.client.GetRankListRequest", new WireWriter().Bytes(1, Basic(b)).Varint(3, 20).ToArray()),
            ("rank/GetSpecificContents", "riovox.protocol.rank.client.GetSpecificContentsRequest", new WireWriter().Bytes(1, Basic(b)).Varint(2, id).ToArray()),
        }));
        int rows = 0;
        foreach (var (path, reqType, body) in all)
        {
            schema.Check(body, reqType);                                      // the test's own request is valid
            var api = f.Post("/api/" + path, ServerFixture.ApiRequest("", reqType, body)).Body;
            schema.Check(api, "riovox.frontend.protocol.client.APIResponse");
            Assert.Equal(1UL, WireMessage.Parse(api).Varint(1));
            var (type, value) = AnyWire.Unpack(WireMessage.Parse(api).Bytes(2));
            schema.Check(value, type, path);
            // Rank rows: the Any inside each RankContent must parse as the type its URL names.
            int rowField = path switch { "rank/GetRankList" => 3, "rank/GetSpecificContents" => 2, _ => 0 };
            if (rowField != 0)
                foreach (var c in WireMessage.Parse(value).Fields.Where(x => x.Number == rowField))
                {
                    var (ct, cv) = AnyWire.Unpack(WireMessage.Parse(c.Bytes!).Bytes(3));
                    schema.Check(cv, ct, path + " row");
                    rows++;
                }
        }
        Assert.True(rows >= 8, $"only {rows} rank rows checked");
    }

    [Fact]
    public void Login_blobs_conform_to_the_games_own_schemas()
    {
        // alias 23's datas (AvatarData, with the ugcItems seed, stored UGC limits and the store CommonRequest families) and extra (LoginExtraData with
        // permanent, daily and weekly flags, a negative value included), checked field by field against the descriptors.
        var schema = new Schema(File.ReadAllBytes(Env("CNR_PROTOS")));
        const ulong now = 1796849698;
        var a = new Cnr.Services.Account.LocalAccount
        {
            DailyFlagsStamp = Cnr.Services.Kbe.LoginExtraDataBuilder.DayStart(now),
            WeeklyFlagsStamp = Cnr.Services.Kbe.LoginExtraDataBuilder.WeekStart(now),
        };
        a.UgcLimits[1] = 10; a.UgcLimits[9] = 300; a.UgcLimits[12] = 2;
        a.SystemArmors.Add(5); a.TexturePkgs.Add(7);
        // Store CommonRequest families (AvatarData 21/23/24/26, EquippedData 7/9).
        a.FlyEffects.Add(69); a.MutationMonsterItems.Add(3); a.CharacterItems.AddRange([75, 76]);
        a.SurvivalStrategyTools[5] = 1; a.SurvivalStrategyTools[9] = 2;
        a.SurvivalGuards.Add(2); a.SurvivalGliders.Add(18); a.SurvivalDiveEffects.Add(4);
        a.FlyEffectId = 69; a.CharacterItemId = 75;
        a.UserFlags.Add(new() { FlagType = 0, Key = 10, Value = 2 });
        a.UserFlags.Add(new() { FlagType = 0, Key = 15, Value = -1 });
        a.UserFlags.Add(new() { FlagType = 1, Key = 11, Value = 3 });
        a.UserFlags.Add(new() { FlagType = 2, Key = 20, Value = 1 });
        schema.Check(Cnr.Services.Kbe.AvatarDataBuilder.Build(a, _ => (1, 1)), "riovox.protocol.common.client.AvatarData");
        var extra = Cnr.Services.Kbe.LoginExtraDataBuilder.Build(a, now);
        Assert.NotEmpty(extra);
        schema.Check(extra, "riovox.protocol.common.client.LoginExtraData");
    }

    [Fact]
    public void Deferred_push_blobs_conform_to_the_games_own_schemas()
    {
        // R-2 alias 42 blob, R-6 alias 79 blob and PhotonBattleResult.scores, R-4 RewardLists (every table day) and
        // AvatarData props 15/16: checked field by field against the descriptors.
        var schema = new Schema(File.ReadAllBytes(Env("CNR_PROTOS")));
        schema.Check(Cnr.Services.Kbe.AvatarProfileCodec.ModeAchievementDataBytes(new(3, 2, 75, 20, 0, 1260, 1, 0)),
            "riovox.protocol.common.client.ModeAchievementData");
        schema.Check(Cnr.Services.Kbe.ServerNotifyCodec.RemoveConfigList("BattleSeason"), "riovox.protocol.common.client.ServerNotifyList");
        foreach (var r in Cnr.Services.Kbe.PlayerLogins.Table)
            schema.Check(Cnr.Services.Kbe.PlayerLogins.RewardList(r), "riovox.protocol.common.client.RewardList");
        var a = new Cnr.Services.Account.LocalAccount { AvatarId = 10_000_001, WeaponGradeStones = 240 };
        a.WeaponGradeCores[4] = 12; a.WeaponGradeCores[5] = 1; a.WeaponEffects.Add(3);
        schema.Check(Cnr.Services.Kbe.AvatarDataBuilder.Build(a, _ => (1, 1)), "riovox.protocol.common.client.AvatarData");
        foreach (var win in new[] { true, false })
            schema.Check(Cnr.Services.Profile.ProfileApiCodec.PhotonBattleResult(a,
                new Cnr.Services.Account.MatchRecord { Id = 1, Mode = 2, IsWin = win, Kills = 5, Deaths = 2, CreateTime = 1_700_000_000 }, 0),
                "riovox.protocol.photon.client.PhotonBattleResult");
    }

    /// <summary>A <see cref="ServerFixture"/> disposed synchronously at the end of a test.</summary>
    private sealed class ServerFixtureScope : IDisposable
    {
        private readonly ServerFixture _f;
        public ServerFixtureScope(out ServerFixture f) { _f = f = new ServerFixture(); }
        public void Dispose() => _f.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Checks protobuf bytes against a descriptor: every field number known, wire types and enum values valid.</summary>
    private sealed class Schema
    {
        public Dictionary<string, DescriptorProto> Messages { get; } = new();
        private readonly Dictionary<string, HashSet<int>> enums = new();

        public Schema(byte[] fds)
        {
            foreach (var file in FileDescriptorSet.Parser.ParseFrom(fds).File)
            {
                var pkg = file.Package.Length > 0 ? file.Package + "." : "";
                foreach (var m in file.MessageType) AddMessage(pkg + m.Name, m);
                foreach (var e in file.EnumType) enums[pkg + e.Name] = e.Value.Select(v => v.Number).ToHashSet();
            }
        }

        private void AddMessage(string name, DescriptorProto m)
        {
            Messages[name] = m;
            foreach (var n in m.NestedType) AddMessage(name + "." + n.Name, n);
            foreach (var e in m.EnumType) enums[name + "." + e.Name] = e.Value.Select(v => v.Number).ToHashSet();
        }

        public void Check(byte[] data, string type, string path = "")
        {
            Assert.True(Messages.TryGetValue(type, out var desc), $"{path}: type {type} is not in the game's schema");
            foreach (var f in WireMessage.Parse(data).Fields)
            {
                var where = $"{path}/{type}.{f.Number}";
                var fd = desc!.Field.FirstOrDefault(x => x.Number == f.Number);
                Assert.True(fd is not null, $"{where}: field number not in the game's schema");
                var t = fd!.Type;
                var ok = f.Type switch
                {
                    Google.Protobuf.WireFormat.WireType.Varint => t is FieldDescriptorProto.Types.Type.Int32 or FieldDescriptorProto.Types.Type.Int64
                        or FieldDescriptorProto.Types.Type.Uint32 or FieldDescriptorProto.Types.Type.Uint64 or FieldDescriptorProto.Types.Type.Sint32
                        or FieldDescriptorProto.Types.Type.Sint64 or FieldDescriptorProto.Types.Type.Bool or FieldDescriptorProto.Types.Type.Enum,
                    Google.Protobuf.WireFormat.WireType.LengthDelimited => t is FieldDescriptorProto.Types.Type.String or FieldDescriptorProto.Types.Type.Bytes
                        or FieldDescriptorProto.Types.Type.Message || fd.Label == FieldDescriptorProto.Types.Label.Repeated,
                    Google.Protobuf.WireFormat.WireType.Fixed32 => t is FieldDescriptorProto.Types.Type.Float or FieldDescriptorProto.Types.Type.Fixed32 or FieldDescriptorProto.Types.Type.Sfixed32,
                    Google.Protobuf.WireFormat.WireType.Fixed64 => t is FieldDescriptorProto.Types.Type.Double or FieldDescriptorProto.Types.Type.Fixed64 or FieldDescriptorProto.Types.Type.Sfixed64,
                    _ => false,
                };
                Assert.True(ok, $"{where}: wire type {f.Type} does not fit {t}");
                if (t == FieldDescriptorProto.Types.Type.Message && f.Type == Google.Protobuf.WireFormat.WireType.LengthDelimited)
                    Check(f.Bytes ?? [], fd.TypeName.TrimStart('.'), where);
                if (t == FieldDescriptorProto.Types.Type.Enum && f.Type == Google.Protobuf.WireFormat.WireType.Varint
                    && enums.TryGetValue(fd.TypeName.TrimStart('.'), out var values))
                    Assert.True(values.Contains((int)f.Varint), $"{where}: enum value {f.Varint} not defined in {fd.TypeName}");
            }
        }
    }
}
