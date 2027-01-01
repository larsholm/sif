using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using sif.hub;

namespace sif.agent;

/// <summary>Requests to a hub from the command line. Only one certificate is accepted per client.</summary>
internal sealed class HubClient : IDisposable
{
    private readonly HttpClient _http;
    private string? _fingerprint;

    /// <param name="fingerprint">The hub's certificate, or null to accept the first one seen and stay with it.</param>
    public HubClient(string url, string? fingerprint = null, string? token = null)
    {
        _fingerprint = fingerprint;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && HubSecrets.Fingerprint(certificate) == (_fingerprint ??= HubSecrets.Fingerprint(certificate))
            }
        })
        {
            BaseAddress = new Uri(url),
            Timeout = TimeSpan.FromSeconds(5)
        };
        if (token is not null)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Joins a hub with a pairing code. Both sides prove that they know the code, over the
    /// certificate this machine sees, so that neither a false hub nor a machine in between
    /// can take part.
    /// </summary>
    public static async Task<HubLinkInfo> JoinAsync(string url, string code, string machine, HubLinkInfo? previous = null)
    {
        using var client = new HubClient(url);

        // The certificate is part of the proof, so see it before making one.
        using (await client._http.GetAsync("/", HttpCompletionOption.ResponseHeadersRead))
        {
        }

        var fingerprint = client._fingerprint ?? throw new HttpRequestException("The hub did not present a certificate.");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var response = await client._http.PostAsJsonAsync(
            "/api/join",
            new HubJoinRequest(
                machine,
                nonce,
                HubSecrets.JoinProof(code, fingerprint, nonce, machine),
                previous?.Fingerprint == fingerprint ? previous.Token : null),
            HubProtocol.Json);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new HubJoinException("The hub did not accept the code. Codes work once and expire after 10 minutes; get a new one and try again.");

        response.EnsureSuccessStatusCode();
        var joined = await response.Content.ReadFromJsonAsync<HubJoinResponse>(HubProtocol.Json);
        if (joined is not { Name: not null, Token: not null, Proof: not null, Urls: not null } ||
            !HubSecrets.FixedTimeEquals(joined.Proof, HubSecrets.HubProof(code, fingerprint, nonce, joined.Token)))
            throw new HubJoinException("What answered at this address is not the hub that made the code. Nothing was saved.");

        return new HubLinkInfo(joined.Name, fingerprint, joined.Token, joined.Urls.Prepend(url.TrimEnd('/')).Distinct().ToArray());
    }

    /// <summary>Asks the hub on this machine for a pairing code.</summary>
    public static async Task<HubPairingCode> NewPairingCodeAsync(HubAdminInfo admin)
    {
        using var client = new HubClient(LocalUrl(admin.Port), admin.Fingerprint, admin.Token);
        using var response = await client._http.PostAsync("/api/admin/pair", null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<HubPairingCode>(HubProtocol.Json) ?? throw new JsonException();
    }

    /// <summary>Whether the hub answers at this address, and if so, whether it knows this machine.</summary>
    public static async Task<(bool Reachable, bool Known)> CheckAsync(string url, HubLinkInfo link)
    {
        using var client = new HubClient(url, link.Fingerprint, link.Token);
        try
        {
            using var response = await client._http.GetAsync("/api/agent");
            return (true, response.StatusCode != HttpStatusCode.Unauthorized);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return (false, false);
        }
    }

    public static string LocalUrl(int port) => $"https://127.0.0.1:{port}";

    /// <summary>Turns "host", "host:port" or a URL into the hub's URL, or null if it is none of these.</summary>
    internal static string? ParseAddress(string address)
    {
        address = address.Trim();
        if (address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(address, UriKind.Absolute, out var url) ? url.GetLeftPart(UriPartial.Authority) : null;

        if (address.Contains('/') || !Uri.TryCreate($"https://{address}", UriKind.Absolute, out var host) || host.Host.Length == 0)
            return null;

        // Without a scheme, a missing port means the hub's own rather than 443.
        return host.IsDefaultPort && !address.EndsWith(":443", StringComparison.Ordinal)
            ? $"https://{host.Host}:{HubProtocol.DefaultPort}"
            : host.GetLeftPart(UriPartial.Authority);
    }
}

internal sealed class HubJoinException(string message) : Exception(message);
