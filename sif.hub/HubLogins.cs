using System.Net;
using System.Net.Sockets;

namespace sif.hub;

/// <summary>Browser logins: checks the password, slows down guessing, and remembers who is logged in.</summary>
internal sealed class HubLogins(string dataDirectory, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private const int FreeAttempts = 5;
    private static readonly TimeSpan MaxLockout = TimeSpan.FromMinutes(5);

    private readonly string _path = Path.Combine(dataDirectory, "logins.json");
    private readonly List<Login> _logins = HubFiles.TryReadJson<List<Login>>(Path.Combine(dataDirectory, "logins.json")) ?? [];
    private readonly Dictionary<string, (int Failures, DateTimeOffset BlockedUntil)> _attempts = [];
    private readonly SemaphoreSlim _hashing = new(2);
    private readonly Lock _lock = new();

    /// <summary>The new login's token, or how long to wait before trying again, or neither for a wrong password.</summary>
    public async Task<(string? Token, TimeSpan? RetryAfter)> LogInAsync(string password, IPAddress? address, CancellationToken cancellationToken)
    {
        var client = ClientKey(address);

        // Hashing is slow on purpose, so only a few run at a time. The attempt is counted
        // before it, or many guesses sent at once would all pass the check.
        await _hashing.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                var now = time.GetUtcNow();
                var (failures, blockedUntil) = _attempts.GetValueOrDefault(client);
                if (blockedUntil > now)
                    return (null, blockedUntil - now);

                failures++;
                var lockout = failures < FreeAttempts
                    ? TimeSpan.Zero
                    : TimeSpan.FromSeconds(Math.Min(MaxLockout.TotalSeconds, 5 * Math.Pow(2, Math.Min(failures - FreeAttempts, 10))));
                _attempts[client] = (failures, now + lockout);
            }

            var stored = ReadPassword();
            if (stored is null || password.Length > 1000 || !HubSecrets.VerifyPassword(password, stored))
                return (null, null);

            var token = HubSecrets.NewToken();
            lock (_lock)
            {
                _attempts.Remove(client);
                _logins.RemoveAll(login => login.Expires <= time.GetUtcNow());
                _logins.Add(new Login(HubSecrets.HashToken(token), HubSecrets.HashToken(stored), time.GetUtcNow() + Lifetime));
                HubFiles.WriteJson(_path, _logins);
            }

            return (token, null);
        }
        finally
        {
            _hashing.Release();
        }
    }

    /// <summary>Changing the password ends every login made with the old one.</summary>
    public bool IsLoggedIn(string? token)
    {
        if (string.IsNullOrEmpty(token) || ReadPassword() is not { } password)
            return false;

        var tokenHash = HubSecrets.HashToken(token);
        var passwordHash = HubSecrets.HashToken(password);
        lock (_lock)
        {
            return _logins.Any(login =>
                login.TokenHash == tokenHash && login.PasswordHash == passwordHash && login.Expires > time.GetUtcNow());
        }
    }

    public void LogOut(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return;

        var tokenHash = HubSecrets.HashToken(token);
        lock (_lock)
        {
            if (_logins.RemoveAll(login => login.TokenHash == tokenHash) > 0)
                HubFiles.WriteJson(_path, _logins);
        }
    }

    private string? ReadPassword()
    {
        try
        {
            return File.ReadAllText(HubFiles.PasswordPath(dataDirectory)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // One IPv6 client usually has a whole /64 to pick addresses from.
    private static string ClientKey(IPAddress? address)
    {
        if (address is null)
            return "";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8))
            : address.ToString();
    }

    internal sealed record Login(string TokenHash, string PasswordHash, DateTimeOffset Expires);
}
