using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Cnr.Official.Guest;
using Cnr.Official.Platform;
using Cnr.Tests.Workshop.Fakes;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §L.1.1 / §L.1.2 / §6A.4: the managed SHA-256 (FIPS 180-4 vectors), the /dev/urandom source, the random guest
/// identity and its store, and the businessId lookup in candidate files. Synthetic data only: the real Greetings
/// channel is not in the repository (the test assembly installs the hash of a synthetic stand-in).
/// </summary>
public sealed class OfficialPlatformTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cnr-official-test-" + Guid.NewGuid().ToString("N"));

    public OfficialPlatformTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")]
    [InlineData("abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu",
        "cf5b16a778af8380036ce59e7b0492370b249b11e8f07a51afac45037afee9d1")]
    public void Sha256_matches_the_FIPS_180_4_vectors(string input, string hex) =>
        Assert.Equal(hex, Sha256.HexLower(Encoding.ASCII.GetBytes(input)));

    [Fact]
    public void Sha256_matches_the_platform_for_every_length_around_the_block_edges_and_a_million_a()
    {
        var rnd = new Random(7);
        for (int len = 0; len <= 300; len++)
        {
            var b = new byte[len];
            rnd.NextBytes(b);
            Assert.Equal(SHA256.HashData(b), Sha256.Hash(b));
        }
        Assert.Equal("cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0",
            Sha256.HexLower(Encoding.ASCII.GetBytes(new string('a', 1_000_000))));
    }

    [Fact]
    public void UrandomSource_gives_16_varying_bytes_and_fails_on_a_short_device()
    {
        if (!File.Exists(UrandomSource.DevicePath)) Assert.Skip("no /dev/urandom on this system");
        var src = new UrandomSource();
        var a = new byte[16]; var b = new byte[16];
        src.Fill(a); src.Fill(b);
        Assert.NotEqual(a, b);
        var g = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, src);
        Assert.Matches("^[0-9a-f]{32}$", g.Id);

        var shortFile = Path.Combine(_dir, "short");
        File.WriteAllBytes(shortFile, new byte[5]);
        Assert.Throws<IOException>(() => new UrandomSource(shortFile).Fill(new byte[16]));
        Assert.ThrowsAny<IOException>(() => new UrandomSource(Path.Combine(_dir, "missing")).Fill(new byte[16]));
    }

    [Fact]
    public void A_broken_random_source_never_makes_a_guest()
    {
        Assert.Throws<IOException>(() => GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new ConstantRandom()));
        Assert.Throws<ArgumentException>(() => GuestIdentity.Create("0123456789abcdef0123456789abcdef", Today, new CountingRandom()));
    }

    private sealed class ConstantRandom : IRandomSource
    {
        public void Fill(Span<byte> buffer) => buffer.Fill(0);
    }

    [Fact]
    public void The_guest_file_round_trips_holds_no_ToString_secret_and_is_written_atomically()
    {
        var g = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new CountingRandom());
        g.RecordLogin(Today);
        g.MarkKbeLoginCompleted();
        g.Save(_dir);
        Assert.False(File.Exists(GuestIdentity.PathIn(_dir) + ".tmp"));
        var back = GuestIdentity.Load(_dir)!;
        Assert.Equal(g.Id, back.Id);
        Assert.True(back.KbeLoginCompleted);
        Assert.Equal(1, back.LoginsInLast24h(Today.AddHours(1)));
        Assert.Equal(0, back.LoginsInLast24h(Today.AddHours(25)));
        Assert.DoesNotContain(g.Id, g.ToString());
        Assert.Equal(GuestConstants.DefaultDeviceModel, back.DeviceModel);
        // the login history keeps the last 20 times only
        for (int i = 0; i < 30; i++) back.RecordLogin(Today.AddMinutes(i));
        Assert.Equal(GuestConstants.LoginHistory, back.LoginUtc.Count);
    }

    [Fact]
    public void A_guest_file_with_a_bad_id_or_channel_is_refused_not_replaced()
    {
        var g = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new CountingRandom());
        g.Save(_dir);
        var path = GuestIdentity.PathIn(_dir);
        File.WriteAllText(path, File.ReadAllText(path).Replace(g.Id, "NOT-HEX"));
        Assert.Throws<GuestFileInvalid>(() => GuestIdentity.Load(_dir));
        Assert.Contains("NOT-HEX", File.ReadAllText(path));
    }

    [Fact]
    public void The_business_id_is_found_in_the_first_candidate_that_has_it()
    {
        var meta = Path.Combine(_dir, "global-metadata.dat");
        File.WriteAllBytes(meta, Encoding.ASCII.GetBytes("xx" + "0123456789abcdef0123456789abcdef" + "\0" + SyntheticGuest.BusinessId + "abcd\0zz"));
        var apk = Path.Combine(_dir, "base.apk");
        using (var zip = ZipFile.Open(apk, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("assets/bin/Data/Managed/Metadata/global-metadata.dat");
            using var s = e.Open();
            s.Write(Encoding.ASCII.GetBytes("--" + SyntheticGuest.BusinessId + "--"));
        }
        var noise = Path.Combine(_dir, "noise.dat");
        File.WriteAllBytes(noise, new byte[4096]);
        Assert.Equal(SyntheticGuest.BusinessId, BusinessIdSource.FromCandidates([Path.Combine(_dir, "missing"), noise, meta, apk]));
        Assert.Equal(SyntheticGuest.BusinessId, BusinessIdSource.FromCandidates([apk]));
        Assert.Null(BusinessIdSource.FromCandidates([noise, Path.Combine(_dir, "missing")]));
        Assert.True(BusinessIdSource.IsStock(SyntheticGuest.BusinessId));
        Assert.False(BusinessIdSource.IsStock(SyntheticGuest.BusinessId.ToUpperInvariant()));
        Assert.False(BusinessIdSource.IsStock("0123456789abcdef0123456789abcdef"));
    }
}
