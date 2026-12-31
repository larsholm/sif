using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Spectre.Console;
using sif.agent;
using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class AgentClientIntegrationTests
{
    [Fact]
    public async Task CompleteAsyncSendsPromptAndExtractsResponseAndReasoning()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": "plain response",
              "reasoning": "brief reason"
            }
            """));

        var model = ConfiguredDefaultModel();
        var client = new AgentClient(TestConfig(server.BaseUrl, model));

        var (response, reasoning) = await WithTimeout(client.CompleteAsync("hello", "system prompt"));

        Assert.Equal("plain response", response);
        Assert.Equal("brief reason", reasoning);

        var request = server.Requests.Single();
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.Equal("Bearer test-key", request.Authorization);
        Assert.Equal(model, request.Json.RootElement.GetProperty("model").GetString());

        var messages = request.Json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("system prompt", MessageText(messages[0]));
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("hello", MessageText(messages[1]));
    }

    [Fact]
    public async Task CompleteAsyncOmitsAuthorizationForKeylessEndpoint()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"keyless response"}"""));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ApiKey = null;
        var client = new AgentClient(config);

        var (response, _) = await WithTimeout(client.CompleteAsync("hello", "system prompt"));

        Assert.Equal("keyless response", response);
        Assert.Null(server.Requests.Single().Authorization);
    }

    [Fact]
    public async Task CompleteCompactionAsyncDisablesReasoningAndBoundsOutput()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"compact summary"}"""));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ThinkingEnabled = true;
        config.MaxTokens = null;
        var client = new AgentClient(config);

        var response = await WithTimeout(client.CompleteCompactionAsync(
            "large conversation chunk",
            "compact it",
            maxOutputTokens: 1024));

        Assert.Equal("compact summary", response);
        var request = server.Requests.Single().Json.RootElement;
        Assert.Equal(1024, request.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("none", request.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task CompleteCompactionAsyncRetriesMandatoryReasoningAndRemembersForNextChunk()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(400, """{"error":{"message":"Reasoning is mandatory for this endpoint and cannot be disabled.","code":400}}""");
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"first summary"}"""));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"second summary"}"""));
        var client = new AgentClient(TestConfig(server.BaseUrl, "stealth/space-bunny-alpha"));

        Assert.Equal("first summary", await WithTimeout(client.CompleteCompactionAsync("chunk one", "compact it", 1024)));
        Assert.Equal("second summary", await WithTimeout(client.CompleteCompactionAsync("chunk two", "compact it", 1024)));

        Assert.Equal(["none", "low", "low"], server.Requests.Select(request =>
            request.Json.RootElement.GetProperty("reasoning_effort").GetString()));
        Assert.All(server.Requests, request => Assert.Equal(1024,
            request.Json.RootElement.GetProperty("max_completion_tokens").GetInt32()));
        Assert.Equal(server.Requests[0].Json.RootElement.GetProperty("messages").GetRawText(),
            server.Requests[1].Json.RootElement.GetProperty("messages").GetRawText());
    }

    [Fact]
    public async Task CompleteCompactionAsyncDoesNotRetryUnrelatedBadRequests()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(400, """{"error":{"message":"Input exceeds the context window","code":400}}""");
        var client = new AgentClient(TestConfig(server.BaseUrl, "stealth/space-bunny-alpha"));

        await Assert.ThrowsAsync<System.ClientModel.ClientResultException>(() =>
            WithTimeout(client.CompleteCompactionAsync("chunk", "compact it", 1024)));

        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task CompleteCompactionAsyncStopsIfMandatoryReasoningRetryFails()
    {
        await using var server = new ChatCompletionStub();
        const string error = """{"error":{"message":"Reasoning is mandatory for this endpoint and cannot be disabled.","code":400}}""";
        server.Enqueue(400, error);
        server.Enqueue(400, error);
        var client = new AgentClient(TestConfig(server.BaseUrl, "stealth/space-bunny-alpha"));

        await Assert.ThrowsAsync<System.ClientModel.ClientResultException>(() =>
            WithTimeout(client.CompleteCompactionAsync("chunk", "compact it", 1024)));

        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task CompleteCompactionAsyncHonorsSmallerConfiguredOutputLimit()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"compact summary"}"""));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.MaxTokens = 512;
        var client = new AgentClient(config);

        await WithTimeout(client.CompleteCompactionAsync(
            "large conversation chunk",
            "compact it",
            maxOutputTokens: 1024));

        Assert.Equal(512, server.Requests.Single().Json.RootElement
            .GetProperty("max_completion_tokens").GetInt32());
    }

    [Fact]
    public async Task ChatStreamingAsyncDisplaysReasoningDeltasWithoutReturningThemAsAnswerText()
    {
        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk("{\"role\":\"assistant\",\"reasoning_content\":\"Plan \"}"),
            ChatStreamChunk("{\"reasoning\":\"carefully.\"}"),
            ChatStreamChunk("{\"content\":\"Final \"}"),
            ChatStreamChunk("{\"content\":\"answer.\"}"),
            ChatStreamChunk("{}", "stop"));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ThinkingEnabled = true;
        var client = new AgentClient(config);
        var history = new List<ChatMessage> { new("user", "solve it") };

        var ((response, _), output) = await CaptureConsoleOutputAsync(
            () => WithTimeout(client.ChatStreamingAsync(history)));

        Assert.Equal("Final answer.", response);
        Assert.Contains("Thinking:", output);
        Assert.Contains("Plan carefully.", output);
        Assert.Contains("Final answer.", output);
        Assert.DoesNotContain("Plan", response);
        Assert.DoesNotContain("carefully", response);
        Assert.True(server.Requests.Single().Json.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task ChatStreamingAsyncSeparatesTaggedThinkingFromAnswerAcrossChunks()
    {
        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk("{\"role\":\"assistant\",\"content\":\"<thi\"}"),
            ChatStreamChunk("{\"content\":\"nk>Inspect pasted text.</th\"}"),
            ChatStreamChunk("{\"content\":\"ink>Paste received.\"}"),
            ChatStreamChunk("{}", "stop"));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ThinkingEnabled = true;
        var client = new AgentClient(config);
        var history = new List<ChatMessage> { new("user", "a large paste") };

        var ((response, _), output) = await CaptureConsoleOutputAsync(
            () => WithTimeout(client.ChatStreamingAsync(history)));

        Assert.Equal("Paste received.", response);
        Assert.Contains("Thinking:", output);
        Assert.Contains("Inspect pasted text.", output);
        Assert.Contains("Answer:", output);
        Assert.Contains("Paste received.", output);
        Assert.DoesNotContain("<think>", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</think>", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatStreamingAsyncStopsLoopingTaggedReasoning()
    {
        var repeatedThought = "I am checking the same premise again and reaching the same intermediate conclusion. ";
        var loopingReasoning = string.Concat(Enumerable.Repeat(repeatedThought, 8));

        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk(JsonSerializer.Serialize(new
            {
                role = "assistant",
                content = $"<think>{loopingReasoning}</think>"
            })),
            ChatStreamChunk("{}", "stop"));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ThinkingEnabled = true;
        var client = new AgentClient(config);
        var history = new List<ChatMessage> { new("user", "solve it") };

        var exception = await Assert.ThrowsAsync<GenerationLoopDetectedException>(
            () => WithTimeout(client.ChatStreamingAsync(history)));

        Assert.Contains("repeating loop", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reasoning stream", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ChatWithToolsSurfacesStreamedLengthTruncation()
    {
        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk("{\"role\":\"assistant\",\"reasoning_content\":\"unfinished thought\"}"),
            ChatStreamChunk("{}", "length"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "solve a long problem") };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));

        Assert.Contains("truncated", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("context", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(history, message => message.Role == "assistant");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChatWithToolsSurfacesPlainJsonErrorReturnedWithHttp200(bool streaming)
    {
        // LM Studio answers an unknown path (e.g. a base URL missing /v1) with
        // HTTP 200, application/json and a string-valued "error" field.
        await using var server = new ChatCompletionStub();
        server.Enqueue(200, """{"error":"Unexpected endpoint or method. (POST /chat/completions)"}""");

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "hello") };

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: streaming)));

        var message = AgentErrorFormatter.ToUserMessage(exception);
        Assert.Contains("Unexpected endpoint or method", message);
        Assert.Contains("/v1", message);
        Assert.DoesNotContain(history, m => m.Role == "assistant");
    }

    [Theory]
    [InlineData("http://100.106.86.87:1234", "http://100.106.86.87:1234/v1")]
    [InlineData("http://100.106.86.87:1234/", "http://100.106.86.87:1234/v1")]
    [InlineData("http://localhost:1234/v1", "http://localhost:1234/v1")]
    [InlineData("http://localhost:1234/v1/", "http://localhost:1234/v1")]
    [InlineData("https://openrouter.ai/api/v1", "https://openrouter.ai/api/v1")]
    [InlineData("https://proxy.example/llm", "https://proxy.example/llm")]
    [InlineData("not a url", "not a url")]
    public void NormalizeChatEndpointAddsV1OnlyWhenUrlHasNoPath(string baseUrl, string expected)
    {
        Assert.Equal(expected, AgentClient.NormalizeChatEndpoint(baseUrl));
    }

    [Fact]
    public async Task ChatWithToolsPostsToV1WhenBaseUrlHasNoPath()
    {
        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk("{\"role\":\"assistant\",\"content\":\"hi\"}"),
            ChatStreamChunk("{}", "stop"));

        var rootUrl = server.BaseUrl[..^"/v1".Length];
        var client = new AgentClient(TestConfig(rootUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "hello") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history, streaming: true));

        Assert.Equal("hi", response);
        Assert.Equal("/v1/chat/completions", Assert.Single(server.Requests).Path);
    }

    [Fact]
    public async Task ChatWithToolsRejectsStreamWithoutEvents()
    {
        await using var server = new ChatCompletionStub();
        // An empty stream is retried as a transient failure; every attempt is empty.
        for (var attempt = 0; attempt < 3; attempt++)
            server.EnqueueEventStream("");

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "hello") };

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));

        Assert.Contains("without sending any data", AgentErrorFormatter.ToUserMessage(exception));
        Assert.DoesNotContain(history, m => m.Role == "assistant");
    }

    [Fact]
    public async Task ChatAsyncReportsLengthFinishReasonAndConfiguredOutputLimit()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length"));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.MaxTokens = 321;
        var client = new AgentClient(config);
        var history = new List<ChatMessage> { new("user", "produce a long answer") };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WithTimeout(client.ChatAsync(history)));

        Assert.Contains("finish_reason=length", exception.Message, StringComparison.Ordinal);
        Assert.Contains("321", exception.Message, StringComparison.Ordinal);
        Assert.Contains("output-token limit", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatWithToolsExecutesToolAndContinuesWithToolResult()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "note.txt");
        await File.WriteAllTextAsync(file, "tool result text");

        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": null,
              "tool_calls": [
                {
                  "id": "call_read_1",
                  "type": "function",
                  "function": {
                    "name": "read",
                    "arguments": "__ARGS__"
                  }
                }
              ]
            }
            """.Replace("__ARGS__", JsonEncodedText.Encode($$"""{"path":"{{JsonString(file)}}"}""").ToString()), finishReason: "tool_calls"));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "read the note") };
        var steeringComments = new Queue<IReadOnlyList<string>>();
        steeringComments.Enqueue(["also check whether the note is empty"]);

        var (response, tokenCount) = await WithTimeout(client.ChatWithToolsAsync(
            history,
            takeSteeringComments: () => steeringComments.Count > 0 ? steeringComments.Dequeue() : []));

        Assert.Equal("done", response);
        Assert.Equal(492, tokenCount);
        Assert.Equal(2, server.Requests.Count);

        var firstRequest = server.Requests[0].Json.RootElement;
        Assert.True(firstRequest.TryGetProperty("tools", out var tools));
        Assert.Contains(tools.EnumerateArray(), tool =>
            tool.GetProperty("function").GetProperty("name").GetString() == "read");

        var secondMessages = server.Requests[1].Json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(secondMessages, message =>
            message.GetProperty("role").GetString() == "tool" &&
            message.GetProperty("tool_call_id").GetString() == "call_read_1" &&
            MessageText(message).Contains("tool result text", StringComparison.Ordinal));
        Assert.Contains(secondMessages, message =>
            message.GetProperty("role").GetString() == "user" &&
            MessageText(message) == "User steering comment: also check whether the note is empty");

        Assert.Equal(["user", "assistant", "tool", "user", "assistant"], history.Select(message => message.Role));
        var call = Assert.Single(history[1].ToolCalls);
        Assert.Equal(("call_read_1", "read"), (call.Id, call.Name));
        Assert.Equal("call_read_1", history[2].ToolCallId);
        Assert.Contains("tool result text", history[2].Content, StringComparison.Ordinal);
        Assert.Contains(history, message =>
            message.Role == "user" &&
            message.Content == "User steering comment: also check whether the note is empty");
        Assert.Equal("done", history[^1].Content);

        var snapshot = Assert.IsType<ModelRequestSnapshot>(client.LastRequestSnapshot);
        Assert.Equal(ConfiguredDefaultModel(), snapshot.Model);
        Assert.False(snapshot.Streaming);
        Assert.Contains(snapshot.Tools, tool =>
            tool.Name == "read" &&
            tool.ParametersJson?.Contains("path", StringComparison.Ordinal) == true);
        Assert.Contains(snapshot.Messages, message =>
            message.Role == "assistant" &&
            message.ToolCalls.Any(call => call.Id == "call_read_1" && call.Name == "read"));
        Assert.Contains(snapshot.Messages, message =>
            message.Role == "tool" &&
            message.ToolCallId == "call_read_1" &&
            message.Content.Contains("tool result text", StringComparison.Ordinal));
        Assert.Contains(snapshot.Messages, message =>
            message.Role == "user" &&
            message.Content == "User steering comment: also check whether the note is empty");
        Assert.DoesNotContain(snapshot.Messages, message => message.Content == "done");

        var contextOutput = CaptureConsoleOutput(() =>
            ContextCommandHandler.Handle("/context full", history, client, () => { }));
        Assert.Contains("Last Model Request", contextOutput);
        Assert.Contains("Tool Schemas Sent", contextOutput);
        Assert.Contains("tool result text", contextOutput);
        Assert.DoesNotContain("done", contextOutput);

        var historyOutput = CaptureConsoleOutput(() =>
            ContextCommandHandler.Handle("/context history", history, client, () => { }));
        Assert.Contains("Stored Conversation History", historyOutput);
        Assert.Contains("done", historyOutput);
    }

    [Fact]
    public async Task ChatAsyncCompactsBeforeBuildingTheProviderRequest()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage>
        {
            new("system", "system prompt"),
            new("user", "old conversation that should be compacted"),
            new("assistant", "old response"),
            new("user", "current task")
        };
        var compactionCalls = 0;

        await WithTimeout(client.ChatAsync(
            history,
            maybeCompact: (_, _) =>
            {
                compactionCalls++;
                history.Clear();
                history.Add(new ChatMessage("system", "compacted continuation summary"));
                history.Add(new ChatMessage("user", "current task"));
                return Task.FromResult(true);
            }));

        Assert.Equal(1, compactionCalls);
        var requestText = server.Requests.Single().Json.RootElement.GetRawText();
        Assert.Contains("compacted continuation summary", requestText, StringComparison.Ordinal);
        Assert.DoesNotContain("old conversation that should be compacted", requestText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatWithToolsCanCompactBetweenToolRequests()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "note.txt");
        await File.WriteAllTextAsync(file, "tool result retained across compaction");

        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": null,
              "tool_calls": [
                {
                  "id": "call_read_compact",
                  "type": "function",
                  "function": {
                    "name": "read",
                    "arguments": "__ARGS__"
                  }
                }
              ]
            }
            """.Replace("__ARGS__", JsonEncodedText.Encode($$"""{"path":"{{JsonString(file)}}"}""").ToString()), finishReason: "tool_calls"));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "original task") };
        var compactionCalls = 0;

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(
            history,
            maybeCompact: (_, _) =>
            {
                compactionCalls++;
                if (compactionCalls == 1)
                    return Task.FromResult(false);

                var persistedToolResult = history[^1];
                history.Clear();
                history.Add(new ChatMessage("system", "compacted after tool execution"));
                history.Add(persistedToolResult);
                return Task.FromResult(true);
            }));

        Assert.Equal("done", response);
        Assert.Equal(2, compactionCalls);
        Assert.Equal(2, server.Requests.Count);
        var secondRequestText = server.Requests[1].Json.RootElement.GetRawText();
        Assert.Contains("compacted after tool execution", secondRequestText, StringComparison.Ordinal);
        Assert.Contains("tool result retained across compaction", secondRequestText, StringComparison.Ordinal);
        Assert.DoesNotContain("original task", secondRequestText, StringComparison.Ordinal);

        var lastMessage = server.Requests[1].Json.RootElement.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("user", lastMessage.GetProperty("role").GetString());
        Assert.Contains("The task is not finished", MessageText(lastMessage), StringComparison.Ordinal);
        Assert.DoesNotContain(history, message => message.Content.Contains("The task is not finished", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatWithToolsKeepsAndShowsTextWrittenNextToToolCalls(bool streaming)
    {
        const string message = """
            {
              "role": "assistant",
              "content": "<think>hidden</think>The bug is in the parser.",
              "tool_calls": [
                { "index": 0, "id": "call_1", "type": "function", "function": { "name": "read", "arguments": "{\"path\":\"missing.txt\"}" } }
              ]
            }
            """;
        await using var server = new ChatCompletionStub();
        if (streaming)
        {
            server.EnqueueStream(ChatStreamChunk(message), ChatStreamChunk("{}", "tool_calls"));
            server.EnqueueStream(ChatStreamChunk("{\"content\":\"done\"}"), ChatStreamChunk("{}", "stop"));
        }
        else
        {
            server.Enqueue(ChatResponse(message, finishReason: "tool_calls"));
            server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));
        }

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "find the bug") };

        var (_, output) = await CaptureConsoleOutputAsync(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: streaming)));

        Assert.Equal("The bug is in the parser.", history[1].Content);
        Assert.Single(history[1].ToolCalls);
        Assert.Contains("The bug is in the parser.", output);
        var sent = server.Requests[1].Json.RootElement.GetProperty("messages")[1];
        Assert.Equal("The bug is in the parser.", MessageText(sent));
        Assert.Equal("call_1", sent.GetProperty("tool_calls")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task ChatWithToolsWarnsOnceBeforeCompactionWithoutChangingHistory()
    {
        await using var server = new ChatCompletionStub();
        for (var i = 0; i < 3; i++)
        {
            server.Enqueue(ChatResponse($$"""
                {
                  "role": "assistant",
                  "content": null,
                  "tool_calls": [
                    { "id": "call_{{i}}", "type": "function", "function": { "name": "read", "arguments": "{\"path\":\"missing{{i}}.txt\"}" } }
                  ]
                }
                """, finishReason: "tool_calls"));
        }
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "original task") };
        var progress = new Queue<double?>([0.5, 0.75, 0.8]);

        await WithTimeout(client.ChatWithToolsAsync(history, compactionProgress: progress.Dequeue));

        int Warnings(int request) => server.Requests[request].Json.RootElement.GetProperty("messages")
            .EnumerateArray().Count(m => m.GetRawText().Contains("Sif context notice", StringComparison.Ordinal));
        Assert.Equal([0, 0, 1, 1], Enumerable.Range(0, 4).Select(Warnings));
        Assert.Equal("user", server.Requests[2].Json.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString());
        Assert.Equal("original task", Assert.Single(history, m => m.Role == "user").Content);
    }

    [Fact]
    public async Task McpSchemasAreSentOnlyAfterTheToolIsEnabled()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": null,
              "tool_calls": [
                { "id": "call_1", "type": "function", "function": { "name": "tool_catalog", "arguments": "{\"enable\":[\"issue_search\",\"nope\"]}" } }
              ]
            }
            """, finishReason: "tool_calls"));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        await using var mcp = new McpService();
        foreach (var name in new[] { "issue_search", "issue_create" })
        {
            mcp.GetTools().Add(OpenAI.Chat.ChatTool.CreateFunctionTool(
                name, $"Short text for {name}. Long details.\nMore details.",
                BinaryData.FromString("""{"type":"object","properties":{"secretParameter":{"type":"string"}}}""")));
        }
        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"], mcp);
        var history = new List<ChatMessage> { new("user", "find issues") };

        await WithTimeout(client.ChatWithToolsAsync(history));

        JsonElement[] Functions(int request) => server.Requests[request].Json.RootElement.GetProperty("tools")
            .EnumerateArray().Select(tool => tool.GetProperty("function")).ToArray();
        string[] Names(int request) => Functions(request).Select(f => f.GetProperty("name").GetString()!).Order().ToArray();

        Assert.Equal(["read", "tool_catalog"], Names(0));
        var catalog = Functions(0).Single(f => f.GetProperty("name").GetString() == "tool_catalog").GetProperty("description").GetString();
        Assert.EndsWith("issue_search: Short text for issue_search\nissue_create: Short text for issue_create", catalog);
        Assert.DoesNotContain("secretParameter", server.Requests[0].Json.RootElement.GetRawText());

        Assert.Equal(["issue_search", "read", "tool_catalog"], Names(1));
        Assert.Contains("secretParameter", server.Requests[1].Json.RootElement.GetRawText());
        Assert.Contains("Enabled: issue_search", history[2].Content);
        Assert.Contains("Unknown tools: nope", history[2].Content);
    }

    [Fact]
    public async Task ChatWithToolsCompactsAndRetriesWhenContextWindowIsFull()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 32000,
            completionTokens: 768));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "original task") };
        var compactionForces = new List<bool>();

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(
            history,
            maybeCompact: (force, _) =>
            {
                compactionForces.Add(force);
                if (!force)
                    return Task.FromResult(false);

                history.Clear();
                history.Add(new ChatMessage("system", "compacted after overflow"));
                history.Add(new ChatMessage("user", "original task"));
                return Task.FromResult(true);
            }));

        Assert.Equal("done", response);
        Assert.Equal([false, true, false], compactionForces);
        Assert.Equal(32768, client.LearnedContextLength);
        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("compacted after overflow", server.Requests[1].Json.RootElement.GetRawText(), StringComparison.Ordinal);
        var lastMessage = server.Requests[1].Json.RootElement.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("original task", MessageText(lastMessage));
    }

    [Fact]
    public async Task CompactNowFoldsPreviousSummaryAndStoresExcessOfOversizedRecentMessage()
    {
        var previousContextSession = ContextStore.GetSessionId();
        ContextStore.UseSession("sif-tests-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            await using var server = new ChatCompletionStub();
            server.Enqueue(ChatResponse("""{"role":"assistant","content":"new summary"}"""));

            var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
            config.DetectedContextLength = 32768;
            var client = new AgentClient(config);
            var largeToolResult = "Tool call from prior turn: read\nResult:\n" + new string('x', 200000);
            var history = new List<ChatMessage>
            {
                new("system", "base prompt\n\n--- Compacted conversation context ---\nold summary"),
                new("user", "old task"),
                new("assistant", "old answer"),
                new("user", "current task"),
                new("assistant", largeToolResult)
            };

            Assert.True(await WithTimeout(HistoryCompactor.CompactNowAsync(history, client, config)));

            var summaryRequestText = server.Requests.Single().Json.RootElement.GetRawText();
            Assert.Contains("old summary", summaryRequestText, StringComparison.Ordinal);
            Assert.Contains("old task", summaryRequestText, StringComparison.Ordinal);
            Assert.DoesNotContain("current task", summaryRequestText, StringComparison.Ordinal);

            Assert.Equal(["system", "user", "assistant"], history.Select(message => message.Role));
            Assert.StartsWith("base prompt", history[0].Content, StringComparison.Ordinal);
            Assert.Contains("new summary", history[0].Content, StringComparison.Ordinal);
            Assert.DoesNotContain("old summary", history[0].Content, StringComparison.Ordinal);
            Assert.Equal("current task", history[1].Content);

            var shrunk = history[2].Content;
            Assert.StartsWith("Tool call from prior turn: read", shrunk, StringComparison.Ordinal);
            Assert.True(shrunk.Length < 30000, $"Retained message has {shrunk.Length:N0} chars.");
            var storedId = Regex.Match(shrunk, @"stored as (ctx_[0-9a-f]+)").Groups[1].Value;
            var stored = Assert.Single(ContextStore.ListEntries(), entry => entry.Id == storedId);
            Assert.Equal(largeToolResult.Length, stored.Length);
        }
        finally
        {
            ContextStore.CleanupCurrentSession();
            ContextStore.UseSession(previousContextSession);
        }
    }

    [Fact]
    public async Task CompactNowReportsNothingToCompactForShortHistory()
    {
        await using var server = new ChatCompletionStub();
        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        var client = new AgentClient(config);
        var history = new List<ChatMessage>
        {
            new("system", "base prompt"),
            new("user", "hello"),
            new("assistant", "hi")
        };

        Assert.False(await WithTimeout(HistoryCompactor.CompactNowAsync(history, client, config)));
        Assert.Empty(server.Requests);
        Assert.Equal(3, history.Count);
    }

    [Fact]
    public async Task ChatWithToolsCompactsAgainWhenContextFillsLaterInTheTurn()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "note.txt");
        await File.WriteAllTextAsync(file, "tool result between overflows");

        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 32000,
            completionTokens: 768));
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": null,
              "tool_calls": [
                {
                  "id": "call_read_between_overflows",
                  "type": "function",
                  "function": {
                    "name": "read",
                    "arguments": "__ARGS__"
                  }
                }
              ]
            }
            """.Replace("__ARGS__", JsonEncodedText.Encode($$"""{"path":"{{JsonString(file)}}"}""").ToString()), finishReason: "tool_calls"));
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 32000,
            completionTokens: 768));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "original task") };
        var forcedCompactions = 0;

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(
            history,
            maybeCompact: (force, _) =>
            {
                if (!force)
                    return Task.FromResult(false);

                forcedCompactions++;
                var retained = history.Where(message => message.Role != "system").ToList();
                history.Clear();
                history.Add(new ChatMessage("system", $"compacted after overflow {forcedCompactions}"));
                history.AddRange(retained);
                return Task.FromResult(true);
            }));

        Assert.Equal("done", response);
        Assert.Equal(2, forcedCompactions);
        Assert.Equal(4, server.Requests.Count);
        Assert.Contains("compacted after overflow 2", server.Requests[3].Json.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatWithToolsStopsWhenContextOverflowsRightAfterCompaction()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 32000,
            completionTokens: 768));
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 32000,
            completionTokens: 768));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "original task") };
        var forcedCompactions = 0;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WithTimeout(client.ChatWithToolsAsync(
                history,
                maybeCompact: (force, _) =>
                {
                    if (force)
                        forcedCompactions++;
                    return Task.FromResult(force);
                })));

        Assert.Contains("finish_reason=length", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, forcedCompactions);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task ChatWithToolsDoesNotTreatOutputLimitAsContextOverflow()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 4382,
            completionTokens: 8192));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "write a long answer") };
        var forcedCompactions = 0;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WithTimeout(client.ChatWithToolsAsync(
                history,
                maybeCompact: (force, _) =>
                {
                    if (force)
                        forcedCompactions++;
                    return Task.FromResult(false);
                })));

        Assert.Contains("finish_reason=length", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, forcedCompactions);
        Assert.Null(client.LearnedContextLength);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ChatWithToolsDoesNotRetryOverflowWhenCompactionIsNotPossible()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse(
            """{"role":"assistant","content":"partial"}""",
            finishReason: "length",
            promptTokens: 262055,
            completionTokens: 89));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "Did you finish?") };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WithTimeout(client.ChatWithToolsAsync(
                history,
                maybeCompact: (_, _) => Task.FromResult(false))));

        Assert.Contains("finish_reason=length", exception.Message, StringComparison.Ordinal);
        Assert.Equal(262144, client.LearnedContextLength);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ReportedPromptUsageCalibratesTokenEstimates()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"done"}""", promptTokens: 4000));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", new string('x', 9976)) };
        Assert.Equal(2494, client.EstimateHistoryTokens(history));

        await WithTimeout(client.ChatAsync(history));

        // 9,976 content characters + 24 framing characters over 4,000 reported tokens.
        Assert.Equal(2.5, client.ObservedCharactersPerToken);
        Assert.Equal(4000, client.LastPromptTokens);
        Assert.Equal(3991, client.EstimateHistoryTokens(history));
        Assert.Equal(4000, client.EstimateRequestBudget(history, 160000).EstimatedInputTokens);
    }

    [Fact]
    public async Task ChatWithToolsStreamsReasoningAndAccumulatesToolCallDeltas()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "streamed-note.txt");
        await File.WriteAllTextAsync(file, "streamed tool result");
        var arguments = JsonSerializer.Serialize(new { path = file });
        var split = arguments.Length / 2;

        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk("{\"role\":\"assistant\",\"reasoning_content\":\"Need the file.\"}"),
            ChatStreamChunk(JsonSerializer.Serialize(new
            {
                tool_calls = new[]
                {
                    new
                    {
                        index = 0,
                        id = "call_read_stream",
                        type = "function",
                        function = new { name = "read", arguments = arguments[..split] }
                    }
                }
            })),
            ChatStreamChunk(JsonSerializer.Serialize(new
            {
                tool_calls = new[]
                {
                    new
                    {
                        index = 0,
                        function = new { arguments = arguments[split..] }
                    }
                }
            })),
            ChatStreamChunk("{}", "tool_calls"));
        server.EnqueueStream(
            ChatStreamChunk("{\"role\":\"assistant\",\"reasoning\":\"Now answer.\"}"),
            ChatStreamChunk("{\"content\":\"Done with streamed tools.\"}"),
            ChatStreamChunk("{}", "stop"));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ThinkingEnabled = true;
        var client = new AgentClient(config, ["read"]);
        var history = new List<ChatMessage> { new("user", "read the streamed note") };

        var ((response, _), output) = await CaptureConsoleOutputAsync(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));

        Assert.Equal("Done with streamed tools.", response);
        Assert.Contains("Need the file.", output);
        Assert.Contains("Now answer.", output);
        Assert.Contains("streamed tool result", output);
        Assert.Single(Regex.Matches(output, "Tool: read", RegexOptions.CultureInvariant).Cast<Match>());
        Assert.Single(Regex.Matches(output, "→ read ", RegexOptions.CultureInvariant).Cast<Match>());
        Assert.True(
            output.IndexOf("Tool: read", StringComparison.Ordinal) <
            output.IndexOf("Result (", StringComparison.Ordinal));
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, request =>
            Assert.True(request.Json.RootElement.GetProperty("stream").GetBoolean()));
    }

    [Fact]
    public async Task ChatWithToolsStopsLoopingReasoningStream()
    {
        var repeatedThought = "I should run the same analysis once more before I can select the next tool. ";
        var loopingReasoning = string.Concat(Enumerable.Repeat(repeatedThought, 8));

        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk(JsonSerializer.Serialize(new
            {
                role = "assistant",
                reasoning_content = loopingReasoning
            })),
            ChatStreamChunk("{}", "stop"));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.ThinkingEnabled = true;
        var client = new AgentClient(config, ["read"]);
        var history = new List<ChatMessage> { new("user", "inspect the project") };

        var exception = await Assert.ThrowsAsync<GenerationLoopDetectedException>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));

        Assert.Contains("repeating loop", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(history, message => message.Role == "assistant");
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ChatWithToolsStopsLoopingToolArgumentsWithoutRunningTheTool()
    {
        var file = Path.Combine(CreateTempDirectory(), "loop.txt");
        var line = "the same line is written to the file over and over again\\n";
        object ToolDelta(string arguments) => new
        {
            tool_calls = new[]
            {
                new { index = 0, id = "call_write", type = "function", function = new { name = "write", arguments } }
            }
        };

        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk(JsonSerializer.Serialize(ToolDelta($"{{\"path\":\"{JsonString(file)}\",\"content\":\""))),
            ChatStreamChunk(JsonSerializer.Serialize(new
            {
                tool_calls = new[]
                {
                    new { index = 0, function = new { arguments = string.Concat(Enumerable.Repeat(line, 200)) } }
                }
            })),
            ChatStreamChunk("""{"tool_calls":[{"index":0,"function":{"arguments":"\"}"}}]}"""),
            ChatStreamChunk("{}", "tool_calls"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["write"]);
        var history = new List<ChatMessage> { new("user", "write the file") };

        var exception = await Assert.ThrowsAsync<GenerationLoopDetectedException>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));

        Assert.Contains("arguments of the write tool call", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
        Assert.Single(history);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamingStopsLoopingResponseText(bool withTools)
    {
        var sentence = "The change is complete and all of the checks have passed as expected. ";

        await using var server = new ChatCompletionStub();
        server.EnqueueStream(
            ChatStreamChunk(JsonSerializer.Serialize(new
            {
                role = "assistant",
                content = string.Concat(Enumerable.Repeat(sentence, 200))
            })),
            ChatStreamChunk("{}", "stop"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), withTools ? ["read"] : null);
        var history = new List<ChatMessage> { new("user", "summarize") };

        var exception = await Assert.ThrowsAsync<GenerationLoopDetectedException>(
            () => WithTimeout(withTools
                ? client.ChatWithToolsAsync(history, streaming: true)
                : client.ChatStreamingAsync(history)));

        Assert.Contains("response text", exception.Message, StringComparison.Ordinal);
        Assert.Single(history);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ChatAsyncCapturesMessagesAndOptionsFromLastModelRequest()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {"role":"assistant","content":"answer generated afterward"}
            """));

        var config = TestConfig(server.BaseUrl, ConfiguredDefaultModel());
        config.Temperature = 0.25f;
        config.MaxTokens = 321;
        var client = new AgentClient(config);
        var history = new List<ChatMessage>
        {
            new("system", "system prompt"),
            new("user", "question")
        };

        await WithTimeout(client.ChatAsync(history));

        var snapshot = Assert.IsType<ModelRequestSnapshot>(client.LastRequestSnapshot);
        Assert.Equal(0.25f, snapshot.Temperature);
        Assert.Equal(321, snapshot.MaxOutputTokens);
        Assert.Null(snapshot.ReasoningEffort);
        Assert.Empty(snapshot.Tools);
        Assert.Collection(snapshot.Messages,
            message =>
            {
                Assert.Equal("system", message.Role);
                Assert.Equal("system prompt", message.Content);
            },
            message =>
            {
                Assert.Equal("user", message.Role);
                Assert.Equal("question", message.Content);
            });
        Assert.DoesNotContain(snapshot.Messages, message => message.Content.Contains("generated afterward", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChatWithToolsSendsToolResultWithoutCallAsAssistantText()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"ok"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage>
        {
            new("tool", "legacy tool result", "old-call"),
            new("user", "continue")
        };

        await WithTimeout(client.ChatWithToolsAsync(history));

        var messages = server.Requests.Single().Json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("assistant", messages[0].GetProperty("role").GetString());
        Assert.Equal("Prior tool result:\nlegacy tool result", MessageText(messages[0]));
        Assert.DoesNotContain(messages, message => message.GetProperty("role").GetString() == "tool");
    }

    [Fact]
    public async Task ChatWithToolsSanitizesEmptyToolArgumentsBeforeContinuing()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": null,
              "tool_calls": [
                {
                  "id": "call_read_empty",
                  "type": "function",
                  "function": {
                    "name": "read",
                    "arguments": ""
                  }
                }
              ]
            }
            """, finishReason: "tool_calls"));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"recovered"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "read something") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history));

        Assert.Equal("recovered", response);
        Assert.Equal(2, server.Requests.Count);

        var secondMessages = server.Requests[1].Json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var assistantToolCall = secondMessages.Single(message =>
            message.GetProperty("role").GetString() == "assistant" &&
            message.TryGetProperty("tool_calls", out _));
        var arguments = assistantToolCall
            .GetProperty("tool_calls")[0]
            .GetProperty("function")
            .GetProperty("arguments")
            .GetString();
        Assert.Equal("{}", arguments);

        var toolMessage = secondMessages.Single(message => message.GetProperty("role").GetString() == "tool");
        Assert.Contains("called with empty arguments", MessageText(toolMessage));
        Assert.Contains("path is required", MessageText(toolMessage));
    }

    [Fact]
    public async Task ChatWithToolsRetriesProviderToolParseFailureOnce()
    {
        await using var server = new ChatCompletionStub();
        var parseFailure = """
            {"error":{"code":500,"message":"Failed to parse input at pos 221: </think>\n\n<tool_call>\n<function=bash>\n<parameter=command>\necho bad\n</parameter>\n</function>\n</tool_call>","type":"server_error"}}
            """;
        server.Enqueue(500, parseFailure);
        server.Enqueue(500, parseFailure);
        server.Enqueue(500, parseFailure);
        server.Enqueue(500, parseFailure);
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"recovered"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["bash"]);
        var history = new List<ChatMessage> { new("user", "check shell") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history));

        Assert.Equal("recovered", response);
        Assert.Equal(5, server.Requests.Count);

        var secondMessages = server.Requests[^1].Json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(secondMessages, message =>
            message.GetProperty("role").GetString() == "system" &&
            MessageText(message).Contains("malformed", StringComparison.OrdinalIgnoreCase) &&
            MessageText(message).Contains("valid JSON object", StringComparison.OrdinalIgnoreCase));

        var snapshot = Assert.IsType<ModelRequestSnapshot>(client.LastRequestSnapshot);
        Assert.Contains(snapshot.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("malformed", StringComparison.OrdinalIgnoreCase) &&
            message.Content.Contains("valid JSON object", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ChatWithToolsRecoversFromBadGatewayAndKeepsToolProgress()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "progress.txt");
        await File.WriteAllTextAsync(file, "completed tool work");

        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {
              "role": "assistant",
              "content": null,
              "tool_calls": [
                {
                  "id": "call_read_before_502",
                  "type": "function",
                  "function": {
                    "name": "read",
                    "arguments": "__ARGS__"
                  }
                }
              ]
            }
            """.Replace("__ARGS__", JsonEncodedText.Encode($$"""{"path":"{{JsonString(file)}}"}""").ToString()), finishReason: "tool_calls"));

        var badGateway = """{"error":{"message":"temporary upstream failure","code":502}}""";
        // The OpenAI SDK makes four attempts before surfacing a 502 to Sif.
        server.Enqueue(502, badGateway);
        server.Enqueue(502, badGateway);
        server.Enqueue(502, badGateway);
        server.Enqueue(502, badGateway);
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"task completed after recovery"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "read the file and finish the task") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history));

        Assert.Equal("task completed after recovery", response);
        Assert.Equal(6, server.Requests.Count);
        Assert.Contains(history, message =>
            message.Role == "tool" &&
            message.Content.Contains("completed tool work", StringComparison.Ordinal));
        Assert.Equal("task completed after recovery", history[^1].Content);

        var recoveredRequest = server.Requests[^1].Json.RootElement;
        var recoveredMessages = recoveredRequest.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(recoveredMessages, message =>
            message.GetProperty("role").GetString() == "tool" &&
            MessageText(message).Contains("completed tool work", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChatAsyncRetriesEmbeddedOpenRouterProviderError()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(200, OpenRouterErrorResponse(
            502,
            "Provider disconnected during generation",
            "provider_unavailable"));
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"recovered response"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var (response, _) = await WithTimeout(client.ChatAsync(history));

        Assert.Equal("recovered response", response);
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData("choice")]
    [InlineData("top-level")]
    [InlineData("bare")]
    public async Task ChatWithToolsRetriesStreamedProviderErrorAndDiscardsPartialOutput(string errorShape)
    {
        await using var server = new ChatCompletionStub();
        var error = errorShape switch
        {
            "choice" => OpenRouterErrorResponse(502, "Provider disconnected", "provider_unavailable"),
            "top-level" => """{"error":{"code":502,"message":"Provider disconnected"},"choices":[]}""",
            _ => ChatStreamChunk("{}", "error")
        };
        server.EnqueueStream(ChatStreamChunk("""{"content":"discard this partial answer"}"""), error);
        server.EnqueueStream(
            ChatStreamChunk("""{"content":"recovered response"}"""),
            ChatStreamChunk("{}", "stop"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history, streaming: true));

        Assert.Equal("recovered response", response);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(server.Requests[0].Json.RootElement.GetProperty("messages").GetRawText(),
            server.Requests[1].Json.RootElement.GetProperty("messages").GetRawText());
        Assert.DoesNotContain(history, message => message.Content.Contains("discard this"));
    }

    [Theory]
    [InlineData(401, "Authentication failed", false)]
    [InlineData(402, "billing or quota", false)]
    [InlineData(400, "error 400", false)]
    [InlineData(402, "billing or quota", true)]
    public async Task StreamingSurfacesPermanentProviderErrorWithoutRetry(
        int code, string expectedMessage, bool plainChat)
    {
        await using var server = new ChatCompletionStub();
        var error = OpenRouterErrorResponse(code, "Provider failure detail", "invalid_request");
        server.EnqueueStream(error);
        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var exception = await Assert.ThrowsAsync<ProviderStreamException>(() => WithTimeout(plainChat
            ? client.ChatStreamingAsync(history)
            : client.ChatWithToolsAsync(history, streaming: true)));

        var userMessage = AgentErrorFormatter.ToUserMessage(exception);
        Assert.Contains(expectedMessage, userMessage);
        Assert.Contains("Provider failure detail", userMessage);
        Assert.Equal(error.Replace("\r", "").Replace("\n", ""),
            ChatResponseParsing.TryReadRawResponse(exception));
        Assert.Contains(ChatResponseParsing.TryReadRawResponse(exception), DebugLog.FormatResponse(exception));
        Assert.False(ChatResponseParsing.IsTransientModelFailure(exception));
        Assert.Single(server.Requests);
        Assert.Single(history);
    }

    private const string ImageProcessingFailure =
        """{"error":{"code":500,"message":"failed to process mtmd chunk","type":"server_error"}}""";

    [Fact]
    public async Task ChatWithToolsRetriesLlamaServerImageProcessingFailure()
    {
        // llama-server reports this inside the stream; it can succeed on the identical request.
        await using var server = new ChatCompletionStub();
        server.EnqueueStream(ImageProcessingFailure);
        server.EnqueueStream(
            ChatStreamChunk("""{"content":"recovered response"}"""),
            ChatStreamChunk("{}", "stop"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history, streaming: true));

        Assert.Equal("recovered response", response);
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatWithToolsRebuildsRequestFromHistoryWhenImageProcessingKeepsFailing(bool keepsFailing)
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "progress.txt");
        await File.WriteAllTextAsync(file, "completed tool work");

        await using var server = new ChatCompletionStub();
        var toolDelta = JsonSerializer.Serialize(new
        {
            tool_calls = new[] { new
            {
                index = 0, id = "call_read", type = "function",
                function = new { name = "read", arguments = JsonSerializer.Serialize(new { path = file }) }
            } }
        });
        server.EnqueueStream(ChatStreamChunk(toolDelta), ChatStreamChunk("{}", "tool_calls"));
        // The first request and both transient retries fail identically.
        for (var attempt = 0; attempt < 3; attempt++)
            server.EnqueueStream(ImageProcessingFailure);
        if (keepsFailing)
        {
            for (var attempt = 0; attempt < 3; attempt++)
                server.EnqueueStream(ImageProcessingFailure);
        }
        else
        {
            server.EnqueueStream(ChatStreamChunk("""{"content":"finished after rebuild"}"""),
                ChatStreamChunk("{}", "stop"));
        }

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "read the file and finish") };

        if (keepsFailing)
        {
            // Only one rebuild: then the error reaches the user.
            // Two rounds of transient retries wait 1 + 2 seconds each.
            await Assert.ThrowsAsync<ProviderStreamException>(
                () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true), seconds: 15));
            Assert.Equal(7, server.Requests.Count);
            return;
        }

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history, streaming: true));

        Assert.Equal("finished after rebuild", response);
        Assert.Equal(5, server.Requests.Count);
        Assert.Equal(server.Requests[1].Json.RootElement.GetProperty("messages").GetRawText(),
            server.Requests[3].Json.RootElement.GetProperty("messages").GetRawText());

        // The rebuilt request carries the tool call as history text, not as tool messages.
        var rebuilt = server.Requests[4].Json.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.DoesNotContain(rebuilt, message => message.GetProperty("role").GetString() == "tool");
        Assert.Contains(rebuilt, message =>
            MessageText(message).Contains("Tool call from prior turn: read") &&
            MessageText(message).Contains("completed tool work"));
    }

    [Fact]
    public async Task ChatWithToolsDoesNotRebuildForImageProcessingFailureBeforeAnyToolCall()
    {
        // With no tool calls yet, a rebuilt request would be identical to the failed one.
        await using var server = new ChatCompletionStub();
        for (var attempt = 0; attempt < 3; attempt++)
            server.EnqueueStream(ImageProcessingFailure);

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        await Assert.ThrowsAsync<ProviderStreamException>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task ChatWithToolsStopsAfterBoundedStreamRetriesAndRetainsFinalError()
    {
        await using var server = new ChatCompletionStub();
        for (var attempt = 1; attempt <= 3; attempt++)
            server.EnqueueStream(OpenRouterErrorResponse(503, $"Unavailable on attempt {attempt}", "provider_unavailable"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var exception = await Assert.ThrowsAsync<ProviderStreamException>(
            () => WithTimeout(client.ChatWithToolsAsync(history, streaming: true)));

        Assert.Equal(3, server.Requests.Count);
        Assert.Contains("Unavailable on attempt 3", AgentErrorFormatter.ToUserMessage(exception));
        Assert.Contains("Unavailable on attempt 3", ChatResponseParsing.TryReadRawResponse(exception));
        Assert.Single(history);
    }

    [Fact]
    public async Task ChatWithToolsKeepsCompletedToolProgressWhenStreamFails()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "progress.txt");
        await File.WriteAllTextAsync(file, "completed tool work");

        await using var server = new ChatCompletionStub();
        var toolDelta = JsonSerializer.Serialize(new
        {
            tool_calls = new[] { new
            {
                index = 0, id = "call_read", type = "function",
                function = new { name = "read", arguments = JsonSerializer.Serialize(new { path = file }) }
            } }
        });
        server.EnqueueStream(ChatStreamChunk(toolDelta), ChatStreamChunk("{}", "tool_calls"));
        // A fully received tool call in a failed completion must not execute.
        server.EnqueueStream(ChatStreamChunk(toolDelta),
            OpenRouterErrorResponse(502, "Provider disconnected", "provider_unavailable"));
        server.EnqueueStream(ChatStreamChunk("""{"content":"finished after recovery"}"""),
            ChatStreamChunk("{}", "stop"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()), ["read"]);
        var history = new List<ChatMessage> { new("user", "read the file and finish") };

        var (response, _) = await WithTimeout(client.ChatWithToolsAsync(history, streaming: true));

        Assert.Equal("finished after recovery", response);
        Assert.Equal(3, server.Requests.Count);
        var retryMessages = server.Requests[2].Json.RootElement.GetProperty("messages");
        Assert.Equal(server.Requests[1].Json.RootElement.GetProperty("messages").GetRawText(),
            retryMessages.GetRawText());
        Assert.Contains(retryMessages.EnumerateArray(), message =>
            message.GetProperty("role").GetString() == "tool" &&
            MessageText(message).Contains("completed tool work"));
        Assert.Single(history, message => message.ToolCalls.Any(call => call.Name == "read"));
        Assert.Single(history, message => message.Role == "tool");
    }

    [Fact]
    public async Task ChatStreamingHandlesMultilineEventsCommentsAndUsage()
    {
        await using var server = new ChatCompletionStub();
        var chunk = ChatStreamChunk("""{"content":"Hello æøå"}""");
        var eventData = string.Join("\r\n", chunk.Split('\n').Select(line => $"data: {line}"));
        server.EnqueueEventStream(": keep-alive\r\n\r\nevent: message\r\n" + eventData + "\r\n\r\n" +
            "data: " + ChatStreamChunk("{}", "stop").Replace("\n", "") + "\r\n\r\n" +
            "data: {\"id\":\"chatcmpl-test\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"test-model\",\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\r\n\r\n" +
            "data: [DONE]\r\n\r\ndata: ignored after done\r\n\r\n");

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var (response, tokens) = await WithTimeout(client.ChatStreamingAsync([new("user", "hello")]));

        Assert.Equal("Hello æøå", response);
        Assert.Equal(15, tokens);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ChatAsyncRetriesLmStudioEngineFetchFailure()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(400, """{"error":"Engine protocol predict request failed: fetch failed"}""");
        server.Enqueue(ChatResponse("""{"role":"assistant","content":"recovered after reload"}"""));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var (response, _) = await WithTimeout(client.ChatAsync(history));

        Assert.Equal("recovered after reload", response);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task ChatAsyncSurfacesEmbeddedOpenRouterErrorDetails()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(200, OpenRouterErrorResponse(
            402,
            "Insufficient credits for this request",
            "payment_required"));

        var client = new AgentClient(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage> { new("user", "continue") };

        var exception = await Assert.ThrowsAsync<System.ClientModel.ClientResultException>(
            () => WithTimeout(client.ChatAsync(history)));

        var userMessage = AgentErrorFormatter.ToUserMessage(exception);
        Assert.Contains("billing or quota", userMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Insufficient credits", userMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Unknown ChatFinishReason", userMessage, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task GoalEvaluatorUsesSeparateToolFreeRequestAndParsesVerdict()
    {
        await using var server = new ChatCompletionStub();
        server.Enqueue(ChatResponse("""
            {"role":"assistant","content":"{\"verdict\":\"met\",\"reason\":\"The focused test output reports twelve passing tests.\"}"}
            """));

        var evaluator = new GoalEvaluator(TestConfig(server.BaseUrl, ConfiguredDefaultModel()));
        var history = new List<ChatMessage>
        {
            new("user", "Run the focused tests."),
            new("assistant", "Tool call from prior turn: bash\nResult:\nPassed: 12")
        };

        var evaluation = await WithTimeout(evaluator.EvaluateAsync(
            "All focused tests pass.",
            history));

        Assert.Equal(GoalVerdict.Met, evaluation.Verdict);
        Assert.Contains("twelve passing tests", evaluation.Reason);

        var request = server.Requests.Single().Json.RootElement;
        Assert.False(request.TryGetProperty("tools", out _));
        var messages = request.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(messages, message =>
            message.GetProperty("role").GetString() == "system" &&
            MessageText(message).Contains("strict completion-condition evaluator", StringComparison.Ordinal));
        Assert.Contains(messages, message =>
            message.GetProperty("role").GetString() == "user" &&
            MessageText(message).Contains("All focused tests pass.", StringComparison.Ordinal) &&
            MessageText(message).Contains("Passed: 12", StringComparison.Ordinal));
    }

    private static AgentConfig TestConfig(string baseUrl, string model)
    {
        return new AgentConfig
        {
            BaseUrl = baseUrl,
            ApiKey = "test-key",
            Model = model,
            ThinkingEnabled = false
        };
    }

    private static string ConfiguredDefaultModel()
    {
        var config = AgentConfig.Load();
        return config.Profiles.TryGetValue("default", out var profile) && !string.IsNullOrWhiteSpace(profile.Model)
            ? profile.Model
            : config.Model;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, int seconds = 5)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds)));
        if (completed != task)
            throw new TimeoutException("Agent client call did not complete.");

        return await task;
    }

    private static string ChatResponse(
        string messageJson,
        string finishReason = "stop",
        int promptTokens = 123,
        int completionTokens = 123)
    {
        return $$"""
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "message": {{messageJson}},
                  "finish_reason": "{{finishReason}}"
                }
              ],
              "usage": {
                "prompt_tokens": {{promptTokens}},
                "completion_tokens": {{completionTokens}},
                "total_tokens": {{promptTokens + completionTokens}}
              }
            }
            """;
    }

    private static string JsonString(string value) => JsonEncodedText.Encode(value).ToString();

    private static string ChatStreamChunk(string deltaJson, string? finishReason = null)
    {
        var serializedFinishReason = finishReason is null ? "null" : JsonSerializer.Serialize(finishReason);
        return $$"""
            {
              "id": "chatcmpl-test",
              "object": "chat.completion.chunk",
              "created": 1,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "delta": {{deltaJson}},
                  "finish_reason": {{serializedFinishReason}}
                }
              ]
            }
            """.ReplaceLineEndings("\n"); // SSE treats a bare '\r' as a line break; keep events stable on CRLF checkouts.
    }

    private static string OpenRouterErrorResponse(int code, string message, string errorType)
    {
        return $$"""
            {
              "id": "chatcmpl-error",
              "object": "chat.completion",
              "created": 1,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "message": {"role":"assistant","content":"partial output"},
                  "finish_reason": "error",
                  "error": {
                    "code": {{code}},
                    "message": "{{message}}",
                    "metadata": {"error_type":"{{errorType}}"}
                  }
                }
              ]
            }
            """;
    }

    private static string MessageText(JsonElement message)
    {
        var content = message.GetProperty("content");
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";

        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var text))
                    sb.Append(text.GetString());
            }
            return sb.ToString();
        }

        return content.ToString();
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sif-agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string CaptureConsoleOutput(Action action)
    {
        var original = AnsiConsole.Console;
        using var writer = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });

        try
        {
            action();
            return StripAnsi(writer.ToString());
        }
        finally
        {
            AnsiConsole.Console = original;
        }
    }

    private static async Task<(T Result, string Output)> CaptureConsoleOutputAsync<T>(Func<Task<T>> action)
    {
        var original = AnsiConsole.Console;
        using var writer = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });

        try
        {
            var result = await action();
            return (result, StripAnsi(writer.ToString()));
        }
        finally
        {
            AnsiConsole.Console = original;
        }
    }

    private static string StripAnsi(string text) =>
        Regex.Replace(text, "\u001B\\[[0-?]*[ -/]*[@-~]", "");

    private sealed class ChatCompletionStub : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Queue<StubResponse> _responses = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }
        public List<CapturedRequest> Requests { get; } = new();

        public ChatCompletionStub()
        {
            var port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(ListenAsync);
        }

        public void Enqueue(string responseJson)
        {
            Enqueue(responseJson.Contains("\"error\"", StringComparison.Ordinal) ? 500 : 200, responseJson);
        }

        public void Enqueue(int statusCode, string responseJson)
        {
            _responses.Enqueue(new StubResponse(statusCode, responseJson, "application/json"));
        }

        public void EnqueueStream(params string[] responseJsonChunks)
        {
            var body = string.Join("", responseJsonChunks.Select(chunk =>
                $"data: {chunk.Replace("\r", "").Replace("\n", "")}\n\n")) + "data: [DONE]\n\n";
            EnqueueEventStream(body);
        }

        public void EnqueueEventStream(string body)
        {
            _responses.Enqueue(new StubResponse(200, body, "text/event-stream"));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();

            try { await _loop; }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }

            _listener.Close();
            _cts.Dispose();
        }

        private async Task ListenAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var context = await _listener.GetContextAsync();
                    await HandleAsync(context);
                }
            }
            catch (HttpListenerException) when (_cts.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding))
                body = await reader.ReadToEndAsync();

            Requests.Add(new CapturedRequest(
                context.Request.Url?.AbsolutePath ?? "",
                JsonDocument.Parse(body),
                context.Request.Headers["Authorization"]));

            var response = _responses.Count > 0
                ? _responses.Dequeue()
                : new StubResponse(500, """{"error":{"message":"No stub response queued"}}""", "application/json");

            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.ContentType;

            var bytes = Encoding.UTF8.GetBytes(response.Body);
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }

        private static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }

    private sealed record CapturedRequest(string Path, JsonDocument Json, string? Authorization);
    private sealed record StubResponse(int StatusCode, string Body, string ContentType);
}
