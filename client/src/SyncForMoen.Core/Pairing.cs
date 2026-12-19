using System.Security.Cryptography;
using System.Text;

namespace SyncForMoen.Core;

/// <summary>
/// 配對碼：8 個字（例如 ABCD-EF23），排除容易看錯的 I、O、0、1。
/// 中繼站只拿到從配對碼算出來的 lookupId 和被配對碼加密的診所金鑰，
/// 兩者都要做 20 萬次 PBKDF2 才能從配對碼得到，猜碼非常慢。
/// </summary>
public static class Pairing
{
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int CodeLength = 8;
    internal static int Iterations = 200_000;

    private static readonly byte[] LookupSalt = Encoding.UTF8.GetBytes("syncformoen-lookup-v1");
    private static readonly byte[] WrapAad = Encoding.UTF8.GetBytes("syncformoen-pairing-v1");

    public static string NewCode()
    {
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Format(new string(chars));
    }

    /// <summary>把使用者打的碼整理成標準格式；不合法回 null。小寫、空白、全形都接受。</summary>
    public static string? Normalize(string? input)
    {
        if (input is null) return null;
        var sb = new StringBuilder();
        foreach (var raw in input.Normalize(NormalizationForm.FormKC))
        {
            if (raw is '-' or ' ' or '\t') continue;
            var c = char.ToUpperInvariant(raw);
            if (!Alphabet.Contains(c)) return null;
            sb.Append(c);
        }
        return sb.Length == CodeLength ? Format(sb.ToString()) : null;
    }

    public static string LookupId(string code)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Canonical(code)), LookupSalt, Iterations, HashAlgorithmName.SHA256, 32);
        return Convert.ToHexStringLower(key);
    }

    public static (string Salt, string WrappedKey) WrapClinicKey(string code, byte[] clinicKey)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var kek = Kek(code, salt);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var output = new byte[12 + clinicKey.Length + 16];
        nonce.CopyTo(output, 0);
        using var aes = new AesGcm(kek, 16);
        aes.Encrypt(nonce, clinicKey, output.AsSpan(12, clinicKey.Length), output.AsSpan(12 + clinicKey.Length, 16), WrapAad);
        return (Convert.ToBase64String(salt), Convert.ToBase64String(output));
    }

    /// <exception cref="CryptographicException">配對碼不對或資料被改過。</exception>
    public static byte[] UnwrapClinicKey(string code, string salt, string wrappedKey)
    {
        var kek = Kek(code, Convert.FromBase64String(salt));
        var input = Convert.FromBase64String(wrappedKey);
        if (input.Length != 12 + ClinicCrypto.KeySize + 16) throw new CryptographicException("bad wrapped key");
        var key = new byte[ClinicCrypto.KeySize];
        using var aes = new AesGcm(kek, 16);
        aes.Decrypt(input.AsSpan(0, 12), input.AsSpan(12, key.Length), input.AsSpan(12 + key.Length, 16), key, WrapAad);
        return key;
    }

    private static byte[] Kek(string code, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Canonical(code)), salt, Iterations, HashAlgorithmName.SHA256, 32);

    private static string Canonical(string code) =>
        (Normalize(code) ?? throw new ArgumentException("invalid pairing code", nameof(code))).Replace("-", "");

    private static string Format(string eight) => $"{eight[..4]}-{eight[4..]}";
}
