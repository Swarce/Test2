using System.Text;
using Cnr.Core.Http;
using Cnr.Services.Patch;

namespace Cnr.Tests;

/// <summary>
/// The IFix patch transport: serve a patch file we actually have, 404 otherwise, and never escape the patch
/// root. It does not author or validate InjectFix bytes — it only moves bytes we placed on disk.
/// </summary>
public sealed class PatchServiceTests
{
    private static HttpRequest Get(string path) =>
        new() { Method = "GET", Path = path, Headers = new() };

    [Theory]
    [InlineData("/storage-proxy/patches/prod/CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes", "CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes")]
    [InlineData("/CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes", "CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes")]
    [InlineData("/x/patches/prod/code_version.txt", "patches/prod/code_version.txt")]
    public void SafeRelative_anchors_on_the_patch_segment(string path, string expected)
    {
        var rel = PatchService.SafeRelative(path);
        Assert.Equal(expected.Replace('/', Path.DirectorySeparatorChar), rel);
    }

    [Theory]
    [InlineData("/CodePatch/../../etc/passwd")]
    [InlineData("/patches/../secret")]
    public void SafeRelative_rejects_traversal(string path) => Assert.Null(PatchService.SafeRelative(path));

    [Fact]
    public void CanHandle_matches_patch_shaped_gets_only()
    {
        Assert.True(PatchService.CanHandle(Get("/a/CodePatch/Android/x.patch.bytes")));
        Assert.True(PatchService.CanHandle(Get("/foo/patches/prod/v.txt")));
        Assert.False(PatchService.CanHandle(Get("/api/account/ReqLogin")));
        Assert.False(PatchService.CanHandle(new HttpRequest { Method = "POST", Path = "/CodePatch/x.patch.bytes", Headers = new() }));
    }

    [Fact]
    public void Serves_a_present_patch_and_404s_an_absent_one()
    {
        var root = Path.Combine(Path.GetTempPath(), "cnr-patch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new PatchService(root);
            const string url = "/storage-proxy/patches/prod/CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes";

            // Absent -> 404 (game keeps shipped code), unchanged from the base server.
            Assert.Equal(404, svc.Handle(Get(url)).Status);

            // Drop the file where the request maps, and it is served verbatim.
            var dst = Path.Combine(root, "CodePatch", "Android", "v18.6.0", "Assembly-CSharp.patch.bytes");
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            var payload = Encoding.ASCII.GetBytes("IFIX-PATCH-BYTES");
            File.WriteAllBytes(dst, payload);

            var ok = svc.Handle(Get(url));
            Assert.Equal(200, ok.Status);
            Assert.Equal(payload, ok.Body);

            // HEAD carries the same body, so Content-Length is the file size; HttpServer drops the body bytes for HEAD.
            var head = svc.Handle(new HttpRequest { Method = "HEAD", Path = url, Headers = new() });
            Assert.Equal(200, head.Status);
            Assert.Equal(payload.Length, head.Body.Length);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
