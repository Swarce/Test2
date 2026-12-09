using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cnr.NavGen.Voxel;

/// <summary>The loaded world size of a map, from its MapInfoStruct (MapInterface::GetMapSize: (SizeX·16+16, 50,
/// SizeZ·16+16), SizeX/SizeZ falling back to Size; World.Initialize keeps ceil(50/16) = 4 sections, so y &lt; 64).</summary>
public readonly record struct WorldSize(int X, int Z)
{
    public const int Height = 64;
}

/// <summary>Map descriptions (map.zip &lt;id&gt;/Info/description): IV(16) | salt(16) | AES-256-CBC ciphertext, PKCS7.
/// Key = SHA256 applied 1000 times to password‖salt (PasswordDeriveBytes, EncryptUtils::Decrypto). Plaintext =
/// 8-byte header + JSON MapInfoStruct.
/// <para>The password is a string literal of the game. It is never stored in this repository: <see cref="FindPassword"/>
/// recovers it at run time from the player's own global-metadata.dat by trying its short string literals against one
/// description (the right one yields valid padding and JSON).</para></summary>
public static class Description
{
    public static byte[] DeriveKey(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt)
    {
        var buf = new byte[password.Length + salt.Length];
        password.CopyTo(buf);
        salt.CopyTo(buf.AsSpan(password.Length));
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(buf, h);
        for (var i = 0; i < 999; i++) SHA256.HashData(h, h);
        return h.ToArray();
    }

    private static bool ValidPadding(ReadOnlySpan<byte> pt)
    {
        if (pt.Length == 0) return false;
        var n = pt[^1];
        if (n < 1 || n > 16 || n > pt.Length) return false;
        foreach (var b in pt[^n..]) if (b != n) return false;
        return true;
    }

    /// <summary>The MapInfoStruct JSON, or null when the password is wrong.</summary>
    public static JsonDocument? Decrypt(byte[] blob, ReadOnlySpan<byte> password)
    {
        if (blob.Length < 48 || (blob.Length - 32) % 16 != 0) return null;
        var iv = blob.AsSpan(0, 16);
        var salt = blob.AsSpan(16, 16);
        var ct = blob.AsSpan(32);
        var key = DeriveKey(password, salt);
        using var aes = Aes.Create();
        aes.Key = key;
        // cheap check first: the last block alone tells whether the padding is valid
        var prev = ct.Length >= 32 ? ct.Slice(ct.Length - 32, 16) : iv;
        var last = aes.DecryptCbc(ct[^16..], prev, PaddingMode.None);
        if (!ValidPadding(last)) return null;
        var pt = aes.DecryptCbc(ct, iv, PaddingMode.None);
        if (!ValidPadding(pt)) return null;
        var bodyLength = pt.Length - 8 - pt[^1];
        if (bodyLength <= 0) return null;
        var body = pt.AsSpan(8, bodyLength);
        try
        {
            var doc = JsonDocument.Parse(body.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { doc.Dispose(); return null; }
            return doc;
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>String literals of an IL2CPP global-metadata.dat (v24+ header: literal table at 8, data at 16).</summary>
    public static IEnumerable<byte[]> StringLiterals(byte[] metadata)
    {
        if (metadata.Length < 24 || BinaryPrimitives.ReadUInt32LittleEndian(metadata) != 0xFAB11BAF) throw new InvalidDataException("not an IL2CPP metadata file");
        var litOff = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(8));
        var litSize = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(12));
        var dataOff = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(16));
        if (litOff < 0 || litSize < 0 || (long)litOff + litSize > metadata.Length) throw new InvalidDataException("metadata literal table out of range");
        for (var i = 0; i < litSize / 8; i++)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(litOff + 8 * i));
            var idx = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(litOff + 8 * i + 4));
            if (len < 0 || idx < 0 || (long)dataOff + idx + len > metadata.Length) continue;
            yield return metadata.AsSpan(dataOff + idx, len).ToArray();
        }
    }

    private static bool Candidate(byte[] s) => s.Length is >= 6 and <= 32 && s.All(b => b is >= 0x21 and <= 0x7e);

    /// <summary>Recovers the description password from the metadata literals (first literal, in table order, that
    /// decrypts <paramref name="sampleDescription"/>). Throws when none does.</summary>
    public static byte[] FindPassword(byte[] metadata, byte[] sampleDescription)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<byte[]>();
        foreach (var lit in StringLiterals(metadata))
            if (Candidate(lit) && seen.Add(Encoding.ASCII.GetString(lit))) candidates.Add(lit);
        const int chunk = 1024;
        for (var start = 0; start < candidates.Count; start += chunk)
        {
            var end = Math.Min(candidates.Count, start + chunk);
            var hit = int.MaxValue;
            Parallel.For(start, end, i =>
            {
                using var doc = Decrypt(sampleDescription, candidates[i]);
                if (doc is null) return;
                lock (candidates) hit = Math.Min(hit, i);
            });
            if (hit != int.MaxValue) return candidates[hit];
        }
        throw new InvalidDataException("the map description password was not found among the game's string literals");
    }

    /// <summary>World size from a decrypted MapInfoStruct.</summary>
    public static WorldSize WorldSizeOf(JsonElement info)
    {
        static int Get(JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out var v)) return 0;
            return v.ValueKind switch
            {
                JsonValueKind.Number => v.TryGetInt32(out var i) ? i : (int)v.GetDouble(),
                JsonValueKind.String => int.TryParse(v.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : 0,
                _ => 0,
            };
        }
        var size = Get(info, "Size");
        var sx = Get(info, "SizeX");
        var sz = Get(info, "SizeZ");
        if (sx == 0) sx = size;
        if (sz == 0) sz = size;
        if (sx <= 0 || sz <= 0) throw new InvalidDataException("map description has no Size/SizeX/SizeZ");
        return new WorldSize(sx * 16 + 16, sz * 16 + 16);
    }

    public static string? Name(JsonElement info) =>
        info.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
}
