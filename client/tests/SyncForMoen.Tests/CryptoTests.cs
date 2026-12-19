using System.Security.Cryptography;
using System.Text;
using SyncForMoen.Core;

namespace SyncForMoen.Tests;

public class CryptoTests
{
    private static readonly byte[] Key = ClinicCrypto.NewClinicKey();
    private const string Clinic = "11111111-1111-4111-8111-111111111111";

    [Fact]
    public void RoundTrip()
    {
        var body = ClinicCrypto.Encrypt(Key, Clinic, "appt", Encoding.UTF8.GetBytes("王小明 下週三"));
        Assert.Equal("王小明 下週三", Encoding.UTF8.GetString(ClinicCrypto.Decrypt(Key, Clinic, "appt", body)));
    }

    [Fact]
    public void CiphertextDoesNotContainPlaintext()
    {
        var body = ClinicCrypto.Encrypt(Key, Clinic, "appt", Encoding.UTF8.GetBytes("王小明"));
        Assert.DoesNotContain("王小明", Encoding.UTF8.GetString(Convert.FromBase64String(body)));
    }

    [Fact]
    public void SamePlaintextEncryptsDifferentlyEachTime() =>
        Assert.NotEqual(ClinicCrypto.Encrypt(Key, Clinic, "appt", [1, 2, 3]), ClinicCrypto.Encrypt(Key, Clinic, "appt", [1, 2, 3]));

    [Fact]
    public void WrongKeyClinicOrKindFails()
    {
        var body = ClinicCrypto.Encrypt(Key, Clinic, "appt", [1, 2, 3]);
        Assert.ThrowsAny<CryptographicException>(() => ClinicCrypto.Decrypt(ClinicCrypto.NewClinicKey(), Clinic, "appt", body));
        Assert.ThrowsAny<CryptographicException>(() => ClinicCrypto.Decrypt(Key, "22222222-2222-4222-8222-222222222222", "appt", body));
        Assert.ThrowsAny<CryptographicException>(() => ClinicCrypto.Decrypt(Key, Clinic, "other", body));
    }

    [Fact]
    public void TamperedCiphertextFails()
    {
        var bytes = Convert.FromBase64String(ClinicCrypto.Encrypt(Key, Clinic, "appt", [1, 2, 3]));
        bytes[14] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => ClinicCrypto.Decrypt(Key, Clinic, "appt", Convert.ToBase64String(bytes)));
        Assert.ThrowsAny<CryptographicException>(() => ClinicCrypto.Decrypt(Key, Clinic, "appt", "not base64!"));
        Assert.ThrowsAny<CryptographicException>(() => ClinicCrypto.Decrypt(Key, Clinic, "appt", "AAAA"));
    }
}

public class PairingTests
{
    [Fact]
    public void NewCodeIsEightCharsFromAlphabet()
    {
        for (var i = 0; i < 50; i++)
        {
            var code = Pairing.NewCode();
            Assert.Matches("^[A-HJ-NP-Z2-9]{4}-[A-HJ-NP-Z2-9]{4}$", code);
        }
    }

    [Theory]
    [InlineData("abcd-ef23", "ABCD-EF23")]
    [InlineData("ABCDEF23", "ABCD-EF23")]
    [InlineData(" ab cd ef 23 ", "ABCD-EF23")]
    [InlineData("ＡＢＣＤ－ＥＦ２３", "ABCD-EF23")]
    public void NormalizeAcceptsCommonTyping(string input, string expected) => Assert.Equal(expected, Pairing.Normalize(input));

    [Theory]
    [InlineData("ABCD-EF2")]
    [InlineData("ABCD-EF234")]
    [InlineData("ABCD-EF0O")]
    [InlineData("ABCD-EFI1")]
    [InlineData("")]
    [InlineData(null)]
    public void NormalizeRejectsInvalid(string? input) => Assert.Null(Pairing.Normalize(input));

    [Fact]
    public void LookupIdIsStableAndIgnoresFormatting()
    {
        Assert.Equal(Pairing.LookupId("ABCD-EF23"), Pairing.LookupId("abcdef23"));
        Assert.NotEqual(Pairing.LookupId("ABCD-EF23"), Pairing.LookupId("ABCD-EF24"));
        Assert.Matches("^[0-9a-f]{64}$", Pairing.LookupId("ABCD-EF23"));
    }

    [Fact]
    public void WrapAndUnwrapClinicKey()
    {
        var key = ClinicCrypto.NewClinicKey();
        var (salt, wrapped) = Pairing.WrapClinicKey("ABCD-EF23", key);
        Assert.Equal(key, Pairing.UnwrapClinicKey("abcd ef23", salt, wrapped));
        Assert.ThrowsAny<CryptographicException>(() => Pairing.UnwrapClinicKey("ABCD-EF24", salt, wrapped));
    }
}
