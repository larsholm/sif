using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace sif.hub;

/// <summary>Tokens, password hashes and pairing proofs.</summary>
internal static class HubSecrets
{
    public const int MinPasswordLength = 10;
    private const int PasswordIterations = 600_000;
    private const int PairingCodeLength = 16;

    // Crockford base32: no I, L, O or U, so a code can be read aloud and typed.
    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256:{PasswordIterations}:{Convert.ToHexStringLower(salt)}:{Convert.ToHexStringLower(hash)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Trim().Split(':');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations) || iterations <= 0)
            return false;

        try
        {
            var expected = Convert.FromHexString(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(parts[2]), iterations, HashAlgorithmName.SHA256, expected.Length);
            return expected.Length > 0 && CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// A one-time code with 80 bits of entropy. It has to withstand offline guessing, because
    /// someone posing as the hub during pairing sees a proof made with it.
    /// </summary>
    public static string NewPairingCode() =>
        string.Join('-', RandomNumberGenerator.GetString(CodeAlphabet, PairingCodeLength).Chunk(4).Select(chunk => new string(chunk)));

    /// <summary>Accepts lower case, missing dashes and the letters that look like digits.</summary>
    public static string NormalizePairingCode(string code) =>
        new(code.ToUpperInvariant()
            .Where(char.IsAsciiLetterOrDigit)
            .Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c })
            .ToArray());

    /// <summary>
    /// Shows the hub that the joining machine knows the code. It covers the certificate that
    /// machine sees, so a machine in between with another certificate cannot pass it on.
    /// </summary>
    public static string JoinProof(string code, string fingerprint, string nonce, string machine) =>
        Prove(code, "join", fingerprint, nonce, machine);

    /// <summary>Shows the joining machine that the token came from the hub that made the code.</summary>
    public static string HubProof(string code, string fingerprint, string nonce, string token) =>
        Prove(code, "hub", fingerprint, nonce, token);

    private static string Prove(string code, params string[] values) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(NormalizePairingCode(code)),
            Encoding.UTF8.GetBytes(string.Join('\n', values.Select(value => value.Replace('\n', ' '))))));
}
