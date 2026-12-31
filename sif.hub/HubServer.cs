using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace sif.hub;

/// <summary>
/// The hub's web server. Browsers log in with the password and get a cookie; sessions connect
/// with the token their machine got when it joined. Neither works in place of the other.
/// </summary>
internal sealed class HubServer : IAsyncDisposable
{
    private const string Cookie = "__Host-sif";

    // Other sites cannot set a custom header without asking first, so requiring one keeps
    // them from sending requests with the user's cookie.
    private const string RequestHeader = "X-Sif";

    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    private readonly HubOptions _options;
    private readonly HubMachines _machines;
    private readonly HubLogins _logins;
    private readonly HubSessions _sessions;
    private readonly string _adminToken = HubSecrets.NewToken();
    private readonly CancellationTokenSource _stopping = new();
    private WebApplication _app = null!;
    private Task _background = Task.CompletedTask;

    public string Fingerprint { get; }
    public int Port { get; private set; }

    private HubServer(HubOptions options, string fingerprint)
    {
        _options = options;
        Fingerprint = fingerprint;
        _machines = new HubMachines(options.DataDirectory, fingerprint, TimeProvider.System);
        _logins = new HubLogins(options.DataDirectory, TimeProvider.System);
        _sessions = new HubSessions(options.Name, TimeProvider.System);
    }

    public static async Task<HubServer> StartAsync(HubOptions options)
    {
        var certificate = HubCertificate.LoadOrCreate(options.DataDirectory);
        var server = new HubServer(options, HubSecrets.Fingerprint(certificate));

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = options.DataDirectory });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 256 * 1024;
            var listenOn = options.LocalOnly ? IPAddress.Loopback : Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
            kestrel.Listen(listenOn, options.Port, listen => listen.UseHttps(certificate));
        });

        var app = builder.Build();
        server._app = app;
        server.Map(app);
        app.Lifetime.ApplicationStopping.Register(server._stopping.Cancel);
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Port = new Uri(address).Port;
        HubFiles.WriteJson(HubFiles.AdminPath(options.DataDirectory), new HubAdminInfo(server.Port, server.Fingerprint, server._adminToken));
        server._background = Task.WhenAll(server.AnswerDiscoveryAsync(), server.MaintainAsync());
        return server;
    }

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    public void Stop() => _app.Lifetime.StopApplication();

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _app.StopAsync();
        await _background;
        await _app.DisposeAsync();
    }

    private void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; " +
                                            "manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers.CacheControl = "no-store";
            await next();
        });
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = HeartbeatInterval,
            KeepAliveTimeout = HeartbeatInterval
        });

        MapPage(app, "/", "index.html", "text/html; charset=utf-8");
        MapPage(app, "/app.js", "app.js", "text/javascript; charset=utf-8");
        MapPage(app, "/app.css", "app.css", "text/css; charset=utf-8");
        MapPage(app, "/icon.svg", "icon.svg", "image/svg+xml");
        MapPage(app, "/manifest.webmanifest", "manifest.webmanifest", "application/manifest+json");

        app.MapPost("/api/login", LogInAsync);
        app.MapPost("/api/join", JoinAsync);
        app.MapPost("/api/admin/pair", context => IsAdmin(context) ? WritePairingCodeAsync(context) : Refuse(context));
        app.MapGet("/api/agent", ServeSessionAsync);

        app.MapPost("/api/logout", LoggedIn(context =>
        {
            _logins.LogOut(context.Request.Cookies[Cookie]);
            context.Response.Cookies.Append(Cookie, "", CookieOptions(TimeSpan.Zero));
            return Task.CompletedTask;
        }));
        app.MapGet("/api/events", LoggedIn(StreamEventsAsync));
        app.MapPost("/api/sessions/{key}/command", LoggedIn(SendCommandAsync));
        app.MapPost("/api/pair", LoggedIn(WritePairingCodeAsync));
        app.MapGet("/api/machines", LoggedIn(context => WriteJsonAsync(context,
            _machines.List().Select(machine => new { machine.Id, machine.Name, machine.JoinedAt }))));
        app.MapDelete("/api/machines/{id}", LoggedIn(context =>
        {
            var id = (string)context.Request.RouteValues["id"]!;
            if (_machines.Remove(id))
                _sessions.RemoveMachine(id);
            return Task.CompletedTask;
        }));
    }

    private static void MapPage(WebApplication app, string route, string file, string contentType)
    {
        // Read now: an update may replace this program's files while it runs.
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"wwwroot/{file}")
            ?? throw new InvalidOperationException($"Embedded resource not found: {file}");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var content = buffer.ToArray();
        app.MapGet(route, async context =>
        {
            context.Response.ContentType = contentType;
            await context.Response.Body.WriteAsync(content, context.RequestAborted);
        });
    }

    private RequestDelegate LoggedIn(RequestDelegate handler) => context =>
        _logins.IsLoggedIn(context.Request.Cookies[Cookie]) &&
        (HttpMethods.IsGet(context.Request.Method) || context.Request.Headers.ContainsKey(RequestHeader))
            ? handler(context)
            : Refuse(context);

    private static Task Refuse(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    private bool IsAdmin(HttpContext context) => HubSecrets.FixedTimeEquals(BearerToken(context) ?? "", _adminToken);

    private static string? BearerToken(HttpContext context)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith(scheme, StringComparison.Ordinal) ? header[scheme.Length..] : null;
    }

    private static CookieOptions CookieOptions(TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        MaxAge = maxAge
    };

    private static Task WriteJsonAsync(HttpContext context, object value) =>
        context.Response.WriteAsJsonAsync(value, HubProtocol.Json, context.RequestAborted);

    private static async Task<T?> ReadJsonAsync<T>(HttpContext context) where T : class
    {
        try
        {
            if (await context.Request.ReadFromJsonAsync<T>(HubProtocol.Json, context.RequestAborted) is { } value)
                return value;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return null;
    }

    private sealed record LoginRequest(string? Password);

    private async Task LogInAsync(HttpContext context)
    {
        if (!context.Request.Headers.ContainsKey(RequestHeader))
        {
            await Refuse(context);
            return;
        }

        if (await ReadJsonAsync<LoginRequest>(context) is not { } request)
            return;

        var (token, retryAfter) = await _logins.LogInAsync(request.Password ?? "", context.Connection.RemoteIpAddress, context.RequestAborted);
        if (token is not null)
        {
            context.Response.Cookies.Append(Cookie, token, CookieOptions(HubLogins.Lifetime));
        }
        else if (retryAfter is { } wait)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
        }
        else
        {
            await Refuse(context);
        }
    }

    private Task WritePairingCodeAsync(HttpContext context)
    {
        var code = _machines.NewPairingCode();
        var address = new Uri(HubAddresses.Urls(Port)[0]).Authority;
        return WriteJsonAsync(context, new HubPairingCode(code, (int)HubMachines.CodeLifetime.TotalSeconds, $"sif hub join {address} {code}"));
    }

    private async Task JoinAsync(HttpContext context)
    {
        if (await ReadJsonAsync<HubJoinRequest>(context) is not { Machine: not null, Nonce: not null, Proof: not null } request)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (_machines.Join(request) is not { } joined)
        {
            await Refuse(context);
            return;
        }

        await WriteJsonAsync(context, new HubJoinResponse(_options.Name, joined.Token, joined.Proof, HubAddresses.Urls(Port)));
    }

    private async Task SendCommandAsync(HttpContext context)
    {
        if (await ReadJsonAsync<HubCommand>(context) is not { } command)
            return;

        var valid = command.Type switch
        {
            HubCommand.Message => !string.IsNullOrWhiteSpace(command.Text) && command.Text.Length <= HubProtocol.MaxCommandLength,
            HubCommand.Approve => command.ApprovalId is not null && command.Choice is not null,
            HubCommand.Cancel => true,
            _ => false
        };
        if (!valid)
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        else if (!_sessions.Send((string)context.Request.RouteValues["key"]!, command))
            context.Response.StatusCode = StatusCodes.Status409Conflict;
    }

    /// <summary>Server-sent events for one browser tab.</summary>
    private async Task StreamEventsAsync(HttpContext context)
    {
        var token = context.Request.Cookies[Cookie];
        var watcher = _sessions.Watch(context.Request.Query["session"]);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
        context.Response.ContentType = "text/event-stream";
        try
        {
            var available = watcher.Events.Reader.WaitToReadAsync(ending.Token).AsTask();
            while (true)
            {
                if (await Task.WhenAny(available, Task.Delay(HeartbeatInterval, ending.Token)) != available)
                {
                    // Logging out elsewhere or changing the password also ends open pages.
                    if (ending.IsCancellationRequested || !_logins.IsLoggedIn(token))
                        return;
                    await context.Response.WriteAsync(":\n\n", ending.Token);
                }
                else
                {
                    if (!await available || !_logins.IsLoggedIn(token))
                        return;
                    while (watcher.Events.Reader.TryRead(out var json))
                        await context.Response.WriteAsync($"data: {json}\n\n", ending.Token);
                    available = watcher.Events.Reader.WaitToReadAsync(ending.Token).AsTask();
                }

                await context.Response.Body.FlushAsync(ending.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _sessions.Unwatch(watcher);
        }
    }

    private async Task ServeSessionAsync(HttpContext context)
    {
        if (_machines.Authenticate(BearerToken(context)) is not { } machine)
        {
            await Refuse(context);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
        var connection = new HubSessions.Connection(machine, () =>
        {
            try { ending.Cancel(); } catch (ObjectDisposedException) { }
        });

        // The machine may have been removed while the connection was being set up.
        if (_machines.List().All(known => known.Id != machine.Id))
            return;

        var sending = SendCommandsAsync(socket, connection, ending.Token);
        try
        {
            using var message = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), ending.Token);
                if (received.MessageType == WebSocketMessageType.Close || message.Length + received.Count > HubProtocol.MaxMessageBytes)
                    break;

                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                    continue;

                var update = JsonSerializer.Deserialize<HubUpdate>(message.GetBuffer().AsSpan(0, (int)message.Length), HubProtocol.Json);
                message.SetLength(0);
                if (update is null || !_sessions.Apply(connection, update))
                    break;
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or IOException)
        {
        }
        finally
        {
            _sessions.Disconnected(connection);
            connection.Abort();
            await sending;
        }
    }

    private static async Task SendCommandsAsync(WebSocket socket, HubSessions.Connection connection, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var command in connection.Commands.Reader.ReadAllAsync(cancellationToken))
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command, HubProtocol.Json), WebSocketMessageType.Text, true, cancellationToken);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            connection.Abort();
        }
    }

    /// <summary>
    /// Tells machines on the local network where the hub is. The answer is not trusted: a
    /// machine only talks to a hub whose certificate it knows, or that proves the pairing code.
    /// </summary>
    private async Task AnswerDiscoveryAsync()
    {
        var answer = JsonSerializer.SerializeToUtf8Bytes(
            new HubAnnouncement(HubAnnouncement.ServiceName, _options.Name, Port, Fingerprint), HubProtocol.Json);
        var query = Encoding.ASCII.GetBytes(HubProtocol.DiscoveryQuery);
        try
        {
            using var udp = new UdpClient(new IPEndPoint(_options.LocalOnly ? IPAddress.Loopback : IPAddress.Any, Port));
            while (true)
            {
                try
                {
                    var received = await udp.ReceiveAsync(_stopping.Token);
                    if (received.Buffer.AsSpan().SequenceEqual(query) && HubAddresses.IsPrivate(received.RemoteEndPoint.Address))
                        await udp.SendAsync(answer, received.RemoteEndPoint, _stopping.Token);
                }
                catch (SocketException)
                {
                    // An answer that could not be delivered must not stop the others.
                    await Task.Delay(100, _stopping.Token);
                }
            }
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"Machines will need the hub's address to join; discovery is unavailable: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task MaintainAsync()
    {
        var program = Assembly.GetExecutingAssembly().Location;
        var installedAt = File.GetLastWriteTimeUtc(program);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token))
            {
                _sessions.RemoveOldOffline();
                if (_options.ExitWhenUpdated && File.GetLastWriteTimeUtc(program) != installedAt)
                {
                    Console.WriteLine("sif was updated; restarting the hub.");
                    _app.Lifetime.StopApplication();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
