using System.ClientModel;
using System.ClientModel.Primitives;
#pragma warning disable OPENAI001
using System.Text;
using System.Text.Json;
using OpenAI;
using Spectre.Console;
using sif.agent.Services;

namespace sif.agent;

/// <summary>
/// Compacts the conversation history before the next request when needed.
/// <paramref name="force"/> compacts regardless of thresholds, e.g. after the
/// provider reported a full context window. Returns true if history was replaced.
/// </summary>
internal delegate Task<bool> HistoryCompaction(bool force, CancellationToken cancellationToken);

/// <summary>
/// Client wrapping the OpenAI SDK for chat completions.
/// Supports lazy tool calling for native tools and MCP tools.
/// </summary>
internal class AgentClient
{
    private const int MaxTransientModelRetries = 2;
    private const double ConservativeCharactersPerToken = 3;
    private const double HistoricalCharactersPerToken = 4;
    private const int DefaultOutputReservePercent = 15;
    private const int MinimumOutputReserveTokens = 4096;
    private const int MaximumOutputReserveTokens = 32768;
    private const string ToolParseRetryInstruction =
        "The previous completion was rejected because the tool call was malformed. Retry once. " +
        "If you need a tool, call the provided function directly with a valid JSON object for arguments. " +
        "Do not emit XML, <tool_call>, <function>, or <parameter> tags.";
    private const string CompactionContinueInstruction =
        "The conversation history was compacted while you were working on the current task. " +
        "The task is not finished: continue from the most recent tool results above without repeating completed steps. " +
        "Do not restart the task or stop to summarize progress.";

    /// <summary>Share of the automatic compaction limit at which the model is told to note its progress.</summary>
    internal const double CompactionWarningLevel = 0.7;
    private readonly OpenAI.Chat.ChatClient _chatClient;
    private readonly HashSet<string> _availableLocalTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeLocalTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<OpenAI.Chat.ChatTool> _mcpTools = new();
    private readonly HashSet<string> _activeMcpTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly McpService? _mcpService;
    private readonly bool _thinkingEnabled;
    private readonly string _modelName;
    private readonly bool _isOModel;
    private readonly float? _temperature;
    private readonly int? _maxTokens;
    // Read at use time: the detected context length is refreshed after the
    // client is created (startup probe, profile switch).
    private readonly AgentConfig _config;
    private bool _compactionRequiresReasoning;
    private bool _compactionWarningSent;

    /// <summary>
    /// Set once the provider has refused image input for this model; images are
    /// then left out of every request to it. A new client (another model) resets it.
    /// </summary>
    private bool _imageInputRejected;

    /// <summary>Most images sent in one request; older ones are left out as text notes.</summary>
    internal const int MaxImagesPerRequest = 8;

    public ModelRequestSnapshot? LastRequestSnapshot { get; private set; }

    /// <summary>
    /// Prompt tokens the provider reported for the most recent request.
    /// </summary>
    public int? LastPromptTokens { get; private set; }

    /// <summary>
    /// Characters per token measured from the provider's reported prompt usage.
    /// Null until a response with usage has been received.
    /// </summary>
    public double? ObservedCharactersPerToken { get; private set; }

    /// <summary>
    /// Context window learned from a request that exhausted it. Takes precedence
    /// over the advertised context length, which can describe the model file
    /// rather than the loaded instance.
    /// </summary>
    public int? LearnedContextLength { get; private set; }

    public void ClearLastRequestSnapshot() => LastRequestSnapshot = null;

    public AgentClient(AgentConfig config, string[]? enabledTools = null, McpService? mcpService = null)
    {
        var endpoint = NormalizeChatEndpoint(config.BaseUrl);
        var apiKey = string.IsNullOrEmpty(config.ApiKey) ? "" : config.ApiKey;

        OpenAIClient openAIClient;
        var clientOptions = new OpenAI.OpenAIClientOptions();
        clientOptions.AddPolicy(new OpenAICompatibleErrorPolicy(), PipelinePosition.PerCall);
        if (config.ModelTimeoutSeconds is > 0)
            clientOptions.NetworkTimeout = TimeSpan.FromSeconds(config.ModelTimeoutSeconds.Value);

        if (!endpoint.Contains("openai.com", StringComparison.OrdinalIgnoreCase))
        {
            var hasApiKey = !string.IsNullOrWhiteSpace(apiKey);
            var localApiKey = hasApiKey ? apiKey : "not-needed";
            if (!hasApiKey)
                clientOptions.AddPolicy(new RemoveAuthorizationPolicy(), PipelinePosition.BeforeTransport);
            clientOptions.Endpoint = new Uri(endpoint);
            openAIClient = new OpenAIClient(new ApiKeyCredential(localApiKey), clientOptions);
        }
        else
        {
            openAIClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
        }

        _chatClient = openAIClient.GetChatClient(config.Model);
        _modelName = config.Model;
        _thinkingEnabled = config.ThinkingEnabled ?? false;
        _isOModel = _modelName.StartsWith("o1", StringComparison.OrdinalIgnoreCase) ||
                    _modelName.StartsWith("o3", StringComparison.OrdinalIgnoreCase);
        _mcpService = mcpService;
        _temperature = config.Temperature;
        _maxTokens = config.MaxTokens;
        _config = config;

        if (enabledTools?.Length > 0)
        {
            var (active, optional) = GetInitialTools(enabledTools);
            _activeLocalTools.UnionWith(active);
            _availableLocalTools.UnionWith(active);
            _availableLocalTools.UnionWith(optional);
        }
        
        if (_mcpService != null)
            _mcpTools.AddRange(_mcpService.GetTools());
    }

    /// <summary>
    /// OpenAI-compatible servers (LM Studio, llama.cpp, vLLM, Ollama) serve chat
    /// completions under /v1. A base URL given as a bare host:port would post to
    /// /chat/completions, which LM Studio answers with HTTP 200 and an error body,
    /// so add /v1 when the URL has no path. Any explicit path is left as is.
    /// </summary>
    internal static string NormalizeChatEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.AbsolutePath is not ("" or "/") ||
            !string.IsNullOrEmpty(uri.Query))
        {
            return trimmed;
        }

        return trimmed + "/v1";
    }

    private void ApplyThinkingOptions(OpenAI.Chat.ChatCompletionOptions opts)
    {
        if (_temperature.HasValue) opts.Temperature = _temperature;
        if (_maxTokens.HasValue) opts.MaxOutputTokenCount = _maxTokens;

        if (!_thinkingEnabled) return;

        // Only OpenAI o-series models support ReasoningEffortLevel via the SDK.
        // Qwen3.x has thinking enabled by default — no request parameter needed.
        // For other OpenAI-compatible endpoints, we don't send thinking parameters
        // because they may not be supported and can cause API errors.
        if (_isOModel)
        {
            opts.ReasoningEffortLevel = OpenAI.Chat.ChatReasoningEffortLevel.High;
        }
    }

    /// <summary>
    /// Estimate the history size in tokens for comparison with the compaction
    /// threshold. Uses the ratio measured from provider usage once available;
    /// before the first response, keeps the historical chars/4 estimate.
    /// </summary>
    internal int EstimateHistoryTokens(IReadOnlyList<ChatMessage> history)
    {
        var chars = history.Sum(m => m.ApproximateCharacters);
        return (int)Math.Ceiling(chars / (ObservedCharactersPerToken ?? HistoricalCharactersPerToken));
    }

    /// <summary>
    /// Conservative characters-per-token ratio for request budgeting: the
    /// measured ratio when the provider's usage shows it is denser than 3.
    /// </summary>
    internal double RequestCharactersPerToken => Math.Min(
        ConservativeCharactersPerToken,
        ObservedCharactersPerToken ?? ConservativeCharactersPerToken);

    /// <summary>
    /// Estimate the complete request budget, including tool schemas. Character
    /// counting cannot replace the model tokenizer, so use a deliberately more
    /// conservative ratio than the UI's historical chars/4 display estimate,
    /// and the measured ratio when the provider's usage shows it is denser.
    /// </summary>
    internal ModelRequestBudget EstimateRequestBudget(
        IReadOnlyList<ChatMessage> history,
        int? contextLength)
    {
        var messages = ToRequestSnapshotMessages(history).ToArray();
        var tools = GetCurrentTools()
            .Select(tool => new ModelRequestTool(
                tool.FunctionName,
                tool.FunctionDescription ?? "",
                tool.FunctionParameters?.ToString()))
            .ToArray();

        var snapshot = new ModelRequestSnapshot(
            DateTimeOffset.UtcNow,
            _modelName,
            Streaming: false,
            _temperature,
            _maxTokens,
            _thinkingEnabled && _isOModel ? "high" : null,
            messages,
            tools);

        var inputCharacters = EstimateInputCharacters(snapshot);
        var inputTokens = (int)Math.Ceiling(inputCharacters / RequestCharactersPerToken);
        contextLength = LearnedContextLength ?? contextLength;

        var outputReserve = 0;
        if (_maxTokens is > 0)
        {
            outputReserve = _maxTokens.Value;
        }
        else if (contextLength is > 0)
        {
            outputReserve = Math.Clamp(
                contextLength.Value * DefaultOutputReservePercent / 100,
                MinimumOutputReserveTokens,
                MaximumOutputReserveTokens);
        }

        return new ModelRequestBudget(inputCharacters, inputTokens, outputReserve, contextLength);
    }

    private static int EstimateInputCharacters(ModelRequestSnapshot snapshot)
    {
        // Account for role markers and chat-template framing that are not present
        // in message content or JSON schemas themselves.
        var framingCharacters = (snapshot.Messages.Count * 24) + (snapshot.Tools.Count * 48);
        return snapshot.ApproximateInputCharacters + framingCharacters;
    }

    /// <summary>
    /// Calibrate token estimates against the prompt size the provider reported
    /// for the last captured request. Code and escaped JSON often tokenize at
    /// well under 3 characters per token, so a fixed ratio lets the real prompt
    /// overrun the context window before compaction triggers.
    /// </summary>
    private void RecordPromptUsage(int promptTokens)
    {
        if (promptTokens <= 0 || LastRequestSnapshot is null)
            return;

        LastPromptTokens = promptTokens;
        var charactersPerToken = (double)EstimateInputCharacters(LastRequestSnapshot) / promptTokens;
        // Ignore implausible ratios from providers that report usage inaccurately.
        if (charactersPerToken is >= 1 and <= 8)
            ObservedCharactersPerToken = charactersPerToken;
    }

    /// <summary>
    /// finish_reason=length means either the output limit or the context window
    /// was reached. Treat it as a full context window when the total reaches the
    /// known window, or when the output is too short to be a plausible output
    /// limit. Remembers the window size so later budgets use it.
    /// </summary>
    private bool TryRecordContextOverflow(int outputTokens, int totalTokens)
    {
        if (totalTokens <= 0)
            return false;
        if (_maxTokens is > 0 && outputTokens >= _maxTokens.Value)
            return false;

        var knownContextLength = LearnedContextLength ?? _config.DetectedContextLength;
        var reachedKnownContext = knownContextLength is > 0 &&
                                  totalTokens >= (long)knownContextLength.Value * 99 / 100;
        if (!reachedKnownContext && outputTokens >= MinimumOutputReserveTokens)
            return false;

        LearnedContextLength = Math.Min(totalTokens, knownContextLength ?? int.MaxValue);
        return true;
    }

    /// <summary>
    /// Generate a focused summary of arbitrary content using the LLM.
    /// Capped at 4000 characters.
    /// </summary>
    public async Task<string> SummarizeAsync(string content, string focus)
    {
        var systemPrompt = $"Summarize the following content, focusing on {focus}. Be concise but thorough. Limit your response to 4000 characters.";
        var prompt = content.Length > 80000 ? content[..80000] : content;

        var (response, _) = await CompleteAsync(prompt, systemPrompt);
        return response.Length > 4000 ? response[..4000] : response;
    }

    /// <summary>
    /// Send a single prompt (no conversation history, no tools).
    /// Returns (responseText, reasoningText).
    /// </summary>
    public async Task<(string Response, string Reasoning)> CompleteAsync(
        string prompt,
        string? systemPrompt = null,
        CancellationToken cancellationToken = default)
        => await CompleteAsyncCore(
            prompt,
            systemPrompt,
            options => ApplyThinkingOptions(options),
            cancellationToken);

    /// <summary>
    /// Complete a compaction summary with bounded output and minimal reasoning.
    /// Compaction can require many sequential requests, so inheriting the normal
    /// model's thinking mode and provider-default output budget makes it needlessly
    /// slow, especially for local models.
    /// </summary>
    internal async Task<string> CompleteCompactionAsync(
        string prompt,
        string systemPrompt,
        int maxOutputTokens,
        CancellationToken cancellationToken = default)
    {
        if (maxOutputTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));

        var effectiveMaxOutputTokens = _maxTokens is > 0
            ? Math.Min(_maxTokens.Value, maxOutputTokens)
            : maxOutputTokens;
        async Task<string> CompleteSummaryAsync()
        {
            var (response, _) = await CompleteAsyncCore(
                prompt,
                systemPrompt,
                options =>
                {
                    options.MaxOutputTokenCount = effectiveMaxOutputTokens;
                    options.ReasoningEffortLevel = _compactionRequiresReasoning
                        ? OpenAI.Chat.ChatReasoningEffortLevel.Low
                        : OpenAI.Chat.ChatReasoningEffortLevel.None;
                },
                cancellationToken);
            return response;
        }

        try
        {
            return await CompleteSummaryAsync();
        }
        catch (ClientResultException ex) when (
            !cancellationToken.IsCancellationRequested &&
            !_compactionRequiresReasoning &&
            ex.Status == 400 &&
            RequiresReasoning(ex))
        {
            // Some models (including stealth models) cannot disable reasoning.
            // Remember the rejection so subsequent chunks do not repeat it.
            _compactionRequiresReasoning = true;
            AnsiConsole.MarkupLine("[dim]This model requires reasoning; retrying compaction with low reasoning effort.[/]");
            return await CompleteSummaryAsync();
        }
    }

    private static bool RequiresReasoning(ClientResultException ex)
    {
        var detail = ex.Message + "\n" + ChatResponseParsing.TryReadRawResponse(ex);
        return detail.Contains("reasoning", StringComparison.OrdinalIgnoreCase) &&
            (detail.Contains("mandatory", StringComparison.OrdinalIgnoreCase) ||
             detail.Contains("cannot be disabled", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(string Response, string Reasoning)> CompleteAsyncCore(
        string prompt,
        string? systemPrompt,
        Action<OpenAI.Chat.ChatCompletionOptions> configureOptions,
        CancellationToken cancellationToken)
    {
        var messages = new List<OpenAI.Chat.ChatMessage>();

        if (!string.IsNullOrEmpty(systemPrompt))
            messages.Add(OpenAI.Chat.ChatMessage.CreateSystemMessage(systemPrompt));

        messages.Add(OpenAI.Chat.ChatMessage.CreateUserMessage(prompt));

        var opts = new OpenAI.Chat.ChatCompletionOptions();
        configureOptions(opts);
        var result = await CompleteChatWithRecoveryAsync(messages, opts, cancellationToken);

        if (!ChatResponseParsing.HasChoices(result))
            throw new InvalidOperationException("The model server returned an empty response (no choices).");

        string reasoningText = ChatResponseParsing.ExtractReasoningFromRawResponse(result);
        var contentText = ExtractText(result.Value.Content);

        if (string.IsNullOrEmpty(reasoningText))
            reasoningText = ChatResponseParsing.ExtractThinking(contentText);

        return (ChatResponseParsing.StripThinkingTags(contentText), reasoningText);
    }

    /// <summary>
    /// Chat with tool calling support. Loops through tool calls until the model
    /// returns a text response. Returns (responseText, totalTokenCount).
    /// </summary>
    public async Task<(string Response, int TokenCount)> ChatWithToolsAsync(
        List<ChatMessage> history,
        CancellationToken cancellationToken = default,
        Func<IReadOnlyList<string>>? takeSteeringComments = null,
        Action? onHistoryChanged = null,
        bool streaming = false,
        HistoryCompaction? maybeCompact = null,
        Func<double?>? compactionProgress = null)
    {
        var toolCallsAsText = false;
        var messages = ToRequestMessages(history);
        var requestMessages = ToRequestSnapshotMessages(history);
        int totalTokens = 0;
        int totalOutputTokens = 0;
        var totalTime = TimeSpan.Zero;
        var toolTime = TimeSpan.Zero;
        var compactionStats = new CompactionStats();
        int modelCalls = 0;
        int toolCallCount = 0;
        var turnSw = System.Diagnostics.Stopwatch.StartNew();
        var malformedToolCallRetries = 0;
        var emptyResponseRetries = 0;
        var contextOverflowRetries = 0;
        var toolLoopDetector = new ToolLoopDetector();
        var toolLoopNudged = false;

        void RebuildRequestFromHistory()
        {
            messages = ToRequestMessages(history, toolCallsAsText: toolCallsAsText);
            requestMessages = ToRequestSnapshotMessages(history, toolCallsAsText);

            // A request rebuilt mid-task ends on a tool result, or on assistant
            // text when the tool calls are sent as text. After a compaction models
            // then tend to treat the task as done, and some servers reject a
            // trailing assistant message as an unsupported prefill.
            if (history.LastOrDefault(m => m.Role != "system") is { Role: not "user" })
            {
                messages.Add(OpenAI.Chat.ChatMessage.CreateUserMessage(CompactionContinueInstruction));
                requestMessages.Add(new ModelRequestMessage("user", CompactionContinueInstruction));
            }
        }

        while (true)
            {
                // A tool result can make the next request much larger than the
                // first request in this turn. Compact at every request boundary,
                // then rebuild the provider messages from the compacted history.
                if (maybeCompact is not null &&
                    await compactionStats.TrackAsync(maybeCompact, force: false, () => EstimateHistoryTokens(history), cancellationToken))
                    RebuildRequestFromHistory();

                AnsiConsole.Write(new Markup("[dim]Thinking...[/]"));
                var opts = new OpenAI.Chat.ChatCompletionOptions();
                foreach (var tool in GetCurrentTools())
                    opts.Tools.Add(tool);
                ApplyThinkingOptions(opts);
                CaptureRequest(requestMessages, opts.Tools, streaming);

                var sw = System.Diagnostics.Stopwatch.StartNew();
                ClientResult<OpenAI.Chat.ChatCompletion>? result = null;
                StreamedChatCompletion? streamedResult = null;
                try
                {
                    if (streaming)
                        streamedResult = await CompleteChatStreamingWithRecoveryAsync(messages, opts, cancellationToken);
                    else
                        result = await CompleteChatWithRecoveryAsync(messages, opts, cancellationToken);
                }
                catch (ClientResultException ex) when (malformedToolCallRetries == 0 && ChatResponseParsing.IsProviderToolParseError(ex))
                {
                    malformedToolCallRetries++;
                    AnsiConsole.MarkupLine("\n[yellow]Provider rejected a malformed tool call; retrying once with stricter tool-call instructions.[/]");
                    messages.Add(OpenAI.Chat.ChatMessage.CreateSystemMessage(ToolParseRetryInstruction));
                    requestMessages.Add(new ModelRequestMessage("system", ToolParseRetryInstruction));
                    continue;
                }
                catch (ClientResultException ex) when (
                    !toolCallsAsText &&
                    history.Any(message => message.Role == "tool") &&
                    ChatResponseParsing.IsImageProcessingFailure(ex))
                {
                    // The identical request has already been retried. Sending the
                    // tool calls as text for the rest of this turn changes the
                    // prompt, which gets llama-server past the failure.
                    toolCallsAsText = true;
                    AnsiConsole.MarkupLine("\n[yellow]The model server failed to process an image; retrying once with the request rebuilt from history.[/]");
                    RebuildRequestFromHistory();
                    continue;
                }
                finally
                {
                    sw.Stop();
                    totalTime += sw.Elapsed;
                    modelCalls++;
                    AnsiConsole.MarkupLine($"\n[dim]⏱ model round {modelCalls}: {FormatDuration(sw.Elapsed)}[/]");
                }

                var inputAndOutputTokens = streamedResult?.TotalTokenCount ?? result!.Value.Usage?.TotalTokenCount ?? 0;
                var generatedTokens = streamedResult?.OutputTokenCount ?? result!.Value.Usage?.OutputTokenCount ?? 0;
                var promptTokens = streamedResult?.InputTokenCount ?? result!.Value.Usage?.InputTokenCount ?? 0;
                RecordPromptUsage(promptTokens > 0 ? promptTokens : inputAndOutputTokens - generatedTokens);
                totalTokens += inputAndOutputTokens;
                totalOutputTokens += generatedTokens;

                // Guard against a degenerate completion with an empty `choices` array.
                // The SDK's flattened accessors (.Content, .ToolCalls, …) dereference
                // Choices[0] and would throw ArgumentOutOfRangeException. Retry once for
                // a transient empty response, then surface a clear error.
                if (result is not null && !ChatResponseParsing.HasChoices(result))
                {
                    if (emptyResponseRetries == 0)
                    {
                        emptyResponseRetries++;
                        AnsiConsole.MarkupLine("\n[yellow]Model returned an empty response (no choices); retrying once.[/]");
                        continue;
                    }
                    throw new InvalidOperationException(
                        "The model server returned an empty response (no choices) after a retry. " +
                        "This usually means the local model failed to generate output; try again or check the server logs.");
                }

                // Extract reasoning from the raw response (vLLM/Qwen) or from content tags
                string reasoningText = result is null ? "" : ChatResponseParsing.ExtractReasoningFromRawResponse(result);
                var contentText = streamedResult?.Content ?? ExtractText(result!.Value.Content);
                var finishReason = streamedResult?.FinishReason ?? ChatResponseParsing.ExtractFinishReason(result!);

                if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
                {
                    // Retrying the same request would overflow again, so only retry
                    // once the history has actually been compacted.
                    if (contextOverflowRetries == 0 &&
                        maybeCompact is not null &&
                        TryRecordContextOverflow(generatedTokens, inputAndOutputTokens))
                    {
                        contextOverflowRetries++;
                        AnsiConsole.MarkupLine($"\n[yellow]The context window is full ({inputAndOutputTokens:N0} tokens); compacting history and retrying.[/]");
                        if (await compactionStats.TrackAsync(maybeCompact, force: true, () => EstimateHistoryTokens(history), cancellationToken))
                        {
                            RebuildRequestFromHistory();
                            continue;
                        }
                    }

                    throw new InvalidOperationException(BuildLengthLimitMessage(generatedTokens, inputAndOutputTokens));
                }

                // Only back-to-back overflows abort the turn. Once a compacted
                // request completes, a later overflow in a long turn may compact again.
                contextOverflowRetries = 0;

                // Fall back to extracting thinking tags from content if no separate reasoning field
                if (string.IsNullOrEmpty(reasoningText))
                    reasoningText = ChatResponseParsing.ExtractThinking(contentText);

                // Show reasoning/thinking before tool calls or final response
                if (!string.IsNullOrEmpty(reasoningText))
                {
                    AnsiConsole.MarkupLine("\n[dim]Thinking:[/]");
                    foreach (var line in reasoningText.Trim().Split('\n'))
                        AnsiConsole.MarkupLine("[dim]  " + line.EscapeMarkup() + "[/]");
                    AnsiConsole.MarkupLine("");
                }

                // Check if the model wants to call tools
                var responseToolCalls = streamedResult?.ToolCalls ?? result!.Value.ToolCalls;
                if (responseToolCalls.Count > 0)
                {
                    var toolCalls = responseToolCalls
                        .Select(NormalizeToolCall)
                        .ToList();

                    // Text next to the calls often holds the model's findings and plan.
                    var callText = ChatResponseParsing.StripThinkingTags(contentText).Trim();
                    if (callText.Length > 0)
                    {
                        AnsiConsole.WriteLine();
                        await UiService.DisplayMarkdown(callText);
                    }

                    var callMessage = new ChatMessage(
                        "assistant",
                        callText,
                        toolCalls: toolCalls.Select(call => new ModelRequestToolCall(
                            call.ToolCall.Id,
                            call.ToolCall.FunctionName,
                            call.ArgumentsJson)).ToArray());
                    messages.Add(ToRequestMessage(callMessage, includeImages: false));
                    requestMessages.Add(ToRequestSnapshotMessage(callMessage));

                    ToolLoop? detectedToolLoop = null;
                    var toolImages = new List<ChatImage>();
                    for (var toolIndex = 0; toolIndex < toolCalls.Count; toolIndex++)
                    {
                        var normalizedCall = toolCalls[toolIndex];
                        var toolCall = normalizedCall.ToolCall;
                        var toolName = toolCall.FunctionName;
                        var argsJson = normalizedCall.ArgumentsJson;

                        var preview = argsJson.Length > 80 ? argsJson.Substring(0, 80) + "..." : argsJson;
                        // A streamed call was announced by name before its arguments arrived.
                        var announced = streamedResult?.ToolCallAnnouncements.ElementAtOrDefault(toolIndex) == true;
                        AnsiConsole.MarkupLine(ToolCallDisplay.ToMarkup(announced ? "→ " : "\nTool: ", toolName, argsJson));

                        SessionFeed.RunningTool(toolName, argsJson);
                        var toolSw = System.Diagnostics.Stopwatch.StartNew();
                        string toolResult;
                        try
                        {
                            if (toolName == "tool_catalog")
                            {
                                toolResult = RunToolCatalog(argsJson);
                            }
                            else if (toolName == "ctx_summarize")
                            {
                                toolResult = await RunContextSummarize(argsJson);
                            }
                            else if (IsLocalTool(toolName))
                            {
                                var output = await ToolRegistry.ExecuteWithImagesAsync(toolName, argsJson, cancellationToken);
                                toolResult = output.Text;
                                toolImages.AddRange(output.Images);
                            }
                            else if (_mcpService != null)
                            {
                                // A call without enabling the tool first is a guess at its
                                // parameters; include the schema from now on.
                                if (_mcpTools.Any(tool => tool.FunctionName.Equals(toolName, StringComparison.OrdinalIgnoreCase)))
                                    _activeMcpTools.Add(toolName);
                                var output = await _mcpService.ExecuteToolAsync(toolName, argsJson);
                                toolResult = output.Text;
                                toolImages.AddRange(output.Images);
                            }
                            else
                            {
                                toolResult = $"Error: Tool '{toolName}' not found.";
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            AnsiConsole.WriteException(ex);

                            var msgChars = messages.Sum(m => m.GetType().GetProperty("Content")?.GetValue(m)?.ToString()?.Length ?? 0);
                            var ctxEntries = ContextStore.ListEntries();
                            var storedChars = ctxEntries.Sum(e => e.Length);
                            var contextInfo = $"messages: ~{msgChars / 4:N0} tokens ({msgChars:N0} chars), stored: {ctxEntries.Count:N0} entries ({storedChars:N0} chars)";

                            var debugPath = DebugLog.Save(
                                $"tool:{toolName}", ex,
                                $"args: {preview}\n{contextInfo}");

                            toolResult = $"Error in tool '{toolName}': {ex.Message}";
                            toolResult += $"\n\nFull debug info saved to: {debugPath}";
                            AnsiConsole.MarkupLine($"[red]Exception in {toolName}:[/] {ex.Message.EscapeMarkup()}");
                            AnsiConsole.MarkupLine($"[dim]Debug saved to {debugPath.EscapeMarkup()}[/]");
                        }

                        toolSw.Stop();
                        toolTime += toolSw.Elapsed;
                        toolCallCount++;

                        // Compare raw results: stored large results get a fresh
                        // context id each time and would never look repeated.
                        detectedToolLoop = toolLoopDetector.Record(toolName, argsJson, toolResult) ?? detectedToolLoop;

                        if (!string.IsNullOrEmpty(normalizedCall.Warning))
                            toolResult = normalizedCall.Warning + "\n\n" + toolResult;

                        if (!IsContextTool(toolName) && toolResult.Length > ContextStore.AutoStoreThreshold)
                        {
                            var originalResult = toolResult;
                            toolResult = ContextStore.StoreAndDescribe($"{toolName} {preview}", toolResult);
                            // Also generate a summary automatically to help the LLM understand the stored content
                            AnsiConsole.MarkupLine("[dim]Summarizing stored content...[/]");
                            var summary = await SummarizeAsync(originalResult, "the most important facts, values, and structure");
                            toolResult += $"\n\nSummary:\n{summary}";
                        }

                        // Display tool result
                        if (toolResult.Length > 8000)
                            AnsiConsole.MarkupLine($"[dim]Result ({FormatDuration(toolSw.Elapsed)}): {toolResult.Substring(0, 8000).EscapeMarkup()}... (truncated)[/]");
                        else
                            AnsiConsole.MarkupLine($"[dim]Result ({FormatDuration(toolSw.Elapsed)}): {toolResult.EscapeMarkup()}[/]");

                        // Truncate long results for the model
                        if (toolResult.Length > 120000)
                            toolResult = toolResult.Substring(0, 120000) + "\n... (truncated)";

                        messages.Add(OpenAI.Chat.ChatMessage.CreateToolMessage(toolCall.Id, toolResult));
                        requestMessages.Add(new ModelRequestMessage("tool", toolResult, toolCall.Id));

                        // Persist the calls with their first result, so cancelling
                        // before any tool finishes leaves nothing behind.
                        if (toolIndex == 0)
                            history.Add(callMessage);
                        history.Add(new ChatMessage("tool", toolResult, toolCall.Id));
                        onHistoryChanged?.Invoke();
                    }

                    // Tool messages can carry only text, and must directly follow the
                    // assistant message that made the calls. Images the tools returned
                    // go after all of them, in one user message.
                    if (toolImages.Count > 0)
                    {
                        var imageMessage = new ChatMessage("user", BuildToolImagesMessage(toolImages), images: toolImages);
                        history.Add(imageMessage);
                        onHistoryChanged?.Invoke();
                        messages.Add(ToRequestMessage(imageMessage, includeImages: !_imageInputRejected));
                        requestMessages.Add(ToRequestSnapshotMessage(imageMessage));
                    }

                    // Sent with the request but kept out of history: compaction retains
                    // the newest user message as the active task, and that must stay the
                    // user's own. The notes the model writes in reply are what is kept.
                    if (TakeCompactionWarning(compactionProgress?.Invoke()) is { } compactionWarning)
                    {
                        AnsiConsole.MarkupLine("\n[dim]Compaction is approaching; asking the model to note its progress.[/]");
                        messages.Add(OpenAI.Chat.ChatMessage.CreateUserMessage(compactionWarning));
                        requestMessages.Add(new ModelRequestMessage("user", compactionWarning));
                    }

                    if (takeSteeringComments?.Invoke() is { Count: > 0 } steeringComments)
                    {
                        foreach (var comment in steeringComments)
                        {
                            var steeringMessage = $"User steering comment: {comment}";
                            history.Add(new ChatMessage("user", steeringMessage));
                            onHistoryChanged?.Invoke();
                            messages.Add(OpenAI.Chat.ChatMessage.CreateUserMessage(steeringMessage));
                            requestMessages.Add(new ModelRequestMessage("user", steeringMessage));
                        }
                    }

                    if (detectedToolLoop is not null)
                    {
                        // Nudge once; if the model keeps repeating itself after
                        // that, stop the turn with its progress kept in history.
                        if (toolLoopNudged)
                            throw new ToolLoopDetectedException(detectedToolLoop);

                        toolLoopNudged = true;
                        toolLoopDetector.Reset();
                        var nudge = detectedToolLoop.BuildNudge();
                        AnsiConsole.MarkupLine($"\n[yellow]Loop guard: the model made {detectedToolLoop.Describe().EscapeMarkup()} with an unchanged result; telling it to change approach.[/]");
                        history.Add(new ChatMessage("user", nudge));
                        onHistoryChanged?.Invoke();
                        messages.Add(OpenAI.Chat.ChatMessage.CreateUserMessage(nudge));
                        requestMessages.Add(new ModelRequestMessage("user", nudge));
                    }

                    // Continue the loop to get the next response.
                    continue;
                }

                // Final text response — strip thinking tags if they're in the content
                var cleanContent = ChatResponseParsing.StripThinkingTags(contentText);
                AnsiConsole.WriteLine();
                await UiService.DisplayMarkdown(cleanContent);
                AnsiConsole.WriteLine();
                
                // Display TPS stats
                turnSw.Stop();
                if (totalTime.TotalSeconds > 0 && totalOutputTokens > 0)
                {
                    var tps = totalOutputTokens / totalTime.TotalSeconds;
                    AnsiConsole.MarkupLine($"[dim]⚡ {totalOutputTokens:N0} output tokens in {totalTime.TotalSeconds:F1}s ({tps:F1} tps) | {totalTokens:N0} total tokens[/]");
                    AnsiConsole.MarkupLine($"[dim]⏱ turn {turnSw.Elapsed.TotalSeconds:F1}s | model {totalTime.TotalSeconds:F1}s ({modelCalls} {(modelCalls == 1 ? "call" : "calls")}) | tools {FormatDuration(toolTime)} ({toolCallCount} {(toolCallCount == 1 ? "call" : "calls")})[/]");
                }
                else if (totalTokens > 0)
                {
                    AnsiConsole.MarkupLine($"[dim]📊 {totalTokens:N0} total tokens[/]");
                }
                DisplayCompactionStats(compactionStats);
                
                history.Add(new ChatMessage("assistant", cleanContent));
                onHistoryChanged?.Invoke();
                messages.Add(OpenAI.Chat.ChatMessage.CreateAssistantMessage(cleanContent));

                return (cleanContent, totalTokens);
            }
    }

    /// <summary>Lets the model be warned again, once the history has been compacted.</summary>
    internal void ResetCompactionWarning() => _compactionWarningSent = false;

    /// <summary>
    /// The warning to send at this share of the compaction limit, or null. It is given
    /// once until the history shrinks, and not when compaction is already due.
    /// </summary>
    internal string? TakeCompactionWarning(double? progress)
    {
        if (progress is not { } share)
            return null;

        if (share < CompactionWarningLevel)
        {
            _compactionWarningSent = false;
            return null;
        }

        if (_compactionWarningSent || share >= 1)
            return null;

        _compactionWarningSent = true;
        return $"Sif context notice: this conversation is at {(int)(share * 100)}% of the size at which older messages are " +
               "automatically replaced by a summary. In the same reply as your next tool call, briefly state your key findings, " +
               "decisions, and remaining steps so that they are carried over. Then keep working on the task as normal: " +
               "do not stop, rush, or cut the work short because of this notice. If the task is already finished, give your final answer.";
    }

    private static void DisplayCompactionStats(CompactionStats stats)
    {
        if (stats.Format() is { } line)
            AnsiConsole.MarkupLine($"[dim]♻ {line}[/]");
    }

    internal static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed == TimeSpan.Zero)
            return "0ms";
        if (elapsed.TotalMilliseconds < 1)
            return "<1ms";
        if (elapsed.TotalSeconds < 1)
            return $"{elapsed.TotalMilliseconds:F0}ms";
        return $"{elapsed.TotalSeconds:F1}s";
    }

    /// <summary>
    /// Send a full conversation and get a complete response (no tools).
    /// Returns (responseText, reasoningText) where reasoning is displayed separately.
    /// </summary>
    public async Task<(string Response, string Reasoning)> ChatAsync(
        List<ChatMessage> history,
        CancellationToken cancellationToken = default,
        HistoryCompaction? maybeCompact = null)
    {
        if (maybeCompact is not null)
            _ = await maybeCompact(false, cancellationToken);

        // Some providers reject tool messages in a request that offers no tools.
        var messages = ToRequestMessages(history, toolCallsAsText: true);
        var opts = new OpenAI.Chat.ChatCompletionOptions();
        ApplyThinkingOptions(opts);
        CaptureRequest(ToRequestSnapshotMessages(history, toolCallsAsText: true), opts.Tools, streaming: false);
        var result = await CompleteChatWithRecoveryAsync(messages, opts, cancellationToken);

        if (!ChatResponseParsing.HasChoices(result))
            throw new InvalidOperationException("The model server returned an empty response (no choices).");

        RecordPromptUsage(result.Value.Usage?.InputTokenCount ?? 0);
        string reasoningText = ChatResponseParsing.ExtractReasoningFromRawResponse(result);
        var contentText = ExtractText(result.Value.Content);
        var finishReason = ChatResponseParsing.ExtractFinishReason(result);
        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
        {
            var outputTokens = result.Value.Usage?.OutputTokenCount ?? 0;
            var totalTokens = result.Value.Usage?.TotalTokenCount ?? 0;
            throw new InvalidOperationException(BuildLengthLimitMessage(outputTokens, totalTokens));
        }

        // Fall back to extracting thinking tags from content
        if (string.IsNullOrEmpty(reasoningText))
            reasoningText = ChatResponseParsing.ExtractThinking(contentText);

        return (ChatResponseParsing.StripThinkingTags(contentText), reasoningText);
    }

    /// <summary>
    /// Retries temporary provider and transport failures in place. Keeping the
    /// same request messages is important in tool mode: the model can continue
    /// from tool results it already produced instead of restarting the task.
    /// </summary>
    private async Task<ClientResult<OpenAI.Chat.ChatCompletion>> CompleteChatWithRecoveryAsync(
        IEnumerable<OpenAI.Chat.ChatMessage> messages,
        OpenAI.Chat.ChatCompletionOptions options,
        CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            var request = _imageInputRejected ? WithoutImages(messages).ToList() : messages;
            try
            {
                return await _chatClient.CompleteChatAsync(request, options, cancellationToken);
            }
            catch (ClientResultException ex) when (
                !_imageInputRejected &&
                HasImages(request) &&
                ChatResponseParsing.IsImageInputUnsupported(ex))
            {
                RecordImageInputRejected(ex);
            }
            catch (Exception ex) when (
                !cancellationToken.IsCancellationRequested &&
                retry < MaxTransientModelRetries &&
                ChatResponseParsing.IsTransientModelFailure(ex))
            {
                var attempt = retry + 1;
                var delay = TimeSpan.FromSeconds(attempt);
                var reason = ChatResponseParsing.DescribeTransientModelFailure(ex);
                AnsiConsole.MarkupLine(
                    $"\n[yellow]Temporary model provider failure ({reason.EscapeMarkup()}); " +
                    $"continuing this task in {delay.TotalSeconds:0}s ({attempt}/{MaxTransientModelRetries}).[/]");
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task<StreamedChatCompletion> CompleteChatStreamingWithRecoveryAsync(
        IEnumerable<OpenAI.Chat.ChatMessage> messages,
        OpenAI.Chat.ChatCompletionOptions options,
        CancellationToken cancellationToken)
    {
        var announcedToolCalls = new HashSet<string>(StringComparer.Ordinal);

        for (var retry = 0; ; retry++)
        {
            var request = _imageInputRejected ? WithoutImages(messages).ToList() : messages;
            try
            {
                var content = new StringBuilder();
                var reasoningLoopDetector = new StreamingLoopDetector();
                var contentLoopDetector = StreamingLoopDetector.ForOutput();
                using var progress = new StreamingProgress(AnsiConsole.Console, cancellationToken);
                var taggedContent = new ThinkingTagStreamParser();
                var toolCalls = new Dictionary<int, StreamingToolCallBuilder>();
                var totalTokens = 0;
                var inputTokens = 0;
                var outputTokens = 0;
                var finishReason = "";
                var showedReasoning = false;
                var stream = _chatClient.CompleteChatStreamingAsync(request, options, cancellationToken);

                await foreach (var update in OpenAICompatibleStreaming.ReadAsync(stream, cancellationToken))
                {
                    var reasoningDelta = ChatResponseParsing.ExtractReasoningDelta(update);
                    if (reasoningDelta.Length > 0)
                    {
                        ThrowIfReasoningLoops(reasoningLoopDetector, reasoningDelta);
                        if (_thinkingEnabled)
                        {
                            SessionFeed.Thinking(reasoningDelta);
                            progress.CountVisible(reasoningDelta);
                            progress.BeforeVisibleOutput(leavesLineOpen: true);
                            if (!showedReasoning)
                            {
                                AnsiConsole.MarkupLine("\n[dim]Thinking:[/]");
                                showedReasoning = true;
                            }
                            AnsiConsole.Markup("[dim]" + reasoningDelta.EscapeMarkup() + "[/]");
                        }
                        else
                        {
                            progress.CountHidden(reasoningDelta, "Thinking");
                        }
                    }

                    var contentDelta = ExtractText(update.ContentUpdate);
                    content.Append(contentDelta);
                    foreach (var segment in taggedContent.Append(contentDelta))
                    {
                        if (segment.IsReasoning)
                            ThrowIfReasoningLoops(reasoningLoopDetector, segment.Text);
                        else
                            ThrowIfOutputLoops(contentLoopDetector, segment.Text, "response text");
                        if (!segment.IsReasoning)
                            SessionFeed.Writing(segment.Text);
                        else if (_thinkingEnabled)
                            SessionFeed.Thinking(segment.Text);
                        progress.CountHidden(segment.Text, segment.IsReasoning ? "Thinking" : "Writing response");
                    }

                    var updateFinishReason = ChatResponseParsing.ExtractFinishReasonDelta(update);
                    if (updateFinishReason.Length > 0)
                        finishReason = updateFinishReason;

                    foreach (var toolCallUpdate in update.ToolCallUpdates)
                    {
                        if (!toolCalls.TryGetValue(toolCallUpdate.Index, out var builder))
                        {
                            builder = new StreamingToolCallBuilder();
                            toolCalls.Add(toolCallUpdate.Index, builder);
                        }

                        if (!string.IsNullOrEmpty(toolCallUpdate.ToolCallId))
                            builder.Id = toolCallUpdate.ToolCallId;
                        if (!string.IsNullOrEmpty(toolCallUpdate.FunctionName))
                            builder.FunctionName.Append(toolCallUpdate.FunctionName);

                        var argumentsDelta = toolCallUpdate.FunctionArgumentsUpdate.ToString();
                        builder.Arguments.Append(argumentsDelta);

                        // Function names can arrive in multiple deltas. The first
                        // arguments delta marks the point where the complete name is
                        // available and the call itself has begun streaming.
                        if (!builder.Announced &&
                            argumentsDelta.Length > 0 &&
                            builder.FunctionName.Length > 0)
                        {
                            var announcementKey = $"{toolCallUpdate.Index}:{builder.FunctionName}";
                            if (announcedToolCalls.Add(announcementKey))
                            {
                                progress.BeforeVisibleOutput(leavesLineOpen: false);
                                AnsiConsole.MarkupLine($"\n[dim]Tool: {builder.FunctionName.ToString().EscapeMarkup()}[/]");
                            }
                            builder.Announced = true;
                        }

                        ThrowIfOutputLoops(builder.LoopDetector, argumentsDelta, $"arguments of the {builder.FunctionName} tool call");
                        progress.CountHidden(argumentsDelta, $"Streaming {builder.FunctionName} call");
                    }

                    if (update.Usage is { } usage)
                    {
                        totalTokens = usage.TotalTokenCount;
                        inputTokens = usage.InputTokenCount;
                        outputTokens = usage.OutputTokenCount;
                    }
                }

                foreach (var segment in taggedContent.Complete())
                {
                    if (segment.IsReasoning)
                        ThrowIfReasoningLoops(reasoningLoopDetector, segment.Text);
                }

                if (showedReasoning)
                    AnsiConsole.WriteLine();

                var orderedToolCalls = toolCalls
                    .OrderBy(pair => pair.Key)
                    .ToList();
                var completedToolCalls = orderedToolCalls
                    .Select(pair => OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(
                        pair.Value.Id,
                        pair.Value.FunctionName.ToString(),
                        BinaryData.FromString(pair.Value.Arguments.ToString())))
                    .ToList();

                return new StreamedChatCompletion(
                    content.ToString(),
                    completedToolCalls,
                    orderedToolCalls.Select(pair => pair.Value.Announced).ToArray(),
                    totalTokens,
                    inputTokens,
                    outputTokens,
                    finishReason);
            }
            catch (ClientResultException ex) when (
                !_imageInputRejected &&
                HasImages(request) &&
                ChatResponseParsing.IsImageInputUnsupported(ex))
            {
                RecordImageInputRejected(ex);
            }
            catch (Exception ex) when (
                !cancellationToken.IsCancellationRequested &&
                retry < MaxTransientModelRetries &&
                ChatResponseParsing.IsTransientModelFailure(ex))
            {
                var attempt = retry + 1;
                var delay = TimeSpan.FromSeconds(attempt);
                var reason = ChatResponseParsing.DescribeTransientModelFailure(ex);
                AnsiConsole.MarkupLine(
                    $"\n[yellow]Temporary model provider failure ({reason.EscapeMarkup()}); " +
                    $"continuing this task in {delay.TotalSeconds:0}s ({attempt}/{MaxTransientModelRetries}).[/]");
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Send a full conversation with streaming output.
    /// Returns the full response text and total token count.
    /// </summary>
    public async Task<(string Response, int TokenCount)> ChatStreamingAsync(
        List<ChatMessage> history,
        CancellationToken cancellationToken = default,
        HistoryCompaction? maybeCompact = null)
    {
        try
        {
            return await ChatStreamingCoreAsync(history, cancellationToken, maybeCompact);
        }
        catch (ClientResultException ex) when (
            !_imageInputRejected &&
            history.Any(message => message.Role == "user" && message.Images.Count > 0) &&
            ChatResponseParsing.IsImageInputUnsupported(ex))
        {
            // The provider refuses the request before streaming any output.
            RecordImageInputRejected(ex);
            return await ChatStreamingCoreAsync(history, cancellationToken, maybeCompact: null);
        }
    }

    private async Task<(string Response, int TokenCount)> ChatStreamingCoreAsync(
        List<ChatMessage> history,
        CancellationToken cancellationToken,
        HistoryCompaction? maybeCompact)
    {
        var compactionStats = new CompactionStats();
        if (maybeCompact is not null)
            _ = await compactionStats.TrackAsync(maybeCompact, force: false, () => EstimateHistoryTokens(history), cancellationToken);

        // Some providers reject tool messages in a request that offers no tools.
        var messages = ToRequestMessages(history, toolCallsAsText: true);
        var opts = new OpenAI.Chat.ChatCompletionOptions();
        ApplyThinkingOptions(opts);
        CaptureRequest(ToRequestSnapshotMessages(history, toolCallsAsText: true), opts.Tools, streaming: true);
        var stream = _chatClient.CompleteChatStreamingAsync(messages, opts, cancellationToken);

        var sb = new StringBuilder();
        int totalTokens = 0;
        int outputTokens = 0;
        var displayedSection = StreamDisplaySection.None;
        var taggedContent = new ThinkingTagStreamParser();
        var reasoningLoopDetector = new StreamingLoopDetector();
        var contentLoopDetector = StreamingLoopDetector.ForOutput();
        using var progress = new StreamingProgress(AnsiConsole.Console, cancellationToken);
        var finishReason = "";
        var sw = System.Diagnostics.Stopwatch.StartNew();

        void DisplayReasoning(string text)
        {
            if (text.Length == 0)
                return;

            ThrowIfReasoningLoops(reasoningLoopDetector, text);

            if (!_thinkingEnabled)
            {
                progress.CountHidden(text, "Thinking");
                return;
            }

            SessionFeed.Thinking(text);
            progress.CountVisible(text);
            progress.BeforeVisibleOutput(leavesLineOpen: true);
            if (displayedSection != StreamDisplaySection.Reasoning)
            {
                AnsiConsole.MarkupLine(displayedSection == StreamDisplaySection.None
                    ? "\n[dim]Thinking:[/]"
                    : "\n\n[dim]Thinking:[/]");
                displayedSection = StreamDisplaySection.Reasoning;
            }

            AnsiConsole.Markup("[dim]" + text.EscapeMarkup() + "[/]");
        }

        void DisplayAnswer(string text)
        {
            if (text.Length == 0)
                return;

            ThrowIfOutputLoops(contentLoopDetector, text, "response text");
            SessionFeed.Writing(text);
            progress.CountVisible(text);
            progress.BeforeVisibleOutput(leavesLineOpen: true);
            if (displayedSection == StreamDisplaySection.Reasoning)
                AnsiConsole.MarkupLine("\n\n[green]Answer:[/]");

            displayedSection = StreamDisplaySection.Answer;
            sb.Append(text);
            AnsiConsole.Markup(text.EscapeMarkup());
        }

        void DisplayTaggedSegments(IReadOnlyList<StreamTextSegment> segments)
        {
            foreach (var segment in segments)
            {
                if (segment.IsReasoning)
                    DisplayReasoning(segment.Text);
                else
                    DisplayAnswer(segment.Text);
            }
        }

        await foreach (var update in OpenAICompatibleStreaming.ReadAsync(stream, cancellationToken))
        {
            var reasoningDelta = ChatResponseParsing.ExtractReasoningDelta(update);
            if (reasoningDelta.Length > 0)
                DisplayReasoning(reasoningDelta);

            if (update.ContentUpdate is not null)
            {
                var text = ExtractText(update.ContentUpdate);
                if (text.Length > 0)
                    DisplayTaggedSegments(taggedContent.Append(text));
            }

            if (update.Usage is { } usage)
            {
                totalTokens = usage.TotalTokenCount;
                outputTokens = usage.OutputTokenCount;
                RecordPromptUsage(usage.InputTokenCount);
            }

            var updateFinishReason = ChatResponseParsing.ExtractFinishReasonDelta(update);
            if (updateFinishReason.Length > 0)
                finishReason = updateFinishReason;
        }
        DisplayTaggedSegments(taggedContent.Complete());
        sw.Stop();

        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(BuildLengthLimitMessage(outputTokens, totalTokens));
        }

        AnsiConsole.WriteLine();
        if (sw.Elapsed.TotalSeconds > 0 && outputTokens > 0)
        {
            var tps = outputTokens / sw.Elapsed.TotalSeconds;
            AnsiConsole.MarkupLine($"[dim]⚡ {outputTokens:N0} output tokens in {sw.Elapsed.TotalSeconds:F1}s ({tps:F1} tps) | {totalTokens:N0} total tokens[/]");
        }
        else if (totalTokens > 0)
        {
            AnsiConsole.MarkupLine($"[dim]📊 {totalTokens:N0} total tokens[/]");
        }
        DisplayCompactionStats(compactionStats);

        return (sb.ToString(), totalTokens);
    }

    private string BuildLengthLimitMessage(int outputTokens, int totalTokens)
    {
        var usage = outputTokens > 0
            ? $" after {outputTokens:N0} output tokens" +
              (totalTokens > 0 ? $" ({totalTokens:N0} total tokens)" : "")
            : "";
        var configuredLimit = _maxTokens is > 0
            ? $" The configured maximum output is {_maxTokens.Value:N0} tokens."
            : " No maximum output value was sent, so the provider default applies.";

        return $"The model response was truncated: the provider stopped with finish_reason=length{usage}. " +
               "This can mean either that the output-token limit was reached or that the input plus generated output exhausted the context window." +
               configuredLimit +
               " Reduce/compact the conversation or raise the relevant provider limit before continuing.";
    }

    private static void ThrowIfReasoningLoops(StreamingLoopDetector detector, string text)
    {
        if (detector.Append(text) is { } repetition)
            throw new GenerationLoopDetectedException(repetition, "reasoning stream");
    }

    private static void ThrowIfOutputLoops(StreamingLoopDetector detector, string text, string source)
    {
        if (detector.Append(text) is { } repetition)
            throw new GenerationLoopDetectedException(repetition, source);
    }

    private enum StreamDisplaySection
    {
        None,
        Reasoning,
        Answer,
    }

    private List<OpenAI.Chat.ChatTool> GetCurrentTools()
    {
        var visible = new HashSet<string>(_activeLocalTools, StringComparer.OrdinalIgnoreCase);
        var inactiveMcpTools = _mcpTools.Where(tool => !_activeMcpTools.Contains(tool.FunctionName)).ToList();
        if (inactiveMcpTools.Count > 0 ||
            _availableLocalTools.Except(_activeLocalTools, StringComparer.OrdinalIgnoreCase).Any())
            visible.Add("tool_catalog");

        var tools = ToolRegistry.GetTools(visible.ToArray());

        // Full MCP schemas can take thousands of tokens in every request, so list
        // the tools briefly and send a schema only once the model enables its tool.
        if (inactiveMcpTools.Count > 0)
        {
            var index = tools.FindIndex(tool => tool.FunctionName == "tool_catalog");
            tools[index] = OpenAI.Chat.ChatTool.CreateFunctionTool(
                "tool_catalog",
                "List or enable optional tools. Enable a tool here to get its parameters before you call it. Available MCP tools:\n" +
                string.Join('\n', inactiveMcpTools.Select(DescribeMcpTool)),
                tools[index].FunctionParameters);
        }

        tools.AddRange(_mcpTools.Where(tool => _activeMcpTools.Contains(tool.FunctionName)));
        return tools;
    }

    /// <summary>One short line for a tool: its name and the first sentence of its description.</summary>
    internal static string DescribeMcpTool(OpenAI.Chat.ChatTool tool)
    {
        const int maxLength = 100;
        var description = (tool.FunctionDescription ?? "").Trim().ReplaceLineEndings("\n").Split('\n')[0].Trim();
        var sentenceEnd = description.IndexOf(". ", StringComparison.Ordinal);
        if (sentenceEnd >= 0)
            description = description[..sentenceEnd];
        if (description.Length > maxLength)
            description = description[..maxLength].TrimEnd() + "...";
        return description.Length == 0 ? tool.FunctionName : $"{tool.FunctionName}: {description}";
    }

    private string RunToolCatalog(string argsJson)
    {
        var enabled = new List<string>();
        var unknown = new List<string>();
        if (!JsonArgs.TryParseObject(argsJson, out var doc, out var argsError))
            return $"Error: tool_catalog expected JSON object arguments. {argsError}";

        using (doc)
        {
            foreach (var name in JsonArgs.StringArray(doc.RootElement, "enable", "tools", "tool", "names"))
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                if (_availableLocalTools.Contains(name))
                {
                    _activeLocalTools.Add(name);
                    enabled.Add(name);
                }
                else if (_mcpTools.Any(tool => tool.FunctionName.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    _activeMcpTools.Add(name);
                    enabled.Add(name);
                }
                else
                {
                    unknown.Add(name);
                }
            }

            var optional = _availableLocalTools
                .Except(_activeLocalTools, StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .Select(t => $"{t}: {DescribeTool(t)}")
                .Concat(_mcpTools.Where(tool => !_activeMcpTools.Contains(tool.FunctionName)).Select(DescribeMcpTool));

            var sb = new StringBuilder();
            if (enabled.Count > 0)
                sb.AppendLine("Enabled: " + string.Join(", ", enabled));
            if (unknown.Count > 0)
                sb.AppendLine("Unknown tools: " + string.Join(", ", unknown));
            sb.AppendLine("Active: " + string.Join(", ", _activeLocalTools.Concat(_activeMcpTools).OrderBy(t => t, StringComparer.OrdinalIgnoreCase)));
            sb.AppendLine("Optional tools:");
            var optionalText = string.Join('\n', optional);
            sb.AppendLine(string.IsNullOrWhiteSpace(optionalText) ? "(none)" : optionalText);
            return sb.ToString().TrimEnd();
        }
    }

    private async Task<string> RunContextSummarize(string argsJson)
    {
        if (!JsonArgs.TryParseObject(argsJson, out var doc, out var argsError))
            return $"Error: ctx_summarize expected JSON object arguments. {argsError}";
        using var _ = doc;
        var root = doc.RootElement;
        var id = JsonArgs.String(root, "", "id", "contextId", "context_id", "key", "handle");
        var focus = JsonArgs.String(root, "", "focus", "query", "topic", "summaryFocus", "summary_focus");

        if (string.IsNullOrEmpty(id))
            return "Error: id is required.";

        var entry = ContextStore.ListEntries().FirstOrDefault(e => e.Id == id);
        if (entry == null)
            return $"Error: context id not found: {id}";
        if (!File.Exists(entry.Path))
            return $"Error: context blob missing for {id}.";

        var content = File.ReadAllText(entry.Path);
        var defaultFocus = string.IsNullOrEmpty(focus) ? "the most important information" : focus;

        AnsiConsole.MarkupLine($"[dim]Summarizing {id} (focus: {defaultFocus})...[/]");
        var summary = await SummarizeAsync(content, defaultFocus);

        return $"Summary of [{entry.Id}] {entry.Source} (focus: {defaultFocus}):\n\n{summary}";
    }

    private static IEnumerable<string> ExpandToolNames(IEnumerable<string> tools)
    {
        foreach (var tool in tools.Select(t => t.Trim()).Where(t => t.Length > 0))
        {
            if (tool.Equals("context", StringComparison.OrdinalIgnoreCase) ||
                tool.Equals("ctx", StringComparison.OrdinalIgnoreCase))
            {
                yield return "ctx_index";
                yield return "ctx_search";
                yield return "ctx_read";
                yield return "ctx_summarize";
                yield return "ctx_stats";
            }
            else
            {
                yield return tool;
            }
        }
    }

    /// <summary>
    /// Splits the configured tools into those the model can call from the start
    /// and those it must first enable through tool_catalog.
    /// </summary>
    internal static (string[] Active, string[] Optional) GetInitialTools(IEnumerable<string> enabledTools)
    {
        var available = new HashSet<string>(ExpandToolNames(enabledTools), StringComparer.OrdinalIgnoreCase);
        var active = SelectInitialTools(available).ToArray();
        return (active, available.Except(active, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static IEnumerable<string> SelectInitialTools(HashSet<string> available)
    {
        var initial = new[] { "bash", "read", "edit", "write", "ctx_search", "ctx_read", "ctx_summarize", "roslyn" };
        foreach (var tool in initial)
        {
            if (available.Contains(tool))
                yield return tool;
        }
    }

    internal static string DescribeTool(string toolName)
    {
        return toolName switch
        {
            "sleep" => "pause briefly before retrying",
            "serve" => "start a local static HTTP server",
            "ctx_index" => "store large generated/pasted text",
            "ctx_summarize" => "summarize stored context with focus",
            "ctx_stats" => "show context-store stats",
            _ => "native tool"
        };
    }

    private static bool IsLocalTool(string toolName)
    {
        return toolName is "bash" or "read" or "edit" or "write" or "sleep" or "serve" or "tool_catalog"
            or "ctx_index" or "ctx_search" or "ctx_read" or "ctx_summarize" or "ctx_stats"
            or "roslyn_find_symbols" or "roslyn_get_diagnostics";
    }

    private static bool IsContextTool(string toolName)
    {
        return toolName is "ctx_index" or "ctx_search" or "ctx_read" or "ctx_summarize" or "ctx_stats";
    }

    private void CaptureRequest(
        IEnumerable<ModelRequestMessage> messages,
        IEnumerable<OpenAI.Chat.ChatTool> tools,
        bool streaming)
    {
        var messageSnapshot = messages
            .Select(message => message with { ToolCalls = message.ToolCalls.ToArray() })
            .ToArray();
        var toolSnapshot = tools
            .Select(tool => new ModelRequestTool(
                tool.FunctionName,
                tool.FunctionDescription ?? "",
                tool.FunctionParameters?.ToString()))
            .ToArray();

        LastRequestSnapshot = new ModelRequestSnapshot(
            DateTimeOffset.UtcNow,
            _modelName,
            streaming,
            _temperature,
            _maxTokens,
            _thinkingEnabled && _isOModel ? "high" : null,
            messageSnapshot,
            toolSnapshot);
    }

    private static List<ModelRequestMessage> ToRequestSnapshotMessages(IReadOnlyList<ChatMessage> history, bool toolCallsAsText = false) =>
        ToolCallHistory.ForRequest(history, toolCallsAsText).Select(ToRequestSnapshotMessage).ToList();

    private static ModelRequestMessage ToRequestSnapshotMessage(ChatMessage message)
    {
        var content = message.ContentWithImageNotes();
        return message.Role switch
        {
            "system" => new ModelRequestMessage("system", content),
            "assistant" => new ModelRequestMessage("assistant", content, toolCalls: message.ToolCalls),
            "tool" => new ModelRequestMessage("tool", content, message.ToolCallId),
            _ => new ModelRequestMessage("user", content) { ImageCount = message.Images.Count },
        };
    }

    internal static string BuildToolImagesMessage(IReadOnlyList<ChatImage> images)
    {
        var lines = images.Select(image => "- " + image.Describe());
        return (images.Count == 1 ? "The image returned by the tool call above:" : "The images returned by the tool calls above:") +
               "\n" + string.Join('\n', lines) + "\nContinue the task.";
    }

    /// <summary>
    /// Builds the provider messages for a history. Only the most recent images are
    /// sent, and none once the provider has refused image input for this model.
    /// </summary>
    private List<OpenAI.Chat.ChatMessage> ToRequestMessages(IReadOnlyList<ChatMessage> history, bool toolCallsAsText = false) =>
        ToRequestMessages(history, imagesAllowed: !_imageInputRejected, toolCallsAsText);

    internal static List<OpenAI.Chat.ChatMessage> ToRequestMessages(IReadOnlyList<ChatMessage> history, bool imagesAllowed, bool toolCallsAsText = false)
    {
        history = ToolCallHistory.ForRequest(history, toolCallsAsText);
        var imageBudget = imagesAllowed ? MaxImagesPerRequest : 0;
        var includeImages = new bool[history.Count];
        for (var i = history.Count - 1; i >= 0 && imageBudget > 0; i--)
        {
            if (history[i].Role != "user" || history[i].Images.Count == 0)
                continue;
            includeImages[i] = history[i].Images.Count <= imageBudget;
            imageBudget = includeImages[i] ? imageBudget - history[i].Images.Count : 0;
        }

        return history.Select((message, i) => ToRequestMessage(message, includeImages[i])).ToList();
    }

    private static OpenAI.Chat.ChatMessage ToRequestMessage(ChatMessage msg, bool includeImages)
    {
        return msg.Role switch
        {
            "system" => OpenAI.Chat.ChatMessage.CreateSystemMessage(msg.Content),
            "assistant" when msg.ToolCalls.Count > 0 => CreateToolCallMessage(msg),
            "assistant" => OpenAI.Chat.ChatMessage.CreateAssistantMessage(msg.Content),
            "tool" => OpenAI.Chat.ChatMessage.CreateToolMessage(msg.ToolCallId, msg.Content),
            _ when msg.Images.Count == 0 => OpenAI.Chat.ChatMessage.CreateUserMessage(msg.Content),
            _ when !includeImages => OpenAI.Chat.ChatMessage.CreateUserMessage(msg.ContentWithImageNotes("image not sent")),
            _ => CreateUserMessageWithImages(msg),
        };
    }

    private static OpenAI.Chat.ChatMessage CreateToolCallMessage(ChatMessage msg)
    {
        var message = OpenAI.Chat.ChatMessage.CreateAssistantMessage(msg.ToolCalls.Select(call =>
            OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(call.Id, call.Name, BinaryData.FromString(call.Arguments))));
        if (msg.Content.Length > 0)
            message.Content.Add(OpenAI.Chat.ChatMessageContentPart.CreateTextPart(msg.Content));
        return message;
    }

    private static OpenAI.Chat.ChatMessage CreateUserMessageWithImages(ChatMessage msg)
    {
        var parts = new List<OpenAI.Chat.ChatMessageContentPart>();
        if (!string.IsNullOrEmpty(msg.Content))
            parts.Add(OpenAI.Chat.ChatMessageContentPart.CreateTextPart(msg.Content));
        foreach (var image in msg.Images)
        {
            parts.Add(OpenAI.Chat.ChatMessageContentPart.CreateImagePart(
                BinaryData.FromBytes(Convert.FromBase64String(image.Base64Data)),
                image.MediaType));
        }
        return OpenAI.Chat.ChatMessage.CreateUserMessage(parts);
    }

    /// <summary>
    /// Replaces images in already-built request messages with a text note, for
    /// a model that refuses image input.
    /// </summary>
    private static IEnumerable<OpenAI.Chat.ChatMessage> WithoutImages(IEnumerable<OpenAI.Chat.ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message is OpenAI.Chat.UserChatMessage user &&
                user.Content.Any(part => part.Kind == OpenAI.Chat.ChatMessageContentPartKind.Image))
            {
                var text = string.Concat(user.Content.Where(part => part.Kind == OpenAI.Chat.ChatMessageContentPartKind.Text).Select(part => part.Text));
                var omitted = user.Content.Count(part => part.Kind == OpenAI.Chat.ChatMessageContentPartKind.Image);
                yield return OpenAI.Chat.ChatMessage.CreateUserMessage(
                    text + $"\n[{omitted} image(s) not sent: the current model does not accept image input]");
            }
            else
            {
                yield return message;
            }
        }
    }

    private static bool HasImages(IEnumerable<OpenAI.Chat.ChatMessage> messages) =>
        messages.Any(message => message is OpenAI.Chat.UserChatMessage user &&
            user.Content.Any(part => part.Kind == OpenAI.Chat.ChatMessageContentPartKind.Image));

    private void RecordImageInputRejected(ClientResultException ex)
    {
        _imageInputRejected = true;
        var reason = ChatResponseParsing.TryReadRawResponse(ex);
        if (string.IsNullOrWhiteSpace(reason))
            reason = ex.Message;
        reason = reason.Trim().ReplaceLineEndings(" ");
        if (reason.Length > 200)
            reason = reason[..200] + "…";
        AnsiConsole.MarkupLine(
            $"\n[yellow]The model refused image input ({reason.EscapeMarkup()}); " +
            "retrying without images. Images stay in the conversation for a model that can see them. " +
            "A llama.cpp server needs the model's --mmproj file to accept images.[/]");
    }

    private static string ExtractText(OpenAI.Chat.ChatMessageContent content)
    {
        var sb = new StringBuilder();
        foreach (var part in content)
        {
            if (part.Text is { Length: > 0 } text)
                sb.Append(text);
        }
        return sb.ToString();
    }

    private static NormalizedToolCall NormalizeToolCall(OpenAI.Chat.ChatToolCall toolCall)
    {
        var argsJson = toolCall.FunctionArguments.ToString();
        if (ChatResponseParsing.IsJsonObject(argsJson))
            return new NormalizedToolCall(toolCall, argsJson, "");

        var warning = string.IsNullOrWhiteSpace(argsJson)
            ? $"Warning: Tool '{toolCall.FunctionName}' was called with empty arguments. Retrying with an empty JSON object; provide the required arguments in the next tool call if this result is insufficient."
            : $"Warning: Tool '{toolCall.FunctionName}' was called with invalid arguments. Expected a JSON object, received: {ChatResponseParsing.TruncateForWarning(argsJson)}. Retrying with an empty JSON object; provide valid JSON arguments in the next tool call if this result is insufficient.";

        const string fallbackArguments = "{}";
        var sanitizedToolCall = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(
            toolCall.Id,
            toolCall.FunctionName,
            BinaryData.FromString(fallbackArguments));

        return new NormalizedToolCall(sanitizedToolCall, fallbackArguments, warning);
    }

    private sealed record NormalizedToolCall(
        OpenAI.Chat.ChatToolCall ToolCall,
        string ArgumentsJson,
        string Warning);

    private sealed record StreamedChatCompletion(
        string Content,
        IReadOnlyList<OpenAI.Chat.ChatToolCall> ToolCalls,
        IReadOnlyList<bool> ToolCallAnnouncements,
        int TotalTokenCount,
        int InputTokenCount,
        int OutputTokenCount,
        string FinishReason);

    private sealed class StreamingToolCallBuilder
    {
        public string Id { get; set; } = "";
        public StringBuilder FunctionName { get; } = new();
        public StringBuilder Arguments { get; } = new();
        public StreamingLoopDetector LoopDetector { get; } = StreamingLoopDetector.ForOutput();
        public bool Announced { get; set; }
    }
}
