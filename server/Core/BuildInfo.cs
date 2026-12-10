namespace Cnr.Core;

/// <summary>Build identity, shown in every log and on the settings page. <see cref="Build"/> is the milestone build
/// ("Build 01" in docs/STATUS.md); <see cref="Name"/> also carries the embedded sub-build tag that names the delivered
/// APK splits (cnr-&lt;Name&gt;-config...apk), so a device log says which delivery it came from. Bump Name with every
/// delivered build.</summary>
public static class BuildInfo
{
    public const int Build = 1;
    public const string Name = "b01embPOLISH1";
    public const string ClientVersion = "18.6.0";
    public const int ClientVersionCode = 1362;
}
