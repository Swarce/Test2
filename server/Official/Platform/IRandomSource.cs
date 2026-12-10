namespace Cnr.Official.Platform;

/// <summary>
/// Where random bytes come from (design §L.1.1). The library never touches System.Security.Cryptography: inside the
/// game process the OpenSSL shim aborts (V, docs/design/embedded-server.md "Device run 1"). The phone uses
/// <see cref="UrandomSource"/>; tests pass a fixed one. (The PC tool has no login and draws no guest id.)
/// </summary>
public interface IRandomSource
{
    /// <summary>Fill <paramref name="buffer"/> with cryptographically strong random bytes, or throw.</summary>
    void Fill(Span<byte> buffer);
}

/// <summary>
/// Random bytes from <c>/dev/urandom</c> read with a plain <see cref="FileStream"/> (no crypto library; works in a
/// NativeAOT linux-bionic process). Throws <see cref="IOException"/> on a short read; a missing device throws too, so
/// a guest id is never made from weak randomness.
/// </summary>
public sealed class UrandomSource : IRandomSource
{
    public const string DevicePath = "/dev/urandom";
    private readonly string _path;

    public UrandomSource() : this(DevicePath) { }

    /// <summary>Tests only: another file in place of the device.</summary>
    internal UrandomSource(string path) { _path = path; }

    public void Fill(Span<byte> buffer)
    {
        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
        int done = 0;
        while (done < buffer.Length)
        {
            int n = fs.Read(buffer[done..]);
            if (n <= 0) throw new IOException($"{_path} gave {done} of {buffer.Length} random bytes");
            done += n;
        }
    }
}
