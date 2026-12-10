using System.Text;
using System.Text.Json;
using Cnr.Patcher.Zip;

namespace Cnr.Patcher.Steps;

/// <summary>
/// Turns the game's Play-Asset-Delivery runtime off in the patched base (research/05 "PAD off"). Two data files decide
/// whether it runs: <c>assets/CustomAssetPacksData.json</c> (the bundle→pack map) and the
/// <c>PlayAssetDeliveryInitialization</c> entry of <c>m_ExtraInitializationData</c> in <c>assets/aa/settings.json</c>
/// (mounts the Addressables transform that redirects pack bundles). With both on, every ff_late bundle that the
/// sideloaded app cannot get from Play resolves to <c>files/pad_pack_not_ready/...</c> and never loads, even when the
/// bundle is inside the APK (device log 10_12-07-56: firing range, workshop and custom mode hang at loading). The working
/// base empties both (<c>{"Entries":[]}</c> and <c>[]</c>), so every ff_late bundle takes its plain Addressables location
/// <c>{RuntimePath}/Android/&lt;name&gt;.bundle</c> inside the APK like the other bundles. Expected; to be confirmed on a
/// device. Only these two values change: every other byte of both files is kept.
/// </summary>
public static class PadOff
{
    public const string SettingsPath = "assets/aa/settings.json";
    public const string ExtraInitProperty = "m_ExtraInitializationData";
    /// <summary>Names the PAD runtime in an extra-init entry (<c>m_Id</c> and the class
    /// <c>AddressablesPlayAssetDelivery.PlayAssetDeliveryInitialization</c>); not found anywhere in a PAD-off settings.json.</summary>
    public const string PadMarker = "PlayAssetDelivery";
    public static ReadOnlySpan<byte> EmptyPackConfig => "{\"Entries\":[]}"u8;

    /// <summary>settings.json with every PAD entry removed from <c>m_ExtraInitializationData</c>; the other entries and
    /// every other byte are kept. <paramref name="removed"/> is 0 (and the input is returned) when PAD is already off.</summary>
    public static byte[] StripSettings(byte[] json, out int removed)
    {
        removed = 0;
        (int Start, int End, List<(int Start, int End)> Items)? array;
        try { array = FindExtraInit(json); }
        catch (JsonException e) { throw new AssetPackException($"{SettingsPath} is not in the expected format ({e.Message})"); }
        if (array is not { } a)
        {
            if (ContainsMarker(json)) throw new AssetPackException($"{SettingsPath} names {PadMarker} outside {ExtraInitProperty}; refusing to guess");
            return json;
        }
        var kept = a.Items.Where(i => !ContainsMarker(json.AsSpan(i.Start, i.End - i.Start))).ToList();
        removed = a.Items.Count - kept.Count;
        if (removed == 0)
        {
            if (ContainsMarker(json)) throw new AssetPackException($"{SettingsPath} names {PadMarker} outside {ExtraInitProperty}; refusing to guess");
            return json;
        }
        using var ms = new MemoryStream(json.Length);
        ms.Write(json, 0, a.Start);
        ms.WriteByte((byte)'[');
        for (var k = 0; k < kept.Count; k++)
        {
            if (k > 0) ms.WriteByte((byte)',');
            ms.Write(json, kept[k].Start, kept[k].End - kept[k].Start);
        }
        ms.WriteByte((byte)']');
        ms.Write(json, a.End, json.Length - a.End);
        var result = ms.ToArray();
        if (ContainsMarker(result)) throw new AssetPackException($"{SettingsPath} still names {PadMarker} after removing its init entry; refusing to guess");
        return result;
    }

    /// <summary>Why PAD would still be on in this APK (empty: off). Used by the verify step on every patched base.</summary>
    public static List<string> Problems(ZipReader apk)
    {
        var problems = new List<string>();
        if (apk.Find(FastFollowMerger.PackConfigPath) is { } pc)
        {
            var packs = FastFollowMerger.ReadConfig(apk.ReadAll(pc));
            if (packs.Count > 0)
                problems.Add($"{FastFollowMerger.PackConfigPath} lists pack(s) {string.Join(", ", packs.Select(p => $"{p.PackName} ({p.Bundles.Count} bundles)"))}");
        }
        if (apk.Find(SettingsPath) is { } se && ContainsMarker(apk.ReadAll(se)))
            problems.Add($"{SettingsPath} still has the {PadMarker} initialization in {ExtraInitProperty}");
        return problems;
    }

    private static bool ContainsMarker(ReadOnlySpan<byte> s) => s.IndexOf(Encoding.ASCII.GetBytes(PadMarker)) >= 0;

    /// <summary>Byte span of the top-level <c>m_ExtraInitializationData</c> array and of each of its elements.</summary>
    private static (int Start, int End, List<(int Start, int End)> Items)? FindExtraInit(byte[] json)
    {
        var r = new Utf8JsonReader(json);
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new AssetPackException($"{SettingsPath} is not a JSON object");
        (int, int, List<(int, int)>)? found = null;
        while (r.Read() && !(r.TokenType == JsonTokenType.EndObject && r.CurrentDepth == 0))
        {
            if (r.TokenType != JsonTokenType.PropertyName) continue;
            var match = r.ValueTextEquals(ExtraInitProperty);
            r.Read();
            if (!match) { r.Skip(); continue; }
            if (found is not null) throw new AssetPackException($"{SettingsPath} has {ExtraInitProperty} twice");
            if (r.TokenType != JsonTokenType.StartArray) throw new AssetPackException($"{SettingsPath}: {ExtraInitProperty} is not an array");
            var start = (int)r.TokenStartIndex;
            var items = new List<(int, int)>();
            while (r.Read() && r.TokenType != JsonTokenType.EndArray)
            {
                var s = (int)r.TokenStartIndex;
                r.Skip();
                items.Add((s, (int)r.BytesConsumed));
            }
            found = (start, (int)r.BytesConsumed, items);
        }
        return found;
    }
}
