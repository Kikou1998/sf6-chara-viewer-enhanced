using System.Numerics;
using System.Text.Json;

namespace SF6Viewer.Formats.Pak;

/// <summary>
/// RSA-style parameters that decrypt the 128-byte entry-table key in paks with feature flag 0x8.
/// They are NOT in this repo. Put them in pak_keys.json, using the public values from
/// Ekey/REE.PAK.Tool (PakCipher). Format: { "modulus": "hex, little-endian", "exponent": "hex, little-endian" }.
/// </summary>
public sealed record PakKeys(byte[] Modulus, byte[] Exponent)
{
    public static PakKeys? TryLoad(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;
        return new PakKeys(
            Convert.FromHexString(root.GetProperty("modulus").GetString()!),
            Convert.FromHexString(root.GetProperty("exponent").GetString()!));
    }

    /// <summary>Port of the REE.PAK.Tool algorithm. Check it against the reference before you rely on it.</summary>
    internal void DecryptTable(Span<byte> table, ReadOnlySpan<byte> encryptedKey)
    {
        var enc = new BigInteger(encryptedKey, isUnsigned: true, isBigEndian: false);
        var mod = new BigInteger(Modulus, isUnsigned: true, isBigEndian: false);
        var exp = new BigInteger(Exponent, isUnsigned: true, isBigEndian: false);
        var keyBytes = BigInteger.ModPow(enc, exp, mod).ToByteArray(isUnsigned: true, isBigEndian: false);
        if (keyBytes.Length < 32) Array.Resize(ref keyBytes, 32);

        for (int i = 0; i < table.Length; i++)
            table[i] ^= (byte)(i + keyBytes[i % 32] * keyBytes[i % 29]);
    }
}
