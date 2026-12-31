using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using sif.hub;

namespace sif.agent;

/// <summary>
/// Keeps this chat connected to the hub its machine has joined. It runs in the background and
/// never disturbs the chat: while the hub is unreachable it just keeps trying.
/// </summary>
internal sealed class HubLink : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SendInterval = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SearchInterval = TimeSpan.FromMinutes(2);

    private readonly string _linkPath;
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _ending = new();
    private readonly Task _running;

    public string HubName { get; }

    /// <summary>One line on the state of the connection, for /hub.</summary>
    public string Status { get; private set; } = "connecting";

    private HubLink(string linkPath, HubLinkInfo link)
    {
        _linkPath = linkPath;
        HubName = link.Name;
        SessionFeed.Enable();
        _running = Task.Run(RunAsync);
    }

    /// <summary>Returns null if this machine has not joined a hub.</summary>
    public static HubLink? Start() => Start(HubFiles.DefaultLinkPath);

    internal static HubLink? Start(string linkPath) =>
        HubFiles.TryReadJson<HubLinkInfo>(linkPath) is { } link ? new HubLink(linkPath, link) : null;

    /// <summary>Tells the hub that the chat ended, so it is not listed as offline.</summary>
    public async ValueTask DisposeAsync()
    {
        await _ending.CancelAsync();
        await Task.WhenAny(_running, Task.Delay(TimeSpan.FromSeconds(1)));
        await _stopping.CancelAsync();
        await _running;
    }

    private async Task RunAsync()
    {
        var delay = TimeSpan.FromSeconds(1);
        var lastSearch = long.MinValue;
        try
        {
            while (!_ending.IsCancellationRequested)
            {
                // Read again each time: the machine may have joined another hub, or left.
                if (HubFiles.TryReadJson<HubLinkInfo>(_linkPath) is not { } link)
                {
                    Status = "this machine has left the hub";
                    return;
                }

                foreach (var url in link.Urls)
                {
                    using var socket = await ConnectAsync(url, link);
                    if (socket is null)
                        continue;

                    Status = $"connected to {url}";
                    delay = TimeSpan.FromSeconds(1);
                    await ExchangeAsync(socket);
                    Status = "connection lost, reconnecting";
                    break;
                }

                if (_ending.IsCancellationRequested)
                    return;

                if (delay > TimeSpan.FromSeconds(1) &&
                    (lastSearch == long.MinValue || TimeProvider.System.GetElapsedTime(lastSearch) > SearchInterval))
                {
                    lastSearch = TimeProvider.System.GetTimestamp();
                    if (await FindMovedHubAsync(link))
                        continue;
                }

                await Task.Delay(delay, _ending.Token);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Status = $"stopped: {ex.Message}";
        }
    }

    private async Task<ClientWebSocket?> ConnectAsync(string url, HubLinkInfo link)
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.KeepAliveInterval = KeepAlive;
        socket.Options.KeepAliveTimeout = KeepAlive;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", $"Bearer {link.Token}");
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && HubSecrets.Fingerprint(certificate) == link.Fingerprint;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(new UriBuilder(url) { Scheme = "wss", Path = "/api/agent" }.Uri, timeout.Token);
            return socket;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or UriFormatException)
        {
            Status = socket.HttpStatusCode == HttpStatusCode.Unauthorized
                ? "the hub no longer knows this machine; run `sif hub join` again"
                : "the hub cannot be reached, still trying";
            socket.Dispose();
            return null;
        }
    }

    private async Task ExchangeAsync(ClientWebSocket socket)
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        var sending = SendAsync(socket, closed.Token);
        var receiving = ReceiveAsync(socket, closed.Token);
        await Task.WhenAny(sending, receiving);
        await closed.CancelAsync();
        await Task.WhenAll(sending, receiving);
    }

    private async Task SendAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var cursor = new SessionFeed.Cursor();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ending.Token);
        try
        {
            while (!_ending.IsCancellationRequested)
            {
                foreach (var update in cursor.TakeUpdates())
                    await SendAsync(socket, update, cancellationToken);

                try
                {
                    await Task.Delay(SendInterval, ending.Token);
                    await SessionFeed.Changed.ReadAsync(ending.Token);
                }
                catch (OperationCanceledException) when (_ending.IsCancellationRequested)
                {
                }
            }

            await SendAsync(socket, new HubUpdate(Bye: true), cancellationToken);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
        }
    }

    private static Task SendAsync(ClientWebSocket socket, HubUpdate update, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(update, HubProtocol.Json), WebSocketMessageType.Text, true, cancellationToken);

    private static async Task ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (received.MessageType == WebSocketMessageType.Close || message.Length + received.Count > HubProtocol.MaxMessageBytes)
                    return;

                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                    continue;

                if (JsonSerializer.Deserialize<HubCommand>(message.GetBuffer().AsSpan(0, (int)message.Length), HubProtocol.Json) is { } command)
                    RemoteControl.Receive(command);
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or IOException)
        {
        }
    }

    /// <summary>Looks for the hub on the local network, in case its address changed.</summary>
    private async Task<bool> FindMovedHubAsync(HubLinkInfo link)
    {
        var found = await HubDiscovery.FindAsync(everyAddress: false, _ending.Token);
        var url = found.FirstOrDefault(hub => hub.Fingerprint == link.Fingerprint)?.Url;
        if (url is null || link.Urls.Contains(url) || !File.Exists(_linkPath))
            return false;

        HubFiles.WriteJson(_linkPath, link with { Urls = [url, .. link.Urls.Take(9)] });
        return true;
    }
}
