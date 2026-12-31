using System.Text.Json;
using System.Text.Json.Serialization;

namespace sif.hub;

/// <summary>
/// Messages between sif sessions and the hub. This folder is compiled into both programs.
/// </summary>
internal static class HubProtocol
{
    public const int DefaultPort = 7430;
    public const string DiscoveryQuery = "SIF-HUB-DISCOVER/1";

    /// <summary>Largest message either side accepts.</summary>
    public const int MaxMessageBytes = 8 * 1024 * 1024;
    public const int MaxCommandLength = 20_000;

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal static class HubStatus
{
    /// <summary>The session is at its prompt and takes a new message.</summary>
    public const string Waiting = "waiting";
    public const string Working = "working";
}

/// <summary>What a session looks like in the overview.</summary>
internal sealed record HubSessionState(
    string Id,
    string Directory,
    string Title,
    string? Model,
    string Status,
    string? Goal = null,
    HubApproval? Approval = null,
    string? Notice = null);

/// <summary>A question the agent has stopped on, with the answers the hub may give.</summary>
internal sealed record HubApproval(
    string Id,
    string Title,
    string Detail,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Choices);

internal sealed record HubItem(string Role, string Text, IReadOnlyList<HubToolCall>? Calls = null);

internal sealed record HubToolCall(string Name, string Detail);

/// <summary>
/// Output that is not in the transcript yet. <paramref name="Start"/> is where
/// <paramref name="Text"/> belongs in the block; zero replaces the block.
/// An empty kind clears it.
/// </summary>
internal sealed record HubLive(string Kind, int Start, string Text);

/// <summary>
/// Session to hub. <paramref name="Keep"/> says how many transcript items the hub already has
/// that are still right; <paramref name="Items"/> follow them. <paramref name="Bye"/> means
/// that the session ended rather than lost its connection.
/// </summary>
internal sealed record HubUpdate(
    HubSessionState? State = null,
    int? Keep = null,
    IReadOnlyList<HubItem>? Items = null,
    HubLive? Live = null,
    bool? Bye = null);

/// <summary>Hub to session.</summary>
internal sealed record HubCommand(
    string Type,
    string? Text = null,
    bool? Queue = null,
    string? ApprovalId = null,
    string? Choice = null)
{
    public const string Message = "message";
    public const string Cancel = "cancel";
    public const string Approve = "approve";
}

/// <param name="PreviousToken">This machine's earlier token from the same hub, which the new one replaces.</param>
internal sealed record HubJoinRequest(string Machine, string Nonce, string Proof, string? PreviousToken = null);

internal sealed record HubJoinResponse(string Name, string Token, string Proof, IReadOnlyList<string> Urls);

internal sealed record HubPairingCode(string Code, int ExpiresInSeconds, string Command);

internal sealed record HubAnnouncement(string Service, string Name, int Port, string Fingerprint)
{
    public const string ServiceName = "sif-hub";
}

/// <summary>
/// A machine's pairing with a hub, kept in ~/.sif/hub-link.json. The fingerprint pins the
/// hub's certificate, so the token is only ever sent to the hub that issued it.
/// </summary>
internal sealed record HubLinkInfo(string Name, string Fingerprint, string Token, IReadOnlyList<string> Urls);

/// <summary>Lets commands on the hub's own machine manage the running hub.</summary>
internal sealed record HubAdminInfo(int Port, string Fingerprint, string Token);
