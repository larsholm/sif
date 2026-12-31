extern alias hub;

using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using sif.agent.Services;
using sif.hub;
using Xunit;
using HubServer = hub::sif.hub.HubServer;
using HubOptions = hub::sif.hub.HubOptions;

namespace sif.agent.tests;

/// <summary>Runs a real hub and connects to it the way browsers and sessions do.</summary>
public sealed class HubServerTests : IAsyncLifetime
{
    private const string Password = "correct horse battery";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly string _directory = Directory.CreateTempSubdirectory("sif-hub-test-").FullName;
    private HubServer _server = null!;

    private string DataDirectory => Path.Combine(_directory, "hub");
    private string LinkPath => Path.Combine(_directory, "hub-link.json");
    private string Url => HubClient.LocalUrl(_server.Port);
    private HubAdminInfo Admin => HubFiles.TryReadJson<HubAdminInfo>(HubFiles.AdminPath(DataDirectory))!;

    public async Task InitializeAsync()
    {
        SessionFeed.Reset();
        RemoteControl.Reset();
        SetPassword(Password);
        _server = await HubServer.StartAsync(new HubOptions(DataDirectory, "test hub", Port: 0, LocalOnly: true));
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        SessionFeed.Reset();
        RemoteControl.Reset();
        Directory.Delete(_directory, recursive: true);
    }

    private void SetPassword(string password) =>
        HubFiles.Write(HubFiles.PasswordPath(DataDirectory), Encoding.UTF8.GetBytes(HubSecrets.HashPassword(password)));

    private HttpClient NewBrowser(bool sendsHeader = true)
    {
        var browser = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        })
        { BaseAddress = new Uri(Url) };
        if (sendsHeader)
            browser.DefaultRequestHeaders.Add("X-Sif", "1");
        return browser;
    }

    private async Task<HttpClient> LogInAsync()
    {
        var browser = NewBrowser();
        using var response = await browser.PostAsJsonAsync("/api/login", new { password = Password });
        response.EnsureSuccessStatusCode();
        return browser;
    }

    private async Task<HubLinkInfo> JoinAsync(string machine = "laptop", HubLinkInfo? previous = null)
    {
        var code = await HubClient.NewPairingCodeAsync(Admin);
        var link = await HubClient.JoinAsync(Url, code.Code, machine, previous);
        // The advertised addresses may be unreachable where the tests run.
        link = link with { Urls = [Url] };
        HubFiles.WriteJson(LinkPath, link);
        return link;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(20);
        }
    }

    /// <summary>Reads events until one matches.</summary>
    private static async Task<JsonElement> ReadEventAsync(StreamReader events, Func<JsonElement, bool> match)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (await events.ReadLineAsync(timeout.Token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;
            var message = JsonDocument.Parse(line["data: ".Length..]).RootElement;
            if (match(message))
                return message;
        }

        throw new EndOfStreamException("The hub closed the event stream.");
    }

    private static Func<JsonElement, bool> Overview(Func<JsonElement[], bool> match) => message =>
        message.GetProperty("type").GetString() == "overview" && match(message.GetProperty("sessions").EnumerateArray().ToArray());

    private static async Task<StreamReader> OpenEventsAsync(HttpClient browser, string query = "") =>
        new(await browser.GetStreamAsync("/api/events" + query));

    [Fact]
    public async Task EverythingButThePageNeedsALogin()
    {
        using var browser = NewBrowser();
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/machines")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/api/pair", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/api/admin/pair", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/agent")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await browser.PostAsJsonAsync("/api/sessions/x/command", new { type = "cancel" })).StatusCode);
    }

    [Fact]
    public async Task LoginCookieIsClosedToScriptsAndOtherSites()
    {
        using var browser = NewBrowser();
        using var response = await browser.PostAsJsonAsync("/api/login", new { password = Password });
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie")).ToLowerInvariant();
        Assert.StartsWith("__host-sif=", cookie);
        Assert.Contains("httponly", cookie);
        Assert.Contains("secure", cookie);
        Assert.Contains("samesite=strict", cookie);
    }

    [Fact]
    public async Task ChangesNeedTheHeaderThatOtherSitesCannotSend()
    {
        using var browser = await LogInAsync();
        browser.DefaultRequestHeaders.Remove("X-Sif");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/api/pair", null)).StatusCode);
    }

    [Fact]
    public async Task RepeatedWrongPasswordsLockEvenTheRightOneOut()
    {
        using var browser = NewBrowser();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            (await browser.PostAsJsonAsync("/api/login", new { password = "wrong password" })).StatusCode));
        Assert.Equal(5, attempts.Count(status => status == HttpStatusCode.Unauthorized));
        Assert.Equal(3, attempts.Count(status => status == HttpStatusCode.TooManyRequests));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.PostAsJsonAsync("/api/login", new { password = Password })).StatusCode);
    }

    [Fact]
    public async Task ChangingThePasswordEndsLogins()
    {
        using var browser = await LogInAsync();
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/machines")).StatusCode);
        SetPassword("another long password");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/machines")).StatusCode);
    }

    [Fact]
    public async Task LoggingOutEndsTheLoginOnTheHub()
    {
        using var browser = NewBrowser();
        using var login = await browser.PostAsJsonAsync("/api/login", new { password = Password });
        var cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        await browser.PostAsync("/api/logout", null);

        using var thief = NewBrowser();
        thief.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.GetAsync("/api/machines")).StatusCode);
    }

    [Fact]
    public async Task PairingCodeWorksOnceAndHoweverItIsTyped()
    {
        var code = (await HubClient.NewPairingCodeAsync(Admin)).Code;
        await Assert.ThrowsAsync<HubJoinException>(() => HubClient.JoinAsync(Url, HubSecrets.NewPairingCode(), "stranger"));

        var link = await HubClient.JoinAsync(Url, code.ToLowerInvariant().Replace("-", " "), "laptop");
        Assert.Equal(_server.Fingerprint, link.Fingerprint);
        Assert.Equal((true, true), await HubClient.CheckAsync(Url, link));

        await Assert.ThrowsAsync<HubJoinException>(() => HubClient.JoinAsync(Url, code, "second"));
    }

    [Fact]
    public async Task ProofMadeForAnotherCertificateIsRefused()
    {
        // What a machine in between, with a certificate of its own, would pass on.
        var code = (await HubClient.NewPairingCodeAsync(Admin)).Code;
        var proof = HubSecrets.JoinProof(code, new string('a', 64), "nonce", "laptop");
        using var client = NewBrowser();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/api/join", new HubJoinRequest("laptop", "nonce", proof), HubProtocol.Json)).StatusCode);
    }

    [Fact]
    public async Task TokenIsNotSentToAHubWithAnotherCertificate()
    {
        var link = await JoinAsync() with { Fingerprint = new string('a', 64) };
        Assert.Equal((false, false), await HubClient.CheckAsync(Url, link));
    }

    [Fact]
    public async Task JoiningAgainReplacesTheMachineButNotItsNamesake()
    {
        var first = await JoinAsync("arch");
        var namesake = await JoinAsync("arch");
        var again = await JoinAsync("arch", first);

        Assert.False((await HubClient.CheckAsync(Url, first)).Known);
        Assert.True((await HubClient.CheckAsync(Url, namesake)).Known);
        Assert.True((await HubClient.CheckAsync(Url, again)).Known);
    }

    [Fact]
    public async Task MachineTokenDoesNotOpenTheBrowserSide()
    {
        var link = await JoinAsync();
        using var client = NewBrowser();
        client.DefaultRequestHeaders.Authorization = new("Bearer", link.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/admin/pair", null)).StatusCode);
    }

    [Fact]
    public async Task ChatIsFollowedAndSteeredThroughTheHub()
    {
        await JoinAsync();
        using var browser = await LogInAsync();
        using var overview = await OpenEventsAsync(browser);

        var link = HubLink.Start(LinkPath)!;
        var session = NewSession("Fix the build");
        var history = new List<ChatMessage> { new("system", "secret instructions"), new("user", "Fix the build") };
        SessionFeed.Publish(history, session);

        var listed = await ReadEventAsync(overview, Overview(sessions => sessions is [var only] && only.GetProperty("title").GetString() == "Fix the build"));
        var shown = listed.GetProperty("sessions")[0];
        Assert.Equal("laptop", shown.GetProperty("machine").GetString());
        var key = shown.GetProperty("key").GetString();

        using var events = await OpenEventsAsync(browser, $"?session={key}");
        var items = await ReadEventAsync(events, message => message.GetProperty("type").GetString() == "items");
        Assert.Equal("Fix the build", Assert.Single(items.GetProperty("items").EnumerateArray()).GetProperty("text").GetString());

        SessionFeed.Writing("On ");
        SessionFeed.Writing("it");
        await ReadEventAsync(events, message => message.GetProperty("type").GetString() == "live" && message.GetProperty("text").GetString()!.EndsWith("it"));

        history.Add(new ChatMessage("assistant", "On it"));
        SessionFeed.Publish(history, session);
        var added = await ReadEventAsync(events, message => message.GetProperty("type").GetString() == "items");
        Assert.Equal(1, added.GetProperty("keep").GetInt32());

        SessionFeed.SetWaiting();
        await ReadEventAsync(events, Overview(sessions => sessions[0].GetProperty("status").GetString() == "waiting"));
        using var sent = await browser.PostAsJsonAsync($"/api/sessions/{key}/command", new { type = "message", text = "Now run the tests" });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var received = "";
        await WaitForAsync(() => RemoteControl.TryTakeInput(out received));
        Assert.Equal("Now run the tests", received);

        await link.DisposeAsync();
        await ReadEventAsync(events, message => message.GetProperty("type").GetString() == "gone");
        Assert.Equal(HttpStatusCode.Conflict,
            (await browser.PostAsJsonAsync($"/api/sessions/{key}/command", new { type = "message", text = "Too late" })).StatusCode);
    }

    [Fact]
    public async Task ApprovalIsAnsweredFromTheHub()
    {
        await JoinAsync();
        using var browser = await LogInAsync();
        using var events = await OpenEventsAsync(browser);
        await using var link = HubLink.Start(LinkPath)!;

        var question = new HubApproval("q1", "Allow this command?", "make deploy", [], ["Allow once", "Deny"]);
        var asking = Task.Run(() => RemoteControl.Ask(question, NeverAnsweredInTerminal));

        var asked = await ReadEventAsync(events, Overview(sessions => sessions is [var only] && only.TryGetProperty("approval", out _)));
        var session = asked.GetProperty("sessions")[0];
        Assert.Equal("make deploy", session.GetProperty("approval").GetProperty("detail").GetString());

        await browser.PostAsJsonAsync($"/api/sessions/{session.GetProperty("key").GetString()}/command",
            new { type = "approve", approvalId = "q1", choice = "Allow once" });
        Assert.Equal("Allow once", await asking.WaitAsync(Patience));
        await ReadEventAsync(events, Overview(sessions => !sessions[0].TryGetProperty("approval", out _)));
    }

    [Fact]
    public async Task RemovedMachineIsDisconnected()
    {
        await JoinAsync();
        using var browser = await LogInAsync();
        using var events = await OpenEventsAsync(browser);
        await using var link = HubLink.Start(LinkPath)!;
        await ReadEventAsync(events, Overview(sessions => sessions.Length == 1));

        var machines = await browser.GetFromJsonAsync<JsonElement>("/api/machines");
        await browser.DeleteAsync($"/api/machines/{machines[0].GetProperty("id").GetString()}");
        await ReadEventAsync(events, Overview(sessions => sessions.Length == 0));
        await WaitForAsync(() => link.Status.Contains("no longer knows"));
    }

    [Fact]
    public async Task SessionComesBackAfterTheHubRestarts()
    {
        await JoinAsync();
        await using var link = HubLink.Start(LinkPath)!;
        await WaitForAsync(() => link.Status.StartsWith("connected"));

        var port = _server.Port;
        await _server.DisposeAsync();
        _server = await HubServer.StartAsync(new HubOptions(DataDirectory, "test hub", port, LocalOnly: true));

        using var browser = await LogInAsync();
        using var events = await OpenEventsAsync(browser);
        await ReadEventAsync(events, Overview(sessions => sessions is [var only] && only.GetProperty("online").GetBoolean()));
    }

    [Fact]
    public async Task HubAnswersDiscovery()
    {
        var hub = Assert.Single(await HubDiscovery.FindAsync([IPAddress.Loopback], _server.Port));
        Assert.Equal(new DiscoveredHub("test hub", Url, _server.Fingerprint), hub);
    }

    /// <summary>Otherwise Windows asks about the firewall, and the tests cannot run unattended.</summary>
    [Fact]
    public void TestHubListensOnThisMachineOnly()
    {
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(listener => listener.Port == _server.Port).ToList();
        Assert.NotEmpty(listeners);
        Assert.All(listeners, listener => Assert.True(IPAddress.IsLoopback(listener.Address)));
    }

    [Fact]
    public void SecretsAreOnlyReadableByTheUser()
    {
        if (OperatingSystem.IsWindows())
            return;

        foreach (var file in Directory.GetFiles(DataDirectory))
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    private static string NeverAnsweredInTerminal(CancellationToken cancellationToken)
    {
        cancellationToken.WaitHandle.WaitOne(Patience);
        cancellationToken.ThrowIfCancellationRequested();
        return "terminal";
    }

    private static ConversationSession NewSession(string title) =>
        new("chat_1", "", "", "active", 0, title, "model", Title: title);
}
