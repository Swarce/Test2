using System.Text.Json;
using System.Text.Json.Serialization;
using Cnr.Core;

namespace Cnr.Services.Online.Common;

[JsonSourceGenerationOptions(WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(OnlineSettings))]
internal sealed partial class OnlineSettingsJson : JsonSerializerContext;

/// <summary>Optional <c>&lt;DataDir&gt;/online.json</c>: overrides of <see cref="OnlineSettings"/> (absent members keep their
/// defaults). A file that cannot be read is logged and ignored (the defaults apply).</summary>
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
            Log.Info("online", $"settings from {path}");
            return s;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("online", $"cannot read {path} ({e.Message}); using the defaults");
            return fallback;
        }
    }
}
