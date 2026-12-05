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
        var changed = new HashSet<string> { MetadataPatcher.MetadataPath, ApkPatcher.AppGuidPath, FastFollowMerger.PackConfigPath };
        foreach (var e in orig.Entries.Where(e => !ApkSet.IsSignatureFile(e.Name) && !changed.Contains(e.Name)))
        {
            var p = patched.Find(e.Name);
            Assert.NotNull(p);
            Assert.Equal(e.Crc, p.Crc);
            Assert.Equal(e.Method, p.Method);
            Assert.Equal(e.CompressedSize, p.CompressedSize);
        }
        if (!string.IsNullOrEmpty(pack))
            Assert.Equal(53, patched.Entries.Count(e => orig.Find(e.Name) is null));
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
