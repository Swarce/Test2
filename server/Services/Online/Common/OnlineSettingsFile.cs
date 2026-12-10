using System.Text.Json;
using System.Text.Json.Serialization;
using Cnr.Core;

namespace Cnr.Services.Online.Common;

[JsonSourceGenerationOptions(WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(OnlineSettings))]
internal sealed partial class OnlineSettingsJson : JsonSerializerContext;

/// <summary>Optional <c>&lt;DataDir&gt;/online.json</c>: overrides of <see cref="OnlineSettings"/> (absent members keep their
/// defaults; an explicit <c>null</c> for a section reads as that section's defaults). A file that cannot be read or
/// parsed is logged and ignored: the fallback applies, but with the live workshop switched off, so a broken edit that
/// meant to turn it off fails closed.</summary>
public static class OnlineSettingsFile
{
    public const string FileName = "online.json";

    public static OnlineSettings LoadOrDefault(string dataDir, OnlineSettings fallback)
    {
        var path = Path.Combine(dataDir, FileName);
        if (!File.Exists(path)) return fallback;
        try
        {
            var s = JsonSerializer.Deserialize(File.ReadAllBytes(path), OnlineSettingsJson.Default.OnlineSettings);
            if (s == null) return fallback;
            s.LiveWorkshop ??= new();
            s.RedemptionCodes ??= new();
            Log.Info("online", $"settings from {path}");
            return s;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("online", $"cannot read {path} ({e.Message}); using the defaults, live workshop off");
            fallback.LiveWorkshop ??= new();
            fallback.LiveWorkshop.Enabled = false;
            return fallback;
        }
    }
}
