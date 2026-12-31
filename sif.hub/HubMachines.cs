namespace sif.hub;

internal sealed record HubMachine(string Id, string Name, string TokenHash, DateTimeOffset JoinedAt);

/// <summary>The machines whose sessions may connect, and the one-time code that adds another.</summary>
internal sealed class HubMachines(string dataDirectory, string fingerprint, TimeProvider time)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    private const int MaxFailedJoins = 20;

    private readonly string _path = Path.Combine(dataDirectory, "machines.json");
    private readonly List<HubMachine> _machines = HubFiles.TryReadJson<List<HubMachine>>(Path.Combine(dataDirectory, "machines.json")) ?? [];
    private readonly Lock _lock = new();
    private (string Code, DateTimeOffset Expires, int Failures)? _pairing;

    public IReadOnlyList<HubMachine> List()
    {
        lock (_lock)
            return [.. _machines];
    }

    public HubMachine? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return null;

        var hash = HubSecrets.HashToken(token);
        lock (_lock)
            return _machines.FirstOrDefault(machine => machine.TokenHash == hash);
    }

    /// <summary>Makes a new code. The previous one stops working.</summary>
    public string NewPairingCode()
    {
        lock (_lock)
        {
            var code = HubSecrets.NewPairingCode();
            _pairing = (code, time.GetUtcNow() + CodeLifetime, 0);
            return code;
        }
    }

    /// <summary>The new machine's token and the hub's own proof, or null if the code is wrong, used or expired.</summary>
    public (string Token, string Proof)? Join(HubJoinRequest request)
    {
        lock (_lock)
        {
            if (_pairing is not { } pairing || pairing.Expires <= time.GetUtcNow())
                return null;

            var expected = HubSecrets.JoinProof(pairing.Code, fingerprint, request.Nonce, request.Machine);
            if (!HubSecrets.FixedTimeEquals(expected, request.Proof))
            {
                _pairing = pairing.Failures + 1 >= MaxFailedJoins ? null : pairing with { Failures = pairing.Failures + 1 };
                return null;
            }

            _pairing = null;
            var token = AddMachine(request.Machine, request.PreviousToken);
            return (token, HubSecrets.HubProof(pairing.Code, fingerprint, request.Nonce, token));
        }
    }

    private string AddMachine(string name, string? previousToken)
    {
        name = new string(name.Where(c => !char.IsControl(c)).Take(60).ToArray()).Trim();
        if (name.Length == 0)
            name = "unnamed";

        if (previousToken is not null)
            _machines.RemoveAll(machine => machine.TokenHash == HubSecrets.HashToken(previousToken));

        // Two machines can well have the same host name.
        var uniqueName = name;
        for (var i = 2; _machines.Any(machine => machine.Name.Equals(uniqueName, StringComparison.OrdinalIgnoreCase)); i++)
            uniqueName = $"{name} ({i})";

        var token = HubSecrets.NewToken();
        _machines.Add(new HubMachine(Guid.NewGuid().ToString("N")[..12], uniqueName, HubSecrets.HashToken(token), time.GetUtcNow()));
        HubFiles.WriteJson(_path, _machines);
        return token;
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (_machines.RemoveAll(machine => machine.Id == id) == 0)
                return false;
            HubFiles.WriteJson(_path, _machines);
            return true;
        }
    }
}
