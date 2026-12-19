using System.Security.Cryptography;
using System.Text;

namespace SyncForMoen.Core;

/// <summary>
/// 診所金鑰（32 位元組）加解密通知內容。用 AES-256-GCM，
/// 輸出 base64(nonce 12 | 密文 | tag 16)。附加資料綁定診所與種類，
/// 換到別間診所或別的種類都解不開。
/// </summary>
public static class ClinicCrypto
{
    public const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static byte[] NewClinicKey() => RandomNumberGenerator.GetBytes(KeySize);

    public static string Encrypt(byte[] key, string clinicId, string kind, byte[] plaintext)
    {
        CheckKey(key);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        nonce.CopyTo(output, 0);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext,
            output.AsSpan(NonceSize, plaintext.Length),
            output.AsSpan(NonceSize + plaintext.Length, TagSize),
            Aad(clinicId, kind));
        return Convert.ToBase64String(output);
    }

    /// <exception cref="CryptographicException">金鑰不對、內容被改過或格式錯誤。</exception>
    public static byte[] Decrypt(byte[] key, string clinicId, string kind, string body)
    {
        CheckKey(key);
        byte[] input;
        try { input = Convert.FromBase64String(body); }
        catch (FormatException e) { throw new CryptographicException("bad base64", e); }
        if (input.Length < NonceSize + TagSize) throw new CryptographicException("too short");
        var plainLength = input.Length - NonceSize - TagSize;
        var plaintext = new byte[plainLength];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(input.AsSpan(0, NonceSize),
            input.AsSpan(NonceSize, plainLength),
            input.AsSpan(NonceSize + plainLength, TagSize),
            plaintext, Aad(clinicId, kind));
        return plaintext;
    }

    private static byte[] Aad(string clinicId, string kind) => Encoding.UTF8.GetBytes($"syncformoen-v1|{clinicId}|{kind}");

    private static void CheckKey(byte[] key)
    {
        if (key is not { Length: KeySize }) throw new ArgumentException("clinic key must be 32 bytes", nameof(key));
    }
}
