using System.Security.Cryptography;
using Cnr.Official.Platform;

namespace Cnr.WorkshopArchive.Net;

/// <summary>The PC tool's random source for the guest id: the operating system's CSPRNG. (The shared library itself
/// never touches System.Security.Cryptography; on the phone it reads /dev/urandom.)</summary>
public sealed class CsprngRandomSource : IRandomSource
{
    public void Fill(Span<byte> buffer) => RandomNumberGenerator.Fill(buffer);
}
