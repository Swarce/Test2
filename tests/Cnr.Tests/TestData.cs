using System.Buffers.Binary;
using System.Text;
using Cnr.Patcher.Zip;

namespace Cnr.Tests;

/// <summary>Synthetic stand-ins for game files. No real game data is used in these tests.</summary>
public static class TestData
{
    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "cnr-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>Builds a minimal IL2CPP metadata file (v31 header layout) holding the given string literals.</summary>
    public static byte[] Metadata(IReadOnlyList<string> literals, int version = 31, IReadOnlyList<(int Index, int Length)>? rawEntries = null)
    {
        var data = new MemoryStream();
        var entries = new List<(uint Len, int Index)>();
        foreach (var s in literals)
        {
            var b = Encoding.UTF8.GetBytes(s);
            entries.Add(((uint)b.Length, (int)data.Length));
            data.Write(b);
        }
        if (rawEntries is not null) entries.AddRange(rawEntries.Select(e => ((uint)e.Length, e.Index)));
        const int headerSize = 256;
        var tableOffset = headerSize;
        var tableSize = entries.Count * 8;
        var dataOffset = tableOffset + tableSize;
        var file = new byte[dataOffset + data.Length + 32];
        BinaryPrimitives.WriteUInt32LittleEndian(file, 0xFAB11BAF);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), version);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8), tableOffset);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12), tableSize);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), dataOffset);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(20), (int)data.Length);
        for (var i = 0; i < entries.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(tableOffset + i * 8), entries[i].Len);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(tableOffset + i * 8 + 4), entries[i].Index);
        }
        data.ToArray().CopyTo(file, dataOffset);
        return file;
    }

    public static byte[] Bundle(string tag) => [.. "UnityFS\0"u8.ToArray(), .. new byte[24], .. Encoding.UTF8.GetBytes(tag)];

    public static void WriteZip(string path, IEnumerable<(string Name, byte[] Data, ZipMethod Method)> entries)
    {
        using var w = new ZipWriter(File.Create(path));
        foreach (var (name, data, method) in entries) w.Add(name, data, method);
        w.Finish();
    }

    /// <summary>AvatarData field 8 (ugcItems) as every login seeds it for a fresh account: {1,2,3,7,9,12} each with
    /// limit 0 (`12 00` value), ascending (vector R1a; cross-parsed against the client's descriptors).</summary>
    /// <summary>AvatarData.props (field 3) of a migrated account that never earned anything: only the starting coupon
    /// balance (AvatarPropsData 34 = 1,000,000) and the daily rebuild-modifier top-up (35: WeaponType 1..18 -> 99), the fields
    /// the online wave adds to every login.</summary>
    public const string MigratedPropsInner = "9002c0843d9a0204080110639a0204080210639a0204080310639a0204080410639a0204080510639a0204080610639a0204080710639a0204080810639a0204080910639a0204080a10639a0204080b10639a0204080c10639a0204080d10639a0204080e10639a0204080f10639a0204081010639a0204081110639a020408121063";
    /// <summary>EquippedData 18 armorPlanInUse = 1 and 19 armors = two empty plans: written at every login (step 2).</summary>
    public const string ArmorPlans = "9001019a01009a0100";
    public const string MigratedProps = "1a83019002c0843d9a0204080110639a0204080210639a0204080310639a0204080410639a0204080510639a0204080610639a0204080710639a0204080810639a0204080910639a0204080a10639a0204080b10639a0204080c10639a0204080d10639a0204080e10639a0204080f10639a0204081010639a0204081110639a020408121063";
    /// <summary>
    /// LoginExtraData fields added to every login of a migrated account while the events are on, for an account that
    /// never touched an event: 16 gameBattleCounter{1 id = the window start} and 26 levelSpeedUpRecords (keys 1..4; key 1
    /// = the daily-login counter stamped with the login day) of step 4, and the step-3 field 24 rechargeEventRecord{1
    /// "Recharge26"} (18 specialBossStorage and 22 lightEventRecord are never sent: the Halloween events are removed).
    /// Literal bytes, only the varints are computed. <paramref name="epoch"/> is the account's FeatureEpoch (default: the
    /// week of <paramref name="now"/>), <paramref name="loginDays"/> the days counted for level speed-up key 1.
    /// </summary>
    public static string EventsExtra(ulong now, ulong epoch = 0, uint loginDays = 1)
    {
        ulong dayStart = now / 86400 * 86400;
        string day = Varint(dayStart);
        if (epoch == 0) epoch = (now + 259_200) / 604_800 * 604_800 - 259_200;
        string counter = "08" + Varint(epoch);
        const string recharge = "0a0a5265636861726765323" + "6";                         // 1: "Recharge26"
        string login = "08" + day + "10" + Varint(loginDays);
        string elite = "d201" + Varint((ulong)(4 + login.Length / 2)) + "0801" + "12" + Varint((ulong)login.Length / 2) + login
                     + "d2010408021200" + "d2010408031200" + "d2010408041200";
        return "8201" + Varint((ulong)counter.Length / 2) + counter
             + "c201" + Varint((ulong)recharge.Length / 2) + recharge + elite;
    }

    /// <summary>AvatarData 4 records[32] = 1 (the growth fund, step 4): added at every login of a migrated account while
    /// the premium pass is on.</summary>
    public const string GrowthFundRecord = "220408201001";
    /// <summary>The AvatarData fields 3 and 4 of a migrated account that never earned anything.</summary>
    public const string MigratedHead = MigratedProps + GrowthFundRecord;

    /// <summary>A protobuf varint as lowercase hex.</summary>
    public static string Varint(ulong v)
    {
        var sb = new System.Text.StringBuilder();
        while (v >= 0x80) { sb.Append(((byte)(v | 0x80)).ToString("x2")); v >>= 7; }
        sb.Append(((byte)v).ToString("x2"));
        return sb.ToString();
    }

    /// <summary>AvatarData field 10 (systemArmors) entry of an untouched armor: {1 id, 2 SystemArmorExtraData with the
    /// armor's initial attributes} (Online/Equip/ArmorReforge; its own tests pin the attribute draw).</summary>
    public static string SystemArmorEntry(ulong avatarId, uint armorId)
    {
        var e = new Cnr.Services.Kbe.ProtoWriter();
        e.VarintField(1, armorId);
        e.LenField(2, Cnr.Services.Online.Equip.ArmorReforge.ExtraData(Cnr.Services.Online.Equip.ArmorReforge.Initial(avatarId, armorId)));
        var w = new Cnr.Services.Kbe.ProtoWriter();
        w.LenField(10, e.ToArray());
        return Convert.ToHexString(w.ToArray()).ToLowerInvariant();
    }

    public const string UgcSeed = "4204080112004204080212004204080312004204080712004204080912004204080c1200";

    public const string GameMetadataPath = "assets/bin/Data/Managed/Metadata/global-metadata.dat";

    /// <summary>A synthetic Addressables settings.json with the Play-Asset-Delivery init entry on (shape only).</summary>
    public const string FakeSettingsJson =
        "{\"m_buildTarget\":\"Android\",\"m_LogResourceManagerExceptions\":true,\"m_ExtraInitializationData\":[{\"m_Id\":\"PlayAssetDeliveryInitialization\"," +
        "\"m_ObjectType\":{\"m_AssemblyName\":\"Example.Runtime\",\"m_ClassName\":\"AddressablesPlayAssetDelivery.PlayAssetDeliveryInitialization\"}," +
        "\"m_Data\":\"{\\\"m_LogWarnings\\\":true}\"}],\"m_DisableCatalogUpdateOnStart\":false,\"m_AddressablesVersion\":\"0.0.0\"}";

    /// <summary>A fake base APK and arm64 split shaped like the real game's.</summary>
    public static (string Base, string Split) FakeGame(string dir, IReadOnlyList<string> bundles)
    {
        var meta = Metadata(["hello", .. Cnr.Patcher.Steps.MetadataPatcher.RouterUrls, "world"]);
        var config = "{\"Entries\":[{\"AssetPackName\":\"ff_late\",\"DeliveryType\":2,\"AssetBundles\":[" +
                     string.Join(',', bundles.Select(b => $"\"{b}\"")) + "]}]}";
        var basePath = Path.Combine(dir, "base.apk");
        WriteZip(basePath,
        [
            ("AndroidManifest.xml", "fake-binary-xml"u8.ToArray(), ZipMethod.Deflated),
            ("resources.arsc", new byte[123], ZipMethod.Stored),
            (GameMetadataPath, meta, ZipMethod.Deflated),
            ("assets/bin/Data/unity_app_guid", "9fff7175-2448-48ad-a792-ca795649478e"u8.ToArray(), ZipMethod.Stored),
            ("assets/CustomAssetPacksData.json", Encoding.UTF8.GetBytes(config), ZipMethod.Stored),
            ("assets/aa/settings.json", Encoding.UTF8.GetBytes(FakeSettingsJson), ZipMethod.Deflated),
            ("assets/aa/Android/in_apk_assets_all_0.bundle", Bundle("in-apk"), ZipMethod.Stored),
            ("classes.dex", new byte[999], ZipMethod.Deflated),
            ("META-INF/BNDLTOOL.SF", "sf"u8.ToArray(), ZipMethod.Deflated),
            ("META-INF/BNDLTOOL.RSA", "rsa"u8.ToArray(), ZipMethod.Deflated),
            ("META-INF/MANIFEST.MF", "mf"u8.ToArray(), ZipMethod.Deflated),
            ("META-INF/androidx.core_core.version", "1.0"u8.ToArray(), ZipMethod.Stored),
            ("stamp-cert-sha256", new byte[32], ZipMethod.Stored),
        ]);
        var splitPath = Path.Combine(dir, "split_config.arm64_v8a.apk");
        WriteZip(splitPath,
        [
            ("AndroidManifest.xml", "fake-split-xml"u8.ToArray(), ZipMethod.Deflated),
            ("lib/arm64-v8a/libil2cpp.so", new byte[5000], ZipMethod.Deflated),
            ("lib/arm64-v8a/libstored.so", new byte[7000], ZipMethod.Stored),
            ("META-INF/BNDLTOOL.SF", "sf"u8.ToArray(), ZipMethod.Deflated),
        ]);
        return (basePath, splitPath);
    }
}
