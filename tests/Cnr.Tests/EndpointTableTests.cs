using Cnr.Core;
using Cnr.Services;

namespace Cnr.Tests;

/// <summary>
/// The /api endpoint table ("service/method" -> response proto full name) drives the empty-fallback reply type.
/// It is generated from the player's own copy (tools/research `endpoints`) and is loaded from up to three places:
/// an EmbeddedResource shipped inside the server assembly (so the in-APK server, which has no content directory
/// on the device, still has it), then {DataDir}/content/endpoints.json, then {BaseDirectory}/content/endpoints.json.
/// </summary>
public sealed class EndpointTableTests
{
    [Fact]
    public async Task Endpoint_table_file_in_the_data_dir_is_loaded()
    {
        Log.Console = false;
        var dir = TestData.TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "content"));
        // One synthetic entry in the generator's output shape ({Service, Method, Request, Response}).
        File.WriteAllText(Path.Combine(dir, "content", "endpoints.json"),
            """[{"Service":"social","Method":"GetFriendList","Request":"","Response":"riovox.protocol.social.client.GetFriendListResponse"}]""");

        await using var g = new GameServer(new ServerSettings { DataDir = dir });
        Assert.True(g.Api.Names.Count >= 1);
        Assert.Equal("riovox.protocol.social.client.GetFriendListResponse", g.Api.Names.Resolve("social", "GetFriendList", ""));
    }

    [Fact]
    public async Task Embedded_endpoint_table_ships_inside_the_server_assembly()
    {
        // The resource is only embedded when the generated table exists at build time (Cnr.Services.csproj,
        // -p:CnrEndpointsJson=...). A plain checkout has no such artifact (it is derived from the game and never
        // committed), so this test skips there and runs in the real server build.
        using var res = typeof(GameServer).Assembly.GetManifestResourceStream("endpoints.json");
        if (res == null) Assert.Skip("endpoints.json not embedded in this build (no generated table at build time)");

        Log.Console = false;
        await using var g = new GameServer(new ServerSettings { DataDir = TestData.TempDir() }); // no content dir
        // The regenerated table covers every fallback-served V1 endpoint (129 of 130; the 130th, account/ReqLogin,
        // has a typed handler and never needs the table).
        Assert.True(g.Api.Names.Count >= 100, $"embedded table loaded only {g.Api.Names.Count} entries");
        Assert.Equal("riovox.protocol.social.client.GetFriendListResponse", g.Api.Names.Resolve("social", "GetFriendList", ""));
    }
}
