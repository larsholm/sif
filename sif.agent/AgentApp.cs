using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Reflection;
using Spectre.Console;
using sif.agent.Services;
using sif.agent.Services.Tools;

namespace sif.agent;

/// <summary>
/// Application entry point. Parses CLI arguments and dispatches to the right action.
/// </summary>
internal class AgentApp
{
    private const string DefaultNuGetSource = "https://api.nuget.org/v3/index.json";
    private static readonly TimeSpan StartupModelProbeTimeout = TimeSpan.FromSeconds(2);

    public async Task<int> Run(string[] args)
    {
        // Find the first non-flag argument that isn't a value for a flag
        string? firstNonFlag = null;
        bool skipNext = false;
        foreach (var arg in args)
        {
            if (skipNext) { skipNext = false; continue; }
            if (arg == "--tools") { skipNext = true; continue; }
            if (arg.StartsWith("--tools=")) continue;
            if (arg == "--model") { skipNext = true; continue; }
            if (arg.StartsWith("--model=")) continue;
            if (arg == "--profile") { skipNext = true; continue; }
            if (arg.StartsWith("--profile=")) continue;
            if (arg == "-p" && !arg.StartsWith("-p-")) { skipNext = true; continue; }
            if (arg == "--base-url") { skipNext = true; continue; }
            if (arg.StartsWith("--base-url=")) continue;
            if (arg == "--api-key") { skipNext = true; continue; }
            if (arg.StartsWith("--api-key=")) continue;
            if (arg == "--system") { skipNext = true; continue; }
            if (arg.StartsWith("--system=")) continue;
            if (arg == "--thinking") { skipNext = true; continue; }
            if (arg.StartsWith("--thinking=")) continue;
            if (arg == "--temperature") { skipNext = true; continue; }
            if (arg.StartsWith("--temperature=")) continue;
            if (arg == "--max-tokens") { skipNext = true; continue; }
            if (arg.StartsWith("--max-tokens=")) continue;
            if (arg == "-m" || arg == "-u" || arg == "-k" || arg == "-s" || arg == "-t" || arg == "-max") { skipNext = true; continue; }
            if (arg == "-n" || arg == "--no-stream") continue;
            if (arg == "--help" || arg == "-h")
            {
                ShowHelp();
                return 0;
            }
            if (arg.StartsWith("-m=")) continue;
            if (arg.StartsWith("-u=")) continue;
            if (arg.StartsWith("-k=")) continue;
            if (arg.StartsWith("-s=")) continue;
            if (arg.StartsWith("-t=")) continue;
            if (arg.StartsWith("-max=")) continue;
            if (!arg.StartsWith("-"))
            {
                firstNonFlag = arg;
                break;
            }
        }

        if (string.IsNullOrEmpty(firstNonFlag))
            return await RunChat(args);

        var cmdIndex = Array.IndexOf(args, firstNonFlag);
        var cmd = firstNonFlag.ToLowerInvariant();
        var rest = args.Skip(cmdIndex + 1).Concat(args.Take(cmdIndex)).ToArray();

        switch (cmd)
        {
            case "chat":
                return await RunChat(rest);
            case "complete":
                return await RunComplete(rest);
            case "config":
                return await RunConfig(rest);
            case "setup":
                return await RunSetup(rest);
            case "uninstall":
                return await RunUninstall(rest);
            case "models":
                return await RunModels(rest);
            case "secure":
                return await RunSecure(rest);
            case "update":
                return await RunUpdate(rest);
            case "vscode":
                return RunVscode(rest);
            default:
                AnsiConsole.MarkupLine($"[yellow]Unknown command: {cmd.EscapeMarkup()}[/]");
                ShowHelp();
                return 1;
        }
    }

    private static void ShowHelp()
    {
        AnsiConsole.MarkupLine("[green]sif[/] - AI agent for local OpenAI-compatible models");
        AnsiConsole.WriteLine();
        AnsiConsole.WriteLine("Usage: sif [--tools bash,edit,read,write,sleep,serve,context,roslyn] [--model name] [--base-url url]");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("  (no args)     Start an interactive chat session");
        AnsiConsole.MarkupLine("  [bold]complete[/]  Run a one-off prompt and exit");
        AnsiConsole.MarkupLine("  [bold]config[/]  Show or set configuration");
        AnsiConsole.MarkupLine("  [bold]models[/]  List, add, switch, or remove model profiles");
        AnsiConsole.MarkupLine("  [bold]secure[/]  Manage secure API key storage");
        AnsiConsole.MarkupLine("  [bold]setup[/]  Run the first-launch setup wizard");
        AnsiConsole.MarkupLine("  [bold]update[/]  Update sif from where it was installed (nuget.org or GitHub source); -y skips the prompt");
        AnsiConsole.MarkupLine("  [bold]vscode[/]  Install, remove, or inspect the companion VS Code extension");
        AnsiConsole.MarkupLine("  [bold]uninstall[/]  Remove the global tool and VS Code extension");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("Options (all commands):");
        AnsiConsole.WriteLine("  -m, --model <name>     Model to use");
        AnsiConsole.WriteLine("  -p, --profile <name>   Use a named model profile");
        AnsiConsole.WriteLine("  -u, --base-url <url>   API base URL");
        AnsiConsole.WriteLine("  -k, --api-key <key>    API key");
        AnsiConsole.WriteLine("  -s, --system <text>    System prompt");
        AnsiConsole.WriteLine("  -t, --temperature <v>  Sampling temperature");
        AnsiConsole.WriteLine("  -max, --max-tokens <v> Max tokens to generate");
        AnsiConsole.WriteLine("  --timeout <seconds>    Model request network timeout");
        AnsiConsole.WriteLine("  -n, --no-stream        Disable streaming output");
        AnsiConsole.WriteLine("  --tools <list>         Enable tools: bash,edit,read,write,sleep,serve,context,roslyn (comma-separated)");
        AnsiConsole.WriteLine("  --thinking <true|false> Enable model thinking/reasoning");
        AnsiConsole.WriteLine();
        AnsiConsole.WriteLine("Environment variables:");
        AnsiConsole.WriteLine("  AGENT_BASE_URL  - OpenAI-compatible API base URL");
        AnsiConsole.WriteLine("  AGENT_API_KEY   - API key (optional for local models)");
        AnsiConsole.WriteLine("  AGENT_MODEL     - Model name");
        AnsiConsole.WriteLine("  AGENT_TOOLS     - Comma-separated list of tools to enable");
        AnsiConsole.WriteLine("  AGENT_THINKING_ENABLED - Enable model thinking/reasoning");
        AnsiConsole.WriteLine("  AGENT_LOOP_DETECTED_MESSAGE - Message sent after a reasoning loop is detected");
        AnsiConsole.WriteLine("  AGENT_MAX_TOKENS - Max tokens to generate");
        AnsiConsole.WriteLine("  AGENT_TEMPERATURE - Sampling temperature");
        AnsiConsole.WriteLine("  AGENT_MODEL_TIMEOUT_SECONDS - Model request network timeout");
        AnsiConsole.WriteLine("  AGENT_COMPACTION_THRESHOLD - Chat-history token threshold for compaction (0 disables)");
        AnsiConsole.WriteLine("  AGENT_UPDATE_CHECK_ENABLED - Check daily for a newer version on chat startup (default true)");
        AnsiConsole.WriteLine("  AGENT_AUTO_UPDATE_ENABLED - Install updates found on startup without asking");
        AnsiConsole.WriteLine("  AGENT_AUTO_UPDATE_SOURCE - Optional NuGet feed for updates of a NuGet install (defaults to nuget.org)");
    }

    private async Task<int> RunChat(string[] args)
    {
        var opts = CliParser.ParseArgs(args);
        if (ShouldRunFirstLaunchSetup(opts))
            await RunSetupWizard(firstLaunch: true);

        var config = AgentConfig.Build(opts.BaseUrl, opts.ApiKey, opts.Model, opts.Temperature, opts.MaxTokens, opts.ModelTimeoutSeconds);

        // Apply profile overrides if a profile is specified or active
        if (!string.IsNullOrEmpty(opts.Profile))
        {
            if (config.SwitchProfile(opts.Profile))
            {
                config.Save();
                // CLI overrides still apply on top of the profile
                if (!string.IsNullOrEmpty(opts.BaseUrl)) config.BaseUrl = opts.BaseUrl.TrimEnd('/');
                if (!string.IsNullOrEmpty(opts.ApiKey)) config.ApiKey = opts.ApiKey;
                if (!string.IsNullOrEmpty(opts.Model)) config.Model = opts.Model;
                if (opts.Temperature.HasValue) config.Temperature = opts.Temperature;
                if (opts.MaxTokens.HasValue) config.MaxTokens = opts.MaxTokens;
                if (opts.ModelTimeoutSeconds.HasValue) config.ModelTimeoutSeconds = opts.ModelTimeoutSeconds;
            }
            else
            {
                AnsiConsole.MarkupLine($"[red]Profile '{opts.Profile.EscapeMarkup()}' not found. Use 'sif models list' to see available profiles.[/]");
                return 1;
            }
        }

        if (opts.Thinking.HasValue)
            config.ThinkingEnabled = opts.Thinking;
        if (await MaybeOfferUpdateAsync(config))
            return 0;
        var modelInfo = await FetchModelInfoAsync(config.BaseUrl, config.ApiKey ?? "", config.Model);
        ApplyCompactionThreshold(config, modelInfo.ContextLength);

        await using var mcpService = new McpService();
        if (config.McpServers?.Count > 0)
        {
            AnsiConsole.MarkupLine("[dim]Connecting to MCP servers...[/]");
            await mcpService.InitializeAsync(config.McpServers);
        }

        var tools = ResolveTools(opts.Tools, config);
        var client = new AgentClient(config, tools, mcpService);
        var skills = SkillStore.Load();

        AnsiConsole.MarkupLine(BuildChatHeader(config, modelInfo, tools, mcpService, skills.Count));
        AnsiConsole.MarkupLine("Type [bold]/quit[/] or [bold]/exit[/] to quit, [bold]/clear[/] to reset conversation, [bold]/resume[/] for saved chats, [bold]/context[/] to inspect context, [bold]/help[/] for help.");
        AnsiConsole.MarkupLine("[dim]While the agent is working, 'btw <comment>' waits for the next tool call; any other comment interrupts.[/]");
        AnsiConsole.MarkupLine("[dim]Press Ctrl+C to exit.[/]\n");

        var history = new List<ChatMessage>();
        var initialSystemPrompt = BuildInitialSystemPrompt(opts.SystemPrompt, tools, skills);
        if (!string.IsNullOrWhiteSpace(initialSystemPrompt))
            history.Add(new ChatMessage("system", initialSystemPrompt));

        // Conversation metadata is cheap to inspect, while full histories are
        // only read after the user elects to resume one.
        ConversationStore conversation;
        var interruptedConversation = ConversationStore.FindMostRecentActive();
        if (interruptedConversation != null && AnsiConsole.Confirm(
                FormatResumeConfirmation(interruptedConversation), false))
        {
            if (ConversationStore.TryOpen(interruptedConversation.Id, out var resumedConversation, out var resumedHistory, out var resumeError))
            {
                conversation = resumedConversation!;
                history = resumedHistory!;
                AnsiConsole.MarkupLine($"[dim]Resumed[/] [bold]{conversation.Session.DisplayTitle.EscapeMarkup()}[/] [dim]({conversation.Session.Id.EscapeMarkup()}, {history.Count:N0} messages).[/]\n");
            }
            else
            {
                AnsiConsole.MarkupLine($"[yellow]{resumeError.EscapeMarkup()} Starting a new chat instead.[/]\n");
                conversation = ConversationStore.Create(config.Model);
                conversation.Save(history);
            }
        }
        else
        {
            conversation = ConversationStore.Create(config.Model);
            conversation.Save(history);
        }

        var goal = RestoreGoalForResume(conversation);
        var goalEvaluator = new GoalEvaluator(config);
        var modelReadiness = new ModelReadinessService(config);
        Task<bool> CompactHistoryIfNeeded(bool force, CancellationToken cancellationToken) =>
            HistoryCompactor.MaybeCompactAsync(
                history,
                client,
                config,
                HasContextTool(tools),
                cancellationToken,
                force);
        if (goal?.IsActive == true)
            AnsiConsole.MarkupLine($"[dim]Restored active goal: {goal.Condition.EscapeMarkup()}[/]\n");

        bool running = true;
        var files = new Lazy<List<string>>(GetFiles);
        var inputHistory = new List<string>();
        string? pendingInput = null;
        bool pendingInputIsAutomatic = false;

        while (running)
        {
            var isAutomaticInput = pendingInputIsAutomatic;
            string? input = pendingInput ?? await ReadChatInputAsync(files, inputHistory);
            pendingInput = null;
            pendingInputIsAutomatic = false;

            if (input is null) break;
            if (string.IsNullOrWhiteSpace(input)) continue;

            var trimmed = input.Trim();
            if (!isAutomaticInput && (inputHistory.Count == 0 || inputHistory[^1] != trimmed))
                inputHistory.Add(trimmed);

            if (!isAutomaticInput && trimmed.StartsWith("/"))
            {
                if (trimmed == "/q" || trimmed == "/quit" || trimmed == "/exit")
                {
                    running = false;
                }
                else if (trimmed == "/clear")
                {
                    ContextCommandHandler.ClearChatHistory(history);
                    goal = null;
                    conversation.SetGoal(null);
                    conversation.Save(history);
                    AnsiConsole.MarkupLine("[dim]Conversation cleared.[/]\n");
                }
                else if (trimmed == "/goal" || trimmed.StartsWith("/goal "))
                {
                    var goalArgument = trimmed.Length == "/goal".Length
                        ? ""
                        : trimmed["/goal".Length..].Trim();

                    if (string.IsNullOrWhiteSpace(goalArgument))
                    {
                        ShowGoalStatus(goal);
                    }
                    else if (IsGoalClearAlias(goalArgument))
                    {
                        if (goal?.IsActive == true)
                        {
                            AnsiConsole.MarkupLine($"[dim]Goal cleared: {goal.Condition.EscapeMarkup()}[/]\n");
                            goal = null;
                            conversation.SetGoal(null);
                        }
                        else
                        {
                            AnsiConsole.MarkupLine("[dim]No active goal set.[/]\n");
                        }
                    }
                    else if (goalArgument.Length > 4000)
                    {
                        AnsiConsole.MarkupLine("[yellow]Goal conditions are limited to 4,000 characters.[/]\n");
                    }
                    else
                    {
                        goal = new ConversationGoal(goalArgument, DateTimeOffset.UtcNow.ToString("O"));
                        conversation.SetGoal(goal);
                        pendingInput = BuildGoalDirective(goal.Condition, null);
                        pendingInputIsAutomatic = true;
                        AnsiConsole.MarkupLine($"[green]Goal set:[/] {goal.Condition.EscapeMarkup()}\n");
                    }
                }
                else if (trimmed.StartsWith("/sys "))
                {
                    var newSys = trimmed[5..].Trim();
                    var effectiveSys = SkillStore.BuildSystemPrompt(newSys, skills);
                    var idx = history.FindIndex(m => m.Role == "system");
                    if (idx >= 0) history[idx] = new ChatMessage("system", effectiveSys);
                    else history.Insert(0, new ChatMessage("system", effectiveSys));
                    conversation.Save(history);
                    AnsiConsole.MarkupLine("[dim]System prompt updated.[/]\n");
                }
                else if (trimmed == "/compact")
                {
                    if (!HasContextTool(tools))
                        AnsiConsole.MarkupLine("[yellow]Compaction stores summaries in the context store; enable the context tool to use it.[/]\n");
                    else if (await HistoryCompactor.CompactNowAsync(history, client, config))
                        conversation.Save(history);
                }
                else if (trimmed == "/context" || trimmed.StartsWith("/context "))
                {
                    ContextCommandHandler.Handle(trimmed, history, client, ShowChatHelp);
                    conversation.Save(history);
                }
                else if (trimmed == "/debug" || trimmed.StartsWith("/debug "))
                {
                    HandleDebugCommand(trimmed);
                }
                else if (trimmed == "/vscode")
                {
                    ShowVscodeContext();
                }
                else if (trimmed == "/resume" || trimmed.StartsWith("/resume "))
                {
                    var id = trimmed.Length == "/resume".Length ? "" : trimmed["/resume".Length..].Trim();
                    if (string.IsNullOrWhiteSpace(id))
                        id = SelectResumeConversation() ?? "";

                    var resumeError = "";
                    if (!string.IsNullOrWhiteSpace(id) && ConversationStore.TryOpen(id, out var resumedConversation, out var resumedHistory, out resumeError))
                    {
                        conversation.Close();
                        conversation = resumedConversation!;
                        history = resumedHistory!;
                        goal = RestoreGoalForResume(conversation);
                        client.ClearLastRequestSnapshot();
                        conversation.Save(history);
                        AnsiConsole.MarkupLine($"[dim]Resumed[/] [bold]{conversation.Session.DisplayTitle.EscapeMarkup()}[/] [dim]({conversation.Session.Id.EscapeMarkup()}, {history.Count:N0} messages). The current context is now auto-saved.[/]\n");
                        if (goal?.IsActive == true)
                            AnsiConsole.MarkupLine($"[dim]Restored active goal: {goal.Condition.EscapeMarkup()}[/]\n");
                    }
                    else if (!string.IsNullOrWhiteSpace(id))
                    {
                        AnsiConsole.MarkupLine($"[yellow]{resumeError.EscapeMarkup()}[/]\n");
                    }
                }
                else if (trimmed == "/help")
                {
                    ShowChatHelp();
                }
                else if (trimmed == "/model" || trimmed.StartsWith("/model "))
                {
                    var rest = trimmed.Length == "/model".Length ? "" : trimmed["/model".Length..].Trim();
                    var (newClient, shouldRestart) = await HandleModelCommandInline(rest, config, tools, mcpService, skills.Count);
                    if (newClient != null)
                    {
                        if (client is IDisposable disp) disp.Dispose();
                        client = newClient;
                        goalEvaluator = new GoalEvaluator(config);
                        modelReadiness = new ModelReadinessService(config);
                        if (shouldRestart)
                        {
                            history.Clear();
                            goal = null;
                            conversation.SetGoal(null);
                            var initialSys = BuildInitialSystemPrompt(null, tools, skills);
                            if (!string.IsNullOrWhiteSpace(initialSys))
                                history.Add(new ChatMessage("system", initialSys));
                            conversation.Save(history);
                        }
                    }
                }
                else
                {
                    AnsiConsole.MarkupLine($"[yellow]Unknown command: {trimmed.EscapeMarkup()}[/]");
                }
                continue;
            }

            var historyContent = PrepareUserMessageForHistory(trimmed, tools);
            history.Add(new ChatMessage("user", historyContent));
            conversation.Save(history);

            if (!isAutomaticInput && goal?.IsActive == true && goal.ConsecutiveTurnsWithoutTools > 0)
            {
                goal = goal with { ConsecutiveTurnsWithoutTools = 0 };
                conversation.SetGoal(goal);
            }

            IReadOnlyList<string> queuedSteeringComments = [];
            var turnHistoryStart = history.Count;
            var turnCompleted = false;
            var turnMadeProgress = false;
            try
            {
                if (goal?.IsActive == true)
                    AnsiConsole.MarkupLine($"[dim]◎ /goal active · {goal.EvaluatedTurns:N0} evaluated {(goal.EvaluatedTurns == 1 ? "turn" : "turns")}[/]");

                if (tools?.Length > 0)
                {
                    AnsiConsole.Write(new Markup("[green]agent>[/] "));
                    var turn = await RunWithChatControls((ct, mailbox) => client.ChatWithToolsAsync(
                        history,
                        ct,
                        mailbox.TakeAll,
                        () =>
                        {
                            turnMadeProgress = true;
                            conversation.Save(history);
                        },
                        streaming: !opts.NoStream,
                        maybeCompact: CompactHistoryIfNeeded));
                    var (response, tokenCount) = turn.Result;
                    queuedSteeringComments = turn.PendingComments;
                    var ctxEstimate = ContextCommandHandler.EstimateContextSize(client.LastRequestSnapshot);
                    AnsiConsole.MarkupLine($"[dim]\n({tokenCount} tokens, {ctxEstimate} context)[/]\n");
                }
                else if (opts.NoStream)
                {
                    AnsiConsole.Write(new Markup("[green]agent>[/] "));
                    var turn = await RunWithChatControls((ct, _) => client.ChatAsync(
                        history,
                        ct,
                        CompactHistoryIfNeeded));
                    var (response, reasoning) = turn.Result;
                    queuedSteeringComments = turn.PendingComments;
                    if (!string.IsNullOrEmpty(reasoning))
                    {
                        AnsiConsole.MarkupLine("");
                        AnsiConsole.MarkupLine("[dim]Thinking:[/]");
                        foreach (var line in reasoning.Trim().Split('\n'))
                            AnsiConsole.MarkupLine("[dim]  " + line.EscapeMarkup() + "[/]");
                        AnsiConsole.MarkupLine("");
                    }
                    await UiService.DisplayMarkdown(response);
                    AnsiConsole.WriteLine();
                    history.Add(new ChatMessage("assistant", response));
                    conversation.Save(history);
                }
                else
                {
                    AnsiConsole.Write(new Markup("[green]agent>[/] "));
                    var turn = await RunWithChatControls((ct, _) => client.ChatStreamingAsync(
                        history,
                        ct,
                        CompactHistoryIfNeeded));
                    var (response, tokenCount) = turn.Result;
                    queuedSteeringComments = turn.PendingComments;
                    history.Add(new ChatMessage("assistant", response));
                    conversation.Save(history);
                    var ctxEstimate = ContextCommandHandler.EstimateContextSize(client.LastRequestSnapshot);
                    AnsiConsole.MarkupLine($"[dim]\n({tokenCount} tokens, {ctxEstimate} context)[/]\n");
                }

                turnCompleted = true;
            }
            catch (SteeringCommentException ex)
            {
                RollbackAfterLastUserMessage(history);
                conversation.Save(history);
                pendingInput = $"User steering comment: {ex.Comment}";
                AnsiConsole.MarkupLine("[dim]Resuming with your steering comment...[/]\n");
                continue;
            }
            catch (OperationCanceledException)
            {
                if (ApplyCancelledTurn(history, turnMadeProgress))
                    AnsiConsole.MarkupLine("[dim]Cancelled. Your request and the completed tool results were kept; type 'continue' to resume or give new instructions.[/]\n");
                else
                    AnsiConsole.MarkupLine("[dim]Cancelled.[/]\n");
                conversation.Save(history);
            }
            catch (ToolLoopDetectedException ex)
            {
                AnsiConsole.MarkupLine($"[yellow]{ex.Message.EscapeMarkup()}[/]");
                conversation.Save(history);
                AnsiConsole.MarkupLine("[dim]Your request and the completed tool results were kept; give new guidance or type 'continue'.[/]\n");
            }
            catch (ReasoningLoopDetectedException ex)
            {
                AnsiConsole.MarkupLine($"[yellow]{ex.Message.EscapeMarkup()}[/]");
                conversation.Save(history);
                pendingInput = config.LoopDetectedMessage;
                pendingInputIsAutomatic = true;
                AnsiConsole.MarkupLine("[dim]The task was kept in context; continuing with the configured loop-detected message.[/]\n");
            }
            catch (Exception ex)
            {
                var debugPath = DebugLog.Save("chat-loop", ex, DescribeContextState(config, client, history));
                AnsiConsole.MarkupLine($"[red]Error:[/] {AgentErrorFormatter.ToUserMessage(ex).EscapeMarkup()}");
                AnsiConsole.MarkupLine($"[dim]Debug saved to {debugPath.EscapeMarkup()}[/]\n");
                // Keep the original task and any completed tool results. Transient
                // failures are retried inside AgentClient; if those retries are
                // exhausted, the user can continue without losing task context.
                conversation.Save(history);
                AnsiConsole.MarkupLine("[dim]Task and completed tool progress kept in context; retry or type 'continue' when the provider is available.[/]\n");
            }

            var queuedInput = queuedSteeringComments.Count > 0
                ? FormatSteeringComments(queuedSteeringComments)
                : null;

            if (turnCompleted && goal?.IsActive == true)
            {
                var usedTools = history
                    .Skip(turnHistoryStart)
                    .Any(message => message.Role == "assistant" &&
                        message.Content.StartsWith("Tool call from prior turn:", StringComparison.Ordinal));

                try
                {
                    AnsiConsole.MarkupLine("[dim]Evaluating goal...[/]");
                    var evaluation = await RunWithEscapeCancel(ct =>
                        EvaluateGoalWithRecoveryAsync(
                            goalEvaluator,
                            modelReadiness,
                            goal.Condition,
                            history,
                            ct));
                    var decision = GoalLoop.Apply(goal, evaluation, usedTools, DateTimeOffset.UtcNow);
                    goal = decision.Goal;
                    conversation.SetGoal(goal);

                    switch (evaluation.Verdict)
                    {
                        case GoalVerdict.Met:
                            AnsiConsole.MarkupLine($"[green]✓ Goal achieved:[/] {goal.Condition.EscapeMarkup()}");
                            AnsiConsole.MarkupLine($"[dim]{evaluation.Reason.EscapeMarkup()}[/]\n");
                            pendingInput = queuedInput;
                            break;

                        case GoalVerdict.Impossible:
                            AnsiConsole.MarkupLine($"[yellow]Goal judged impossible:[/] {goal.Condition.EscapeMarkup()}");
                            AnsiConsole.MarkupLine($"[dim]{evaluation.Reason.EscapeMarkup()}[/]\n");
                            pendingInput = queuedInput;
                            break;

                        default:
                            AnsiConsole.MarkupLine($"[dim]Goal not yet met: {evaluation.Reason.EscapeMarkup()}[/]\n");
                            if (decision.PausedForNoProgress)
                            {
                                AnsiConsole.MarkupLine("[yellow]Goal auto-run paused after three turns without tool use or observable progress. The goal remains active; send guidance to resume.[/]\n");
                                pendingInput = queuedInput;
                            }
                            else
                            {
                                var goalDirective = BuildGoalDirective(goal.Condition, evaluation.Reason);
                                pendingInput = string.IsNullOrWhiteSpace(queuedInput)
                                    ? goalDirective
                                    : queuedInput + "\n\n" + goalDirective;
                                pendingInputIsAutomatic = true;
                            }
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    AnsiConsole.MarkupLine("[dim]Goal evaluation cancelled. The goal remains active.[/]\n");
                    pendingInput = queuedInput;
                }
                catch (Exception ex)
                {
                    var debugPath = DebugLog.Save("goal-evaluator", ex, goal.Condition);
                    AnsiConsole.MarkupLine($"[yellow]Could not evaluate the goal:[/] {AgentErrorFormatter.ToUserMessage(ex).EscapeMarkup()}");
                    AnsiConsole.MarkupLine($"[dim]The goal remains active. Debug saved to {debugPath.EscapeMarkup()}[/]\n");
                    pendingInput = queuedInput;
                }
            }
            else if (!string.IsNullOrWhiteSpace(queuedInput))
            {
                pendingInput = queuedInput;
            }

            // Check if we should compact the conversation history
            _ = await HistoryCompactor.MaybeCompactAsync(history, client, config, HasContextTool(tools));
            conversation.Save(history);
        }

        conversation.Close();
        AnsiConsole.MarkupLine("\n[dim]Goodbye![/]");
        return 0;
    }

    private static async Task<T> RunWithEscapeCancel<T>(Func<CancellationToken, Task<T>> action)
    {
        using var cts = new CancellationTokenSource();
        var actionTask = action(cts.Token);
        var escapeTask = WatchEscapeForCancelAsync(cts);

        try
        {
            var completed = await Task.WhenAny(actionTask, escapeTask);
            if (completed == escapeTask && cts.IsCancellationRequested)
                throw new OperationCanceledException(cts.Token);

            return await actionTask;
        }
        finally
        {
            cts.Cancel();
            try { await escapeTask; } catch { }
        }
    }

    private static async Task<GoalEvaluation> EvaluateGoalWithRecoveryAsync(
        GoalEvaluator evaluator,
        ModelReadinessService modelReadiness,
        string condition,
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken)
    {
        try
        {
            return await evaluator.EvaluateAsync(condition, history, cancellationToken);
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested &&
            ChatResponseParsing.IsModelRuntimeUnavailable(ex))
        {
            AnsiConsole.MarkupLine("[yellow]The model runtime became unavailable. Waiting for LM Studio to reload the model before continuing the goal...[/]");
            var readiness = await modelReadiness.EnsureLoadedAsync(cancellationToken);
            if (readiness == ModelReadinessResult.Unavailable)
                throw;

            AnsiConsole.MarkupLine(readiness == ModelReadinessResult.Loaded
                ? "[dim]Model loaded. Retrying goal evaluation...[/]"
                : "[dim]Model runtime recovered. Retrying goal evaluation...[/]");
            return await evaluator.EvaluateAsync(condition, history, cancellationToken);
        }
    }

    /// <summary>
    /// Runs a chat turn while accepting Escape cancellation and a <c>btw</c>
    /// steering comment from the terminal.
    /// </summary>
    private static async Task<(T Result, IReadOnlyList<string> PendingComments)> RunWithChatControls<T>(Func<CancellationToken, SteeringMailbox, Task<T>> action)
    {
        using var cts = new CancellationTokenSource();
        var mailbox = new SteeringMailbox();
        var actionTask = action(cts.Token, mailbox);
        var controlTask = WatchChatControlsAsync(cts, mailbox);

        try
        {
            var completed = await Task.WhenAny(actionTask, controlTask);
            if (completed == controlTask)
            {
                var comment = await controlTask;
                if (!string.IsNullOrEmpty(comment))
                {
                    // Do not start the resumed turn until the cancelled one has
                    // fully stopped mutating history or writing to the terminal.
                    try { await actionTask; } catch { }
                    throw new SteeringCommentException(comment);
                }

                throw new OperationCanceledException(cts.Token);
            }

            var result = await actionTask;
            // Stop the console watcher before draining its queue, so a comment
            // typed as the turn finishes cannot be stranded in the mailbox.
            cts.Cancel();
            try { await controlTask; } catch { }
            return (result, mailbox.TakeAll());
        }
        finally
        {
            cts.Cancel();
            try { await controlTask; } catch { }
        }
    }

    private static string FormatSteeringComments(IReadOnlyList<string> comments)
    {
        return comments.Count == 1
            ? $"User steering comment: {comments[0]}"
            : "User steering comments:\n" + string.Join("\n", comments.Select(comment => $"- {comment}"));
    }

    private static string BuildGoalDirective(string condition, string? evaluatorReason)
    {
        var guidance = string.IsNullOrWhiteSpace(evaluatorReason)
            ? "Begin working toward the condition now. Use tools as needed and surface concrete evidence when it is satisfied."
            : $"The independent evaluator says the condition is not yet met: {evaluatorReason}\nContinue working autonomously from the current state. Use tools and verify the result; do not merely report progress.";

        return $"""
            Active session goal:
            {condition}

            {guidance}
            """;
    }

    private static bool IsGoalClearAlias(string argument)
        => argument.Equals("clear", StringComparison.OrdinalIgnoreCase) ||
           argument.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
           argument.Equals("off", StringComparison.OrdinalIgnoreCase) ||
           argument.Equals("reset", StringComparison.OrdinalIgnoreCase) ||
           argument.Equals("none", StringComparison.OrdinalIgnoreCase) ||
           argument.Equals("cancel", StringComparison.OrdinalIgnoreCase);

    private static ConversationGoal? RestoreGoalForResume(ConversationStore conversation)
    {
        var goal = conversation.Session.Goal;
        if (goal?.IsActive != true)
            return goal;

        goal = goal with
        {
            StartedAt = DateTimeOffset.UtcNow.ToString("O"),
            EvaluatedTurns = 0,
            LastReason = null,
            ConsecutiveTurnsWithoutTools = 0
        };
        conversation.SetGoal(goal);
        return goal;
    }

    private static void ShowGoalStatus(ConversationGoal? goal)
    {
        if (goal is null)
        {
            AnsiConsole.MarkupLine("[dim]No goal set.[/]\n");
            return;
        }

        var startedAt = DateTimeOffset.TryParse(goal.StartedAt, out var started)
            ? started
            : DateTimeOffset.UtcNow;
        var endedAt = DateTimeOffset.TryParse(goal.CompletedAt, out var completed)
            ? completed
            : DateTimeOffset.UtcNow;
        var elapsed = endedAt - startedAt;
        var status = goal.Status.ToLowerInvariant() switch
        {
            "achieved" => "[green]achieved[/]",
            "impossible" => "[yellow]impossible[/]",
            _ => "[cyan]active[/]",
        };

        AnsiConsole.MarkupLine($"[bold]Goal[/] · {status}");
        AnsiConsole.MarkupLine(goal.Condition.EscapeMarkup());
        AnsiConsole.MarkupLine($"[dim]{goal.EvaluatedTurns:N0} evaluated {(goal.EvaluatedTurns == 1 ? "turn" : "turns")} · {FormatGoalDuration(elapsed)}[/]");
        if (!string.IsNullOrWhiteSpace(goal.LastReason))
            AnsiConsole.MarkupLine($"[dim]Last evaluator reason: {goal.LastReason.EscapeMarkup()}[/]");
        AnsiConsole.WriteLine();
    }

    private static string FormatGoalDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
            return $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";
        if (elapsed.TotalMinutes >= 1)
            return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";
        return $"{Math.Max(0, (int)elapsed.TotalSeconds)}s";
    }

    private static string PrepareUserMessageForHistory(string message, string[]? tools)
    {
        message = VscodeContext.AppendToUserMessage(message);

        if (message.Length <= ContextStore.AutoStoreThreshold || !HasContextTool(tools))
            return message;

        var stored = ContextStore.StoreAndDescribe("user message", message);
        AnsiConsole.MarkupLine($"[dim]{stored.Split('\n')[0].EscapeMarkup()}[/]");
        return stored;
    }

    private static bool HasContextTool(string[]? tools)
    {
        return tools?.Any(t => t.Equals("context", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("ctx", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("ctx_index", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("ctx_search", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("ctx_read", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("ctx_summarize", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("ctx_stats", StringComparison.OrdinalIgnoreCase)) == true;
    }

    /// <summary>
    /// Settles history after the user cancels a turn. Completed tool results
    /// are already in history, and the unfinished model round or tool call
    /// never reached it, so a turn that made progress is kept whole: a long
    /// task survives being interrupted. Cancelling before any progress
    /// withdraws the user's message instead. Returns true if the turn was kept.
    /// </summary>
    internal static bool ApplyCancelledTurn(List<ChatMessage> history, bool turnMadeProgress)
    {
        if (turnMadeProgress)
            return true;

        RollbackToLastUserMessage(history);
        return false;
    }

    /// <summary>
    /// Removes messages from the last user message onward, undoing
    /// partial assistant/tool messages from an interrupted turn.
    /// </summary>
    private static void RollbackToLastUserMessage(List<ChatMessage> history)
    {
        var lastUserIdx = history.FindLastIndex(m => m.Role == "user");
        if (lastUserIdx >= 0)
            history.RemoveRange(lastUserIdx, history.Count - lastUserIdx);
    }

    /// <summary>
    /// Discards incomplete assistant and tool messages while retaining the task
    /// that the user is steering.
    /// </summary>
    private static void RollbackAfterLastUserMessage(List<ChatMessage> history)
    {
        var lastUserIdx = history.FindLastIndex(m => m.Role == "user");
        if (lastUserIdx >= 0 && lastUserIdx < history.Count - 1)
            history.RemoveRange(lastUserIdx + 1, history.Count - lastUserIdx - 1);
    }

    private static async Task WatchEscapeForCancelAsync(CancellationTokenSource cts)
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape)
                    {
                        AnsiConsole.MarkupLine("\n[dim]Cancelling...[/]");
                        cts.Cancel();
                        return;
                    }
                }
            }
            catch (InvalidOperationException)
            {
                return;
            }

            try
            {
                await Task.Delay(25, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task<string?> WatchChatControlsAsync(CancellationTokenSource cts, SteeringMailbox mailbox)
    {
        var input = new StringBuilder();
        bool promptShown = false;

        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape)
                    {
                        AnsiConsole.MarkupLine("\n[dim]Cancelling...[/]");
                        cts.Cancel();
                        return null;
                    }

                    if (key.Key == ConsoleKey.Enter)
                    {
                        var submittedInput = input.ToString();
                        if (string.IsNullOrWhiteSpace(submittedInput))
                        {
                            if (promptShown)
                            {
                                Console.WriteLine();
                                input.Clear();
                                promptShown = false;
                            }

                            continue;
                        }

                        Console.WriteLine();
                        if (SteeringComment.TryParse(submittedInput, out var comment, out var deferUntilToolCall))
                        {
                            if (deferUntilToolCall)
                            {
                                mailbox.Enqueue(comment);
                                AnsiConsole.MarkupLine("[dim]Steering comment queued for the next tool call.[/]");
                                input.Clear();
                                promptShown = false;
                                continue;
                            }

                            cts.Cancel();
                            return comment;
                        }

                        AnsiConsole.MarkupLine("[yellow]Enter a steering comment, or Escape to cancel.[/]");
                        input.Clear();
                        promptShown = false;
                        continue;
                    }

                    if (key.Key == ConsoleKey.Backspace)
                    {
                        if (input.Length > 0)
                        {
                            input.Length--;
                            Console.Write("\b \b");
                        }
                        continue;
                    }

                    if (!char.IsControl(key.KeyChar))
                    {
                        if (!promptShown)
                        {
                            AnsiConsole.Write(new Markup("\n[blue]steer>[/] "));
                            promptShown = true;
                        }

                        input.Append(key.KeyChar);
                        Console.Write(key.KeyChar);
                    }
                }
            }
            catch (InvalidOperationException)
            {
                return null;
            }

            try
            {
                await Task.Delay(25, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        return null;
    }

    private sealed class SteeringCommentException : OperationCanceledException
    {
        public string Comment { get; }

        public SteeringCommentException(string comment)
            : base("Agent turn was steered by the user.")
        {
            Comment = comment;
        }
    }

    private sealed class SteeringMailbox
    {
        private readonly object _sync = new();
        private readonly List<string> _comments = [];

        public void Enqueue(string comment)
        {
            lock (_sync)
                _comments.Add(comment);
        }

        public IReadOnlyList<string> TakeAll()
        {
            lock (_sync)
            {
                if (_comments.Count == 0)
                    return [];

                var comments = _comments.ToArray();
                _comments.Clear();
                return comments;
            }
        }
    }

    private static async Task<(AgentClient? newClient, bool shouldRestart)> HandleModelCommandInline(string rest, AgentConfig config, string[]? tools, McpService? mcpService, int skillsCount)
    {
        AgentClient? newClient = null;
        bool shouldRestart = false;

        if (string.IsNullOrWhiteSpace(rest))
        {
            var selectedProfile = await PromptForModelProfile(config);
            if (selectedProfile is null)
                return (newClient, shouldRestart);

            if (string.Equals(selectedProfile, config.CurrentProfile ?? "default", StringComparison.Ordinal))
            {
                AnsiConsole.MarkupLine("[dim]Already using selected profile.[/]\n");
                return (newClient, shouldRestart);
            }

            (newClient, shouldRestart) = await SwitchProfileAndCreateClient(selectedProfile, config, tools, mcpService, skillsCount);
            return (newClient, shouldRestart);
        }

        var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var subcommand = parts[0].ToLowerInvariant();

        switch (subcommand)
        {
            case "list":
                ShowModelProfiles(config);
                break;
            case "switch":
            case "use":
                var name = parts.Length > 1 ? parts[1].Trim() : null;
                if (string.IsNullOrEmpty(name))
                {
                    AnsiConsole.MarkupLine("[yellow]Usage: /model switch <name>[/]\n");
                    return (newClient, shouldRestart);
                }
                if (TrySwitchProfile(config, name))
                {
                    (newClient, shouldRestart) = await CreateClientAfterProfileSwitch(config, tools, mcpService, skillsCount);
                }
                else
                {
                    AnsiConsole.MarkupLine($"[red]Profile '{name.EscapeMarkup()}' not found. Use 'sif models list' to see profiles.[/]");
                }
                break;
            case "help":
                AnsiConsole.MarkupLine("[bold]/model[/]             Select a saved profile or provider model");
                AnsiConsole.MarkupLine("[bold]/model list[/]        List model profiles and show current one");
                AnsiConsole.MarkupLine("[bold]/model switch <n>[/]  Switch to profile <name> (clears conversation)\n");
                break;
            default:
                // Treat unknown subcommand as a profile name to switch to
                if (TrySwitchProfile(config, parts[0]))
                {
                    (newClient, shouldRestart) = await CreateClientAfterProfileSwitch(config, tools, mcpService, skillsCount);
                }
                else
                {
                    AnsiConsole.MarkupLine($"[red]Profile '{parts[0].EscapeMarkup()}' not found. Use '/model list' to see profiles.[/]");
                }
                break;
        }

        return (newClient, shouldRestart);
    }

    private static async Task<string?> PromptForModelProfile(AgentConfig config)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            ShowModelProfiles(config);
            return null;
        }

        var providers = ModelSelection.BuildProviderChoices(config);
        if (providers.Count == 0)
        {
            ShowModelProfiles(config);
            return null;
        }

        var cancelProvider = new ModelProviderSelection(null, "[dim]Cancel[/]");
        while (true)
        {
            var provider = providers.Count == 1 ? providers[0] : AnsiConsole.Prompt(
                new SelectionPrompt<ModelProviderSelection> { CancelResult = () => cancelProvider }
                    .Title("Model provider")
                    .PageSize(12)
                    .EnableSearch()
                    .SearchPlaceholderText("[grey]Type to search providers[/]")
                    .UseConverter(choice => choice.Label)
                    .AddChoices(providers.Append(cancelProvider)));
            if (provider == cancelProvider)
                return null;

            var catalogs = new Dictionary<string, IReadOnlyList<AvailableModel>>();
            if (provider.Name is not null && config.Providers.TryGetValue(provider.Name, out var settings))
            {
                catalogs[provider.Name] = await AnsiConsole.Status().StartAsync("Fetching provider models...",
                    _ => ModelCatalogService.FetchAsync(settings.BaseUrl, config.GetProviderApiKey(provider.Name)));
            }
            var choices = ModelSelection.BuildChoices(config, catalogs, provider.Name).ToList();
            if (choices.Count == 0)
                AnsiConsole.MarkupLine("[yellow]No models found for this provider. Use 'sif models add' to add one manually.[/]");

            var back = new ModelSelection(null, null, "", null);
            choices.Add(back);
            var selected = AnsiConsole.Prompt(
                new SelectionPrompt<ModelSelection> { CancelResult = () => back }
                    .Title($"Model — {provider.Label}")
                    .PageSize(12)
                    .EnableSearch()
                    .SearchPlaceholderText("[grey]Type to search models or profiles[/]")
                    .UseConverter(choice => choice == back
                        ? providers.Count > 1 ? "[dim]Back to providers[/]" : "[dim]Cancel[/]"
                        : choice.Label)
                    .MoreChoicesText("[grey](Move up and down to show more models)[/]")
                    .AddChoices(choices));
            if (selected != back)
                return selected.GetOrCreateProfile(config);
            if (providers.Count == 1)
                return null;
        }
    }

    private static async Task<(AgentClient? newClient, bool shouldRestart)> SwitchProfileAndCreateClient(string name, AgentConfig config, string[]? tools, McpService? mcpService, int skillsCount)
    {
        if (!TrySwitchProfile(config, name))
        {
            AnsiConsole.MarkupLine($"[red]Profile '{name.EscapeMarkup()}' not found. Use '/model list' to see profiles.[/]");
            return (null, false);
        }

        return await CreateClientAfterProfileSwitch(config, tools, mcpService, skillsCount);
    }

    private static async Task<(AgentClient newClient, bool shouldRestart)> CreateClientAfterProfileSwitch(AgentConfig config, string[]? tools, McpService? mcpService, int skillsCount)
    {
        var newClient = new AgentClient(config, tools, mcpService);
        await ShowSwitchedModelHeader(config, tools, mcpService, skillsCount);
        AnsiConsole.MarkupLine("[dim]Conversation cleared. Start a new message to continue.[/]\n");
        return (newClient, true);
    }

    /// <summary>
    /// Switch the active profile, persist the change, and print the standard
    /// "Switched to profile" confirmation. Returns false (without messaging) if
    /// the profile does not exist, leaving the not-found message to the caller.
    /// </summary>
    private static bool TrySwitchProfile(AgentConfig config, string name)
    {
        if (!config.SwitchProfile(name))
            return false;

        config.Save();
        var profile = config.Profiles[name];
        string? providerUrl = null;
        if (!string.IsNullOrEmpty(profile.Provider) && config.Providers.TryGetValue(profile.Provider, out var prov))
            providerUrl = prov.BaseUrl;
        AnsiConsole.MarkupLine($"[green]Switched to profile '{name.EscapeMarkup()}': {profile.Model.EscapeMarkup()} @ {providerUrl?.EscapeMarkup() ?? "(none)"}[/]");
        return true;
    }

    /// <summary>
    /// After switching profiles, fetch the new model's endpoint info, re-apply the
    /// compaction threshold, and print the refreshed header line.
    /// </summary>
    private static async Task ShowSwitchedModelHeader(AgentConfig config, string[]? tools, McpService? mcpService, int skillsCount)
    {
        var modelInfo = await FetchModelInfoAsync(config.BaseUrl, config.ApiKey ?? "", config.Model);
        ApplyCompactionThreshold(config, modelInfo.ContextLength);
        AnsiConsole.MarkupLine(BuildChatHeader(config, modelInfo, tools, mcpService, skillsCount));
    }

    private static void ShowModelProfiles(AgentConfig config)
    {
        var profiles = config.Profiles;
        if (profiles.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No profiles configured. Use 'sif models add' or 'sif setup'.[/]\n");
            return;
        }

        var current = config.CurrentProfile ?? "default";
        AnsiConsole.MarkupLine($"[bold]Model Profiles[/] [dim](current: {current.EscapeMarkup()})[/]");
        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Name");
        table.AddColumn("Model");
        table.AddColumn("Provider");
        table.AddColumn("Compact");
        table.AddColumn("Active");

        foreach (var (name, profile) in profiles.OrderBy(p => p.Key))
        {
            var isActive = name == current;
            var providerLabel = !string.IsNullOrEmpty(profile.Provider) && config.Providers.TryGetValue(profile.Provider, out var prov)
                ? prov.DisplayLabel.EscapeMarkup()
                : "[dim](none)[/]";
            var compactLabel = profile.CompactionThreshold.HasValue
                ? $"{profile.CompactionThreshold.Value / 1000:0.0}k"
                : "global";
            table.AddRow(
                isActive ? $"[bold]{name.EscapeMarkup()}[/]" : name.EscapeMarkup(),
                profile.Model.EscapeMarkup(),
                providerLabel,
                compactLabel.EscapeMarkup(),
                isActive ? "[green]✓[/]" : "");
        }

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]/model to select a profile, /model list to show this table[/]\n");
    }

    private static void ShowChatHelp()
    {
        var table = new Table();
        table.AddColumn("Command");
        table.AddColumn("Description");
        table.AddRow("[bold]/quit[/] or [bold]/exit[/]", "Exit the chat session");
        table.AddRow("[bold]/clear[/]", "Clear conversation history and the active goal; keep the system prompt");
        table.AddRow("[bold]/goal <condition>[/]", "Keep working until an independent evaluator confirms the condition");
        table.AddRow("[bold]/goal[/]", "Show the current or most recently completed goal");
        table.AddRow("[bold]/goal clear[/]", "Clear the active goal");
        table.AddRow("[bold]/resume[/]", "Select a saved conversation without loading histories first");
        table.AddRow("[bold]/resume <id>[/]", "Load a saved conversation by its full or unique id prefix");
        table.AddRow("[bold]/sys <prompt>[/]", "Change the system prompt");
        table.AddRow("[bold]/model[/]", "Select a saved profile or provider model");
        table.AddRow("[bold]/model list[/]", "List model profiles and show current one");
        table.AddRow("[bold]/model <name>[/]", "Switch to a model profile (clears conversation)");
        table.AddRow("[bold]/compact[/]", "Summarize older conversation history now, even below the compaction threshold");
        table.AddRow("[bold]/context[/]", "Show the last model request and persisted-state summary");
        table.AddRow("[bold]/context full[/]", "Show the complete last model request, including tool schemas");
        table.AddRow("[bold]/context history[/]", "Show persisted conversation history");
        table.AddRow("[bold]/context list[/]", "List stored context entries");
        table.AddRow("[bold]/context search <query>[/]", "Search stored context");
        table.AddRow("[bold]/context read <id> [[query]][/]", "Read a stored entry, optionally focused by query");
        table.AddRow("[bold]/context delete <id>[/]", "Delete a stored context entry");
        table.AddRow("[bold]/context drop <count>[/]", "Remove recent non-system chat messages");
        table.AddRow("[bold]/context clear[/]", "Clear conversation history and keep the system prompt");
        table.AddRow("[bold]/context clear-history[/]", "Clear conversation history and keep the system prompt");
        table.AddRow("[bold]/context clear-store[/]", "Delete stored context entries for this session");
        table.AddRow("[bold]/context clear all[/]", "Clear chat history and stored context");
        table.AddRow("[bold]btw <comment>[/]", "While the agent is working, queue a steering comment for the next tool call");
        table.AddRow("[bold]<comment>[/]", "While the agent is working, interrupt and resume with a steering comment");
        table.AddRow("[bold]/vscode[/]", "Show detected VS Code terminal/editor context");
        table.AddRow("[bold]/debug[/]", "Show recent errors (saved to log, survives /clear)");
        table.AddRow("[bold]/debug latest[/]", "Show full details of the most recent error");
        table.AddRow("[bold]/debug list[/]", "Show recent error entries");
        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
    }

    private static string? SelectResumeConversation()
    {
        // ConversationStore.List reads only compact session metadata. The message
        // payload is loaded later, only for the selected /resume <id> command.
        var sessions = ConversationStore.List();
        if (sessions.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No saved conversations yet.[/]\n");
            return null;
        }

        var choices = sessions
            .Select(session => new ResumeChoice(session, FormatResumeChoice(session)))
            .Append(new ResumeChoice(null, "[dim]Cancel[/]"))
            .ToList();
        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<ResumeChoice>()
                .Title("[green]Choose a saved conversation[/] [dim](↑/↓ then Enter)[/]")
                .PageSize(Math.Min(12, choices.Count))
                .UseConverter(choice => choice.Label)
                .AddChoices(choices));

        return selected.Session?.Id;
    }

    internal static string FormatResumeConfirmation(ConversationSession session)
        => $"[yellow]An unfinished chat [bold]{session.DisplayTitle.EscapeMarkup()}[/] from {session.UpdatedAt.EscapeMarkup()} ({session.MessageCount:N0} messages) was found. Resume it?[/]";

    internal static string FormatResumeChoice(ConversationSession session)
    {
        var updatedAt = DateTimeOffset.TryParse(session.UpdatedAt, out var timestamp)
            ? timestamp.ToString("yyyy-MM-dd HH:mm") + " UTC"
            : session.UpdatedAt;
        var state = session.Status.Equals("active", StringComparison.OrdinalIgnoreCase)
            ? "[yellow]unfinished[/]"
            : "[dim]closed[/]";
        return $"[bold]{session.DisplayTitle.EscapeMarkup()}[/]  {state}  [dim]{updatedAt.EscapeMarkup()} · {session.MessageCount:N0} messages · {session.Id.EscapeMarkup()}[/]";
    }

    private sealed record ResumeChoice(ConversationSession? Session, string Label);

    private static void HandleDebugCommand(string command)
    {
        var rest = command.Length == "/debug".Length ? "" : command["/debug".Length..].Trim();
        if (string.IsNullOrWhiteSpace(rest))
        {
            // Default: show recent errors summary
            AnsiConsole.WriteLine(DebugLog.Recent(5));
            AnsiConsole.MarkupLine($"\n[dim]Log file: {DebugLog.LogPath.EscapeMarkup()}[/]");
            AnsiConsole.MarkupLine("[dim]Use /debug latest for full details of the most recent error.[/]\n");
        }
        else
        {
            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var subcommand = parts[0].ToLowerInvariant();

            switch (subcommand)
            {
                case "latest":
                    AnsiConsole.WriteLine(DebugLog.Latest());
                    AnsiConsole.MarkupLine($"\n[dim]Log file: {DebugLog.LogPath.EscapeMarkup()}[/]\n");
                    break;
                case "list":
                case "recent":
                    var count = parts.Length > 1 && int.TryParse(parts[1], out var c) ? c : 10;
                    AnsiConsole.WriteLine(DebugLog.Recent(count));
                    AnsiConsole.MarkupLine($"\n[dim]Log file: {DebugLog.LogPath.EscapeMarkup()}[/]\n");
                    break;
                case "path":
                    AnsiConsole.MarkupLine($"[dim]Log file:[/] {DebugLog.LogPath.EscapeMarkup()}\n");
                    break;
                case "help":
                    AnsiConsole.MarkupLine("[bold]/debug[/]          Show recent 5 errors");
                    AnsiConsole.MarkupLine("[bold]/debug latest[/]   Show full details of most recent error");
                    AnsiConsole.MarkupLine("[bold]/debug list [n][/]  Show n recent errors (default 10)");
                    AnsiConsole.MarkupLine("[bold]/debug path[/]      Show log file path\n");
                    break;
                default:
                    AnsiConsole.MarkupLine($"[yellow]Unknown /debug command:[/] {subcommand.EscapeMarkup()}\n");
                    break;
            }
        }
    }

    private static void ShowVscodeContext()
    {
        var table = new Table();
        table.Title("[green]VS Code Context[/]");
        table.AddColumn("Item");
        table.AddColumn("Value");
        table.AddRow("Terminal", VscodeContext.IsRunningInVscodeTerminal() ? "[green]yes[/]" : "[dim]no[/]");
        table.AddRow("File", VscodeContext.GetDisplayValue(VscodeContext.FilePath));
        table.AddRow("Line", VscodeContext.GetDisplayValue(VscodeContext.Line));
        table.AddRow("Column", VscodeContext.GetDisplayValue(VscodeContext.Column));
        table.AddRow("Selection", string.IsNullOrEmpty(VscodeContext.SelectedText) ? "[dim]not provided[/]" : $"{VscodeContext.SelectedText.Length:N0} chars");
        table.AddRow("Context file", VscodeContext.GetDisplayValue(Environment.GetEnvironmentVariable("SIF_VSCODE_CONTEXT_FILE")));
        table.AddRow("Debug console", VscodeContext.GetDisplayValue(VscodeContext.DebugConsoleFile));
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine("[dim]Editor context is read from SIF_VSCODE_CONTEXT_FILE or SIF_VSCODE_FILE, SIF_VSCODE_LINE, SIF_VSCODE_COLUMN, SIF_VSCODE_SELECTED_TEXT, and SIF_VSCODE_SELECTED_TEXT_B64.[/]\n");
    }

    private static string[]? ResolveTools(string[]? cliTools, AgentConfig config)
    {
        // CLI flag takes highest priority
        if (cliTools?.Length > 0)
            return cliTools;

        // Environment variable
        var envTools = Environment.GetEnvironmentVariable("AGENT_TOOLS");
        if (!string.IsNullOrEmpty(envTools))
            return envTools.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Config file
        if (config.Tools?.Length > 0)
            return config.Tools;

        // Default: keep Roslyn ambient instead of exposing it as model-callable tools.
        return AgentConfig.CreateDefaultTools();
    }

    private static string BuildInitialSystemPrompt(string? cliSystemPrompt, string[]? tools, IReadOnlyList<SkillFile> skills)
    {
        var basePrompt = !string.IsNullOrWhiteSpace(cliSystemPrompt)
            ? cliSystemPrompt
            : BuildDefaultSystemPrompt(tools);

        return SkillStore.BuildSystemPrompt(basePrompt, skills);
    }

    private static string? BuildDefaultSystemPrompt(string[]? tools)
    {
        if (tools is not { Length: > 0 })
            return null;

        var hostSummary = HostCapabilities.BuildSummary();

        // var descriptions = new Dictionary<string, string>
        // {
        //     { "bash", "Run an allowed shell command using Bash on Unix-like systems or PowerShell on Windows" },
        //     { "read", "Read file contents" },
        //     { "edit", "Replace exact text in a file" },
        //     { "write", "Create or overwrite a file" },
        //     { "sleep", "Pause briefly before continuing or retrying" },
        //     { "serve", "Start a local static HTTP server for a directory" },
        //     { "roslyn", "Analyze C# code using Roslyn (find symbols, get diagnostics)" },
        //     { "context", "Store and search large tool results out-of-band" },
        //     { "ctx", "Store and search large tool results out-of-band" },
        // };

        // var toolList = tools.Select(t => descriptions.TryGetValue(t, out var d) ? d : t)
        //     .Aggregate((a, b) => $"{a}, {b}");

        return $"You are Sif, a helpful assistant, with access to these tools: {string.Join(", ", tools)}. " +
               $"Current working directory: {Environment.CurrentDirectory}." +
               (hostSummary is null ? "" : $" {hostSummary}") +
               $" {HostCapabilities.BuildShellSummary()}" +
               "\n\nUse tools proactively: " +
               "\n- Use 'bash' with commands like " + (Environment.OSVersion.Platform == PlatformID.Win32NT ? "dir/Select-String/Get-ChildItem" : "ls/grep/find") +
               "\n- Use 'read' to view file contents" +
               "\n- Use 'edit' to modify files" +
               "\n- Use 'write' to create new files" +
               "\n- Use 'tool_catalog' to list or enable optional native tools before using less common capabilities" +
               "\n- Use 'sleep' to pause briefly before continuing or retrying" +
               "\n- Use 'serve' to start a local static HTTP server; do not start long-running servers with 'bash'" +
               "\n- Use 'ctx_search' and 'ctx_read' when a tool result says large context was stored" +
               "\n- Use 'ctx_index' for large pasted text or generated data that should be searchable later" +
                //"\nNever use JS for greenfield projects." +   
                "\nAfter using tools, summarize your key findings in your final answer. Important details from tool results and reasoning should be restated in natural language so they persist in the conversation history.";
               
    }

    private async Task<int> RunComplete(string[] args)
    {
        var opts = CliParser.ParseArgs(args);
        string? prompt = opts.Positional?.FirstOrDefault();

        if (string.IsNullOrEmpty(prompt))
        {
            if (Console.IsInputRedirected)
            {
                prompt = await Console.In.ReadToEndAsync();
            }
            else
            {
                AnsiConsole.MarkupLine("[yellow]Error:[/] Provide a prompt argument or pipe input via stdin.");
                return 1;
            }
        }

        if (prompt == "-")
            prompt = await Console.In.ReadToEndAsync();

        if (string.IsNullOrEmpty(prompt))
        {
            AnsiConsole.MarkupLine("[yellow]Error:[/] No prompt provided.");
            return 1;
        }

        var config = AgentConfig.Build(opts.BaseUrl, opts.ApiKey, opts.Model, opts.Temperature, opts.MaxTokens, opts.ModelTimeoutSeconds);
        if (opts.Thinking.HasValue)
            config.ThinkingEnabled = opts.Thinking;

        await using var mcpService = new McpService();
        if (config.McpServers?.Count > 0)
        {
            await mcpService.InitializeAsync(config.McpServers);
        }

        var tools = ResolveTools(opts.Tools, config);
        var client = new AgentClient(config, tools, mcpService);
        var skills = SkillStore.Load();
        var systemPrompt = BuildInitialSystemPrompt(opts.SystemPrompt, tools, skills);

        AnsiConsole.MarkupLine($"[dim]Model: {config.Model}[/]");
        if (tools?.Length > 0)
            AnsiConsole.MarkupLine($"[dim]Tools: {string.Join(", ", tools)}[/]");
        if (skills.Count > 0)
            AnsiConsole.MarkupLine($"[dim]Skills: {skills.Count}[/]");
        var mcpToolsCount = mcpService.GetTools().Count;
        if (mcpToolsCount > 0)
            AnsiConsole.MarkupLine($"[dim]MCP Tools: {mcpToolsCount}[/]");
        AnsiConsole.MarkupLine($"[dim]Endpoint: {config.BaseUrl}[/]");
        AnsiConsole.Write(new Markup("[dim]Prompt:[/] "));
        AnsiConsole.WriteLine(prompt.Trim());
        AnsiConsole.WriteLine();
        var promptWithEditorContext = VscodeContext.AppendToUserMessage(prompt);

        try
        {
            if (tools?.Length > 0)
            {
                var history = new List<ChatMessage>();
                if (!string.IsNullOrEmpty(systemPrompt))
                    history.Add(new ChatMessage("system", systemPrompt));
                history.Add(new ChatMessage("user", promptWithEditorContext));
                var (response, tokenCount) = await RunWithEscapeCancel(ct => client.ChatWithToolsAsync(
                    history,
                    ct,
                    streaming: !opts.NoStream));
                var ctxEstimate = ContextCommandHandler.EstimateContextSize(client.LastRequestSnapshot);
                AnsiConsole.MarkupLine($"\n[dim]({tokenCount} tokens, {ctxEstimate} context)[/]");
            }
            else
            {
                var (response, reasoning) = await client.CompleteAsync(promptWithEditorContext, systemPrompt);
                if (!string.IsNullOrEmpty(reasoning))
                {
                    AnsiConsole.MarkupLine("[dim]Thinking:[/]");
                    foreach (var line in reasoning.Trim().Split('\n'))
                        AnsiConsole.MarkupLine("[dim]  " + line.EscapeMarkup() + "[/]");
                    AnsiConsole.MarkupLine("");
                }
                AnsiConsole.MarkupLine("[green]Response:[/]");
                await UiService.DisplayMarkdown(response);
                AnsiConsole.WriteLine();
            }
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[dim]Cancelled.[/]");
            return 130;
        }
        catch (Exception ex)
        {
            var trimmedPrompt = prompt?.Trim() ?? "";
            var promptSnippet = trimmedPrompt.Length > 100 ? trimmedPrompt[..100] : trimmedPrompt;
            var debugPath = DebugLog.Save("complete", ex, promptSnippet.Length > 0 ? promptSnippet : "no prompt");
            AnsiConsole.MarkupLine($"[red]Error:[/] {AgentErrorFormatter.ToUserMessage(ex).EscapeMarkup()}");
            AnsiConsole.MarkupLine($"[dim]Debug saved to {debugPath.EscapeMarkup()}[/]");
            return 1;
        }

        return 0;
    }

    private static async Task<int> RunSetup(string[] args)
    {
        try
        {
            await RunSetupWizard(firstLaunch: false);
            return 0;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("non-interactive", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine("[yellow]Error:[/] The setup wizard requires an interactive terminal.");
            AnsiConsole.MarkupLine("[dim]Use `sif config --set KEY=value` to configure sif from a script.[/]");
            return 1;
        }
    }

    private static bool ShouldRunFirstLaunchSetup(CliArgs opts)
    {
        if (AgentConfig.ConfigFileExists)
            return false;

        if (Console.IsInputRedirected)
            return false;

        if (!string.IsNullOrWhiteSpace(opts.BaseUrl) ||
            !string.IsNullOrWhiteSpace(opts.Model) ||
            !string.IsNullOrWhiteSpace(opts.ApiKey) ||
            opts.Tools is { Length: > 0 } ||
            opts.Thinking.HasValue ||
            opts.Temperature.HasValue ||
            opts.MaxTokens.HasValue ||
            opts.ModelTimeoutSeconds.HasValue)
        {
            return false;
        }

        return !HasAgentEnvironmentOverrides();
    }

    private static bool HasAgentEnvironmentOverrides()
    {
        string[] keys =
        [
            "AGENT_BASE_URL",
            "AGENT_API_KEY",
            "AGENT_MODEL",
            "AGENT_TOOLS",
            "AGENT_MAX_TOKENS",
            "AGENT_TEMPERATURE",
            "AGENT_MODEL_TIMEOUT_SECONDS",
            "AGENT_THINKING_ENABLED"
        ];

        return keys.Any(key => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)));
    }

    private static async Task RunSetupWizard(bool firstLaunch)
    {
        var config = AgentConfig.Load();

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine(firstLaunch
            ? "[green]Welcome to sif.[/] Let's set up your model connection."
            : "[green]sif setup[/]");
        AnsiConsole.MarkupLine($"[dim]Configuration will be saved to {AgentConfig.ConfigPath.EscapeMarkup()}[/]\n");

        var baseUrl = AnsiConsole.Prompt(
            new TextPrompt<string>("API base URL")
                .DefaultValue(config.BaseUrl)
                .Validate(value =>
                {
                    if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    {
                        return ValidationResult.Success();
                    }

                    return ValidationResult.Error("[red]Enter an absolute http or https URL.[/]");
                }));

        var apiKey = AnsiConsole.Prompt(
            new TextPrompt<string>("API key [dim](leave blank for local models)[/]")
                .AllowEmpty()
                .Secret());

        var (useSecure, finalApiKey) = string.IsNullOrWhiteSpace(apiKey)
            ? (false, (string?)null)
            : (true, apiKey);

        var model = await PromptForModelAsync(baseUrl, finalApiKey ?? "", config.Model);

        var tools = AnsiConsole.Prompt(
            new TextPrompt<string>("Tools")
                .DefaultValue(config.Tools is { Length: > 0 }
                    ? string.Join(",", config.Tools)
                    : string.Join(",", AgentConfig.CreateDefaultTools()))
                .Validate(value => string.IsNullOrWhiteSpace(value)
                    ? ValidationResult.Error("[red]Enter at least one tool, or rerun with --tools for a custom set.[/]")
                    : ValidationResult.Success()));

        var thinking = AnsiConsole.Confirm("Show model thinking/reasoning when the backend exposes it?", config.ThinkingEnabled ?? true);

        config.BaseUrl = baseUrl.Trim().TrimEnd('/');
        config.Model = model.Trim();
        config.UseSecureApiKeyStorage = useSecure;
        config.ApiKey = finalApiKey;
        config.Tools = tools.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        config.ThinkingEnabled = thinking;

        if (string.IsNullOrWhiteSpace(config.ApiKey))
            config.UseSecureApiKeyStorage = false;

        AgentConfig.NormalizeProfiles(config);
        config.UpdateActiveProfileFromFlat();
        config.Save();

        AnsiConsole.MarkupLine("\n[green]Configuration saved.[/]");
        if (firstLaunch && AnsiConsole.Confirm("Install the companion VS Code extension?", true))
            InstallVscodeExtension();
        AnsiConsole.MarkupLine("[dim]Run `sif config` to review or `sif setup` to change these values later.[/]\n");
    }

    private static async Task<string> PromptForModelAsync(string baseUrl, string apiKey, string currentModel)
    {
        var models = await AnsiConsole.Status().StartAsync("Fetching provider models...",
            _ => ModelCatalogService.FetchAsync(baseUrl, apiKey));
        if (models.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Could not fetch models from the endpoint; enter the model name manually.[/]");
            return PromptForManualModel(currentModel);
        }

        var manualChoice = new AvailableModel("");
        var choices = models
            .OrderBy(model => string.Equals(model.Id, currentModel, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(model => model.IsLoaded == false ? 1 : 0)
            .ThenBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        choices.Add(manualChoice);

        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<AvailableModel>()
                .Title("Model")
                .PageSize(12)
                .EnableSearch()
                .SearchPlaceholderText("[grey]Type to search models[/]")
                .UseConverter(model => model == manualChoice ? "Enter manually..." :
                    ModelSelection.FormatLabel(model.Id.EscapeMarkup(), model.IsLoaded))
                .AddChoices(choices));

        return selected == manualChoice
            ? PromptForManualModel(currentModel)
            : selected.Id;
    }

    private static string PromptForManualModel(string currentModel)
    {
        return AnsiConsole.Prompt(
            new TextPrompt<string>("Model name")
                .DefaultValue(currentModel)
                .Validate(value => string.IsNullOrWhiteSpace(value)
                    ? ValidationResult.Error("[red]Model name is required.[/]")
                    : ValidationResult.Success()));
    }

    internal sealed record ModelEndpointInfo(int? ContextLength, decimal? OutputPricePerMillion);

    /// <summary>
    /// Build the one-line chat session header summarizing the active model, pricing,
    /// context window, tools, skills, and MCP tools.
    /// </summary>
    private static string BuildChatHeader(AgentConfig config, ModelEndpointInfo modelInfo, string[]? tools, McpService? mcpService, int skillsCount)
    {
        var header = $"[green]sif[/] - [dim]{config.Model} @ {config.BaseUrl}[/]";
        if (modelInfo.OutputPricePerMillion.HasValue)
            header += $"[dim] ${modelInfo.OutputPricePerMillion.Value:F2}/M[/]";
        if (modelInfo.ContextLength.HasValue && config.CompactionThreshold > 0)
            header += $"[dim], ctx-window: {modelInfo.ContextLength.Value:N0}, compact: {config.CompactionThreshold:N0}[/]";
        if (config.ModelTimeoutSeconds.HasValue)
            header += $"[dim], timeout: {config.ModelTimeoutSeconds.Value}s[/]";
        if (tools?.Length > 0)
            header += $"[dim], tools: {string.Join(", ", tools)}[/]";
        if (skillsCount > 0)
            header += $"[dim], skills: {skillsCount}[/]";
        var mcpToolsCount = mcpService?.GetTools().Count ?? 0;
        if (mcpToolsCount > 0)
            header += $"[dim], mcp-tools: {mcpToolsCount}[/]";
        if (VscodeContext.IsRunningInVscodeTerminal())
            header += "[dim], vscode[/]";
        return header;
    }

    /// <summary>
    /// Describe the model endpoint and context sizing for debug log entries, so
    /// context-window failures can be diagnosed without reconstructing the session.
    /// </summary>
    internal static string DescribeContextState(AgentConfig config, AgentClient client, IReadOnlyList<ChatMessage> history)
    {
        static string Format(int? value) => value?.ToString("N0") ?? "unknown";

        var historyChars = history.Sum(m => m.Content.Length);
        var thresholdSource = config.CompactionThresholdConfigured ? "configured" : "auto";
        var charsPerToken = client.ObservedCharactersPerToken?.ToString("0.00") ?? "unknown";
        return $"during conversation; profile={config.CurrentProfile ?? "none"}; model={config.Model}; base_url={config.BaseUrl}; " +
               $"detected_context={Format(config.DetectedContextLength)}; learned_context={Format(client.LearnedContextLength)}; " +
               $"compaction_threshold={config.CompactionThreshold:N0} ({thresholdSource}); " +
               $"history={history.Count:N0} messages, {historyChars:N0} chars, ~{client.EstimateHistoryTokens(history):N0} estimated tokens; " +
               $"last_prompt_tokens={Format(client.LastPromptTokens)}; observed_chars_per_token={charsPerToken}";
    }

    /// <summary>
    /// Adjust the compaction threshold based on the model's reported context length.
    /// Custom configured thresholds are left untouched.
    /// </summary>
    private static void ApplyCompactionThreshold(AgentConfig config, int? contextLength)
    {
        config.DetectedContextLength = contextLength;

        if (config.CompactionThreshold <= 0 || !contextLength.HasValue)
            return;

        // Treat the built-in value as "auto". Keep enough room for the current
        // response while never allowing the automatic threshold to exceed Sif's
        // built-in default. Custom configured thresholds stay explicit.
        if (!config.CompactionThresholdConfigured)
            config.CompactionThreshold = CalculateAutomaticCompactionThreshold(contextLength.Value);
    }

    internal static int CalculateAutomaticCompactionThreshold(int modelContextLength)
    {
        if (modelContextLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(modelContextLength));

        var sixtyPercent = (long)modelContextLength * 60 / 100;
        return (int)Math.Min(AgentConfig.DefaultCompactionThreshold, sixtyPercent);
    }

    private static async Task<ModelEndpointInfo> FetchModelInfoAsync(string baseUrl, string apiKey, string modelId)
    {
        using var http = new HttpClient
        {
            // FetchModelInfoAsync applies one deadline to the complete set of
            // optional endpoint probes instead of waiting once per candidate.
            Timeout = Timeout.InfiniteTimeSpan
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        return await FetchModelInfoAsync(baseUrl, modelId, http, StartupModelProbeTimeout);
    }

    internal static async Task<ModelEndpointInfo> FetchModelInfoAsync(
        string baseUrl,
        string modelId,
        HttpClient http,
        TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        decimal? discoveredOutputPrice = null;
        using var timeoutCts = new CancellationTokenSource(timeout);
        foreach (var url in GetModelEndpointCandidates(baseUrl))
        {
            try
            {
                using var response = await http.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);
                if (!response.IsSuccessStatusCode)
                    continue;

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
                if (TryReadModelEndpointInfo(doc.RootElement, modelId) is { } info)
                {
                    discoveredOutputPrice ??= info.OutputPricePerMillion;
                    if (info.ContextLength.HasValue)
                        return new ModelEndpointInfo(info.ContextLength, discoveredOutputPrice);
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ignore endpoint probe failures; callers fall back to defaults.
            }
        }

        return new ModelEndpointInfo(null, discoveredOutputPrice);
    }

    /// <summary>
    /// Read model metadata from OpenAI-compatible model lists as well as LM
    /// Studio's native v1/v0 lists. Native metadata exposes the context length
    /// of the loaded instance, which may be lower than the model-file maximum.
    /// </summary>
    internal static ModelEndpointInfo? TryReadModelEndpointInfo(JsonElement root, string modelId)
    {
        JsonElement models;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            models = data;
        else if (root.TryGetProperty("models", out var nativeModels) && nativeModels.ValueKind == JsonValueKind.Array)
            models = nativeModels;
        else
            return null;

        foreach (var item in models.EnumerateArray())
        {
            var id = TryReadStringProperty(item, "id") ?? TryReadStringProperty(item, "key");
            if (!string.Equals(id, modelId, StringComparison.OrdinalIgnoreCase))
                continue;

            var contextLength = TryReadLoadedContextLength(item, modelId) ?? TryReadContextLength(item);
            var outputPrice = TryReadOutputPricePerMillion(item);
            if (contextLength.HasValue || outputPrice.HasValue)
                return new ModelEndpointInfo(contextLength, outputPrice);
        }

        return null;
    }

    private static int? TryReadLoadedContextLength(JsonElement model, string modelId)
    {
        if (TryReadIntProperty(model, "loaded_context_length", out var loadedContextLength))
            return loadedContextLength;

        if (!model.TryGetProperty("loaded_instances", out var instances) || instances.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement? firstLoaded = null;
        foreach (var instance in instances.EnumerateArray())
        {
            firstLoaded ??= instance;
            var instanceId = TryReadStringProperty(instance, "id");
            if (string.Equals(instanceId, modelId, StringComparison.OrdinalIgnoreCase) &&
                TryReadInstanceContextLength(instance, out var matchingContextLength))
                return matchingContextLength;
        }

        return firstLoaded.HasValue && TryReadInstanceContextLength(firstLoaded.Value, out var firstContextLength)
            ? firstContextLength
            : null;
    }

    private static bool TryReadInstanceContextLength(JsonElement instance, out int contextLength)
    {
        contextLength = 0;
        return instance.TryGetProperty("config", out var instanceConfig) &&
               instanceConfig.ValueKind == JsonValueKind.Object &&
               TryReadIntProperty(instanceConfig, "context_length", out contextLength);
    }

    private static string? TryReadStringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static decimal? TryReadOutputPricePerMillion(JsonElement model)
    {
        // OpenRouter and compatible endpoints expose pricing under a "pricing" object.
        // "completion" is the per-token output price in USD; multiply by 1M for per-million.
        if (!model.TryGetProperty("pricing", out var pricing) || pricing.ValueKind != JsonValueKind.Object)
            return null;

        if (!pricing.TryGetProperty("completion", out var completionEl))
            return null;

        string? raw = completionEl.ValueKind switch
        {
            JsonValueKind.String => completionEl.GetString(),
            JsonValueKind.Number => completionEl.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };

        if (raw is null || !decimal.TryParse(raw, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var perToken))
            return null;

        if (perToken <= 0) return null;

        return perToken * 1_000_000m;
    }

    private static int? TryReadContextLength(JsonElement model)
    {
        var names = new[]
        {
            "context_length",
            "max_context_length",
            "context_window",
            "max_context_window",
            "max_model_len",
            "max_sequence_length",
            "max_position_embeddings",
            "n_ctx"
        };

        foreach (var name in names)
        {
            if (TryReadIntProperty(model, name, out var value))
                return value;
        }

        if (model.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (TryReadIntProperty(metadata, name, out var value))
                    return value;
            }
        }

        return null;
    }

    private static bool TryReadIntProperty(JsonElement element, string name, out int value)
    {
        value = 0;
        if (!element.TryGetProperty(name, out var property))
            return false;

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value) && value > 0)
            return true;

        if (property.ValueKind == JsonValueKind.String &&
            int.TryParse(property.GetString(), out value) &&
            value > 0)
            return true;

        value = 0;
        return false;
    }

    private static IEnumerable<string> GetModelEndpointCandidates(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed))
            yield break;

        yield return $"{trimmed}/models";

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(uri)
                {
                    Path = string.IsNullOrWhiteSpace(path) || path == "/"
                        ? "/v1/models"
                        : $"{path}/v1/models",
                    Query = ""
                };
                yield return builder.Uri.ToString();
            }

            // LM Studio's OpenAI-compatible /v1/models response intentionally
            // contains only identifiers. Its native endpoints expose the loaded
            // instance context, so probe those as fallbacks.
            var nativeBuilder = new UriBuilder(uri)
            {
                Path = "/api/v1/models",
                Query = ""
            };
            yield return nativeBuilder.Uri.ToString();

            nativeBuilder.Path = "/api/v0/models";
            yield return nativeBuilder.Uri.ToString();
        }
    }

    private async Task<int> RunConfig(string[] args)
    {
        var config = AgentConfig.Load();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? value = null;

            if (arg.StartsWith("-s=") || arg.StartsWith("--set="))
            {
                value = arg[(arg.StartsWith("-s=") ? 3 : 6)..];
            }
            else if ((arg == "-s" || arg == "--set") && i + 1 < args.Length)
            {
                value = args[++i];
            }

            if (value == null)
                continue;

            var parts = value.Split('=', 2);
            if (parts.Length == 2)
            {
                config.ApplyValue(parts[0], parts[1]);
                config.Save();
                AnsiConsole.MarkupLine("[green]Configuration updated.[/]\n");
            }
        }

        var table = new Table();
        table.AddColumn("Key");
        table.AddColumn("Value");
        table.AddColumn("Source");

        var sources = new[]
        {
            ("AGENT_BASE_URL", "Base URL", config.BaseUrl),
            ("AGENT_API_KEY", "API Key", config.ApiKey),
            ("AGENT_MODEL", "Model", config.Model),
            ("AGENT_MAX_TOKENS", "Max Tokens", config.MaxTokens?.ToString() ?? "default"),
            ("AGENT_TEMPERATURE", "Temperature", config.Temperature?.ToString() ?? "default"),
            ("AGENT_MODEL_TIMEOUT_SECONDS", "Model timeout", config.ModelTimeoutSeconds?.ToString() ?? "SDK default"),
            ("AGENT_THINKING_ENABLED", "Thinking", config.ThinkingEnabled?.ToString() ?? "default"),
            ("AGENT_LOOP_DETECTED_MESSAGE", "Loop detected message", config.LoopDetectedMessage.EscapeMarkup()),
            ("AGENT_COMPACTION_THRESHOLD", "Compaction threshold", config.CompactionThreshold.ToString()),
            ("AGENT_UPDATE_CHECK_ENABLED", "Update check", config.UpdateCheckEnabled.ToString()),
            ("AGENT_AUTO_UPDATE_ENABLED", "Auto-update", config.AutoUpdateEnabled.ToString()),
            ("AGENT_AUTO_UPDATE_SOURCE", "Auto-update source", config.AutoUpdateSource ?? DefaultNuGetSource),
            ("AGENT_TOOLS", "Tools", config.Tools is { Length: > 0 } ? string.Join(",", config.Tools) : "default"),
            ("AGENT_SHELL_ALLOWED_COMMANDS", "Shell allowed commands", config.ShellAllowedCommands is { Length: > 0 } ? string.Join(",", config.ShellAllowedCommands) : "default"),
        };

        foreach (var (key, label, value) in sources)
        {
            var masked = key.Contains("KEY", StringComparison.OrdinalIgnoreCase)
                ? (string.IsNullOrEmpty(value) ? "" : new string('*', Math.Min(value.Length, 4)))
                : value ?? "";
            table.AddRow(label, masked, $"[dim]{key}[/]");
        }

        AnsiConsole.Write(table);
        return 0;
    }

    private static async Task<int> RunUpdate(string[] args)
    {
        var config = AgentConfig.Load();
        var assumeYes = args.Any(a => a is "-y" or "--yes");
        var explicitSource = args.FirstOrDefault(a => !a.StartsWith('-'));
        var install = InstallInfo.FromAssembly();
        var canPrompt = !Console.IsInputRedirected;
        bool Approve(string prompt)
        {
            if (assumeYes)
                return true;
            if (canPrompt)
                return AnsiConsole.Confirm(prompt);
            AnsiConsole.MarkupLine("[yellow]Not running in a terminal; pass -y to update without confirmation.[/]");
            return false;
        }

        // An explicit feed, or a build that does not know its origin (a developer
        // build or an older release), updates the NuGet tool as before.
        if (explicitSource is not null || (!install.IsNuGet && !install.IsSource))
        {
            var source = explicitSource ?? ResolveUpdateSource(config);
            var target = install with { Origin = InstallInfo.NuGetOrigin };
            if (!Approve($"Run dotnet tool update using {(source ?? "the default sources").EscapeMarkup()}?"))
                return 0;
            return StartUpdateAndExit(target, source);
        }

        AnsiConsole.MarkupLine($"[dim]Installed: {install.Describe().EscapeMarkup()} from {DescribeOrigin(install).EscapeMarkup()}[/]");
        var update = await AnsiConsole.Status().StartAsync("Checking for updates...",
            _ => UpdateChecker.CheckAsync(install, force: true));
        if (update is null)
        {
            AnsiConsole.MarkupLine("[green]sif is up to date[/] [dim](or the update source could not be reached).[/]");
            return 0;
        }

        AnsiConsole.MarkupLine($"[yellow]sif {update.LatestDisplay.EscapeMarkup()} is available.[/]");
        if (!Approve("Update now?"))
            return 0;
        return StartUpdateAndExit(install, ResolveUpdateSource(config));
    }

    /// <summary>
    /// Offers an update found at the install origin when chat starts. Returns
    /// true when an update was started and sif must exit so its files can be replaced.
    /// </summary>
    private static async Task<bool> MaybeOfferUpdateAsync(AgentConfig config)
    {
        if (!config.UpdateCheckEnabled || Console.IsInputRedirected || Console.IsOutputRedirected)
            return false;

        var install = InstallInfo.FromAssembly();
        if (!install.IsNuGet && !install.IsSource)
            return false;

        var update = await UpdateChecker.CheckAsync(install, force: false);
        if (update is null)
            return false;

        AnsiConsole.MarkupLine(
            $"[yellow]A newer sif is available from {DescribeOrigin(install).EscapeMarkup()}:[/] " +
            $"{update.LatestDisplay.EscapeMarkup()} [dim](installed {install.Describe().EscapeMarkup()})[/]");

        if (!config.AutoUpdateEnabled &&
            !AnsiConsole.Prompt(new ConfirmationPrompt("Update now? sif will exit and reinstall") { DefaultValue = false }))
        {
            AnsiConsole.MarkupLine("[dim]Run 'sif update' any time. Set AGENT_UPDATE_CHECK_ENABLED=false to stop these checks.[/]\n");
            return false;
        }

        return StartUpdateAndExit(install, ResolveUpdateSource(config)) == 0;
    }

    private static int StartUpdateAndExit(InstallInfo install, string? nugetSource)
    {
        if (!UpdateChecker.StartUpdateAfterExit(install, nugetSource))
        {
            AnsiConsole.MarkupLine("[red]Could not start the updater.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine("[dim]sif is exiting so it can be updated. The updater prints its progress below.[/]");
        return 0;
    }

    private static string DescribeOrigin(InstallInfo install)
        => install.IsSource ? $"{install.Repo} ({install.Ref})" : "nuget.org";

    private static string? ResolveUpdateSource(AgentConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.AutoUpdateSource))
            return config.AutoUpdateSource;

        var repoRoot = FindRepositoryRoot();
        if (repoRoot is null)
            return null;

        var localFeed = Path.Combine(repoRoot, "nupkg");
        return Directory.Exists(localFeed) ? localFeed : null;
    }

    private static string? FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "sif.agent.csproj")) &&
                File.Exists(Path.Combine(dir.FullName, "build.sh")))
                return dir.FullName;

            dir = dir.Parent;
        }
        return null;
    }

    private static async Task<int> RunSecure(string[] args)
    {
        var credentialStore = SecureCredentialStoreFactory.Create();
        var config = AgentConfig.Load();

        if (args.Length == 0 || args[0] == "help")
        {
            AnsiConsole.MarkupLine("[bold]sif secure[/] - Manage secure API key storage");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("  [bold]migrate[/]  Move all API keys (global and profiles) to secure storage");
            AnsiConsole.MarkupLine("  [bold]status[/]   Show status of secure API key storage");
            AnsiConsole.MarkupLine("  [bold]clear[/]    Clear secure storage");
            AnsiConsole.MarkupLine("  [bold]restore[/]  Restore API keys from secure storage (not recommended)");
            return 0;
        }

        var subcommand = args[0].ToLowerInvariant();

        switch (subcommand)
        {
            case "migrate":
                bool migrationsPerformed = false;

                // Migrate providers (API keys are now stored on providers, not profiles)
                foreach (var provider in config.Providers.Values)
                {
                    if (!string.IsNullOrEmpty(provider.ApiKey))
                    {
                        var credentialName = $"api-key-{provider.Name}";
                        // Only drop the plain-text key once it can be read back unchanged.
                        var success = await credentialStore.StoreAsync(credentialName, provider.ApiKey)
                            && await credentialStore.RetrieveAsync(credentialName) == provider.ApiKey;
                        if (success)
                        {
                            provider.ApiKey = null;
                            provider.UseSecureApiKeyStorage = true;
                            migrationsPerformed = true;
                        }
                        else
                        {
                            AnsiConsole.MarkupLine($"[red]✗ Failed to migrate API key for provider '{provider.Name}'[/]");
                        }
                    }
                }

                if (migrationsPerformed)
                {
                    config.Save();
                    AnsiConsole.MarkupLine("[green]✓ All API keys migrated to secure storage.[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine("[yellow]No plain-text API keys found to migrate.[/]");
                }
                return 0;

            case "status":
                AnsiConsole.MarkupLine($"[bold]Secure Credential Storage Status[/] [dim]({credentialStore.StorageType})[/]");
                var table = new Table();
                table.AddColumn("Type");
                table.AddColumn("Name");
                table.AddColumn("Secure");
                
                foreach(var p in config.Providers.Values)
                {
                    table.AddRow("Provider", p.Name, p.UseSecureApiKeyStorage ? "[green]Yes[/]" : "[red]No[/]");
                }
                AnsiConsole.Write(table);
                return 0;

            case "clear":
                // ... (implementation for clearing all keys)
                AnsiConsole.MarkupLine("[yellow]Clear command not yet fully implemented for all keys.[/]");
                return 1;

            case "restore":
                // ... (implementation for restoring keys)
                AnsiConsole.MarkupLine("[yellow]Restore command not yet fully implemented for all keys.[/]");
                return 1;

            default:
                AnsiConsole.MarkupLine($"[red]Unknown secure command: {subcommand}[/]");
                return 1;
        }
    }

    private static async Task<int> RunModels(string[] args)
    {
        var config = AgentConfig.Load();

        if (args.Length == 0 || args[0] == "list")
        {
            ShowModelsList(config);
            return 0;
        }

        var subcommand = args[0];

        return subcommand switch
        {
            "add" => await AddProfile(config, args.Skip(1).ToArray()),
            "switch" => await SwitchProfile(config, args.Skip(1).ToArray()),
            "remove" => RemoveProfile(config, args.Skip(1).ToArray()),
            _ => ShowHelpAndExit("Unknown subcommand. Use: add, switch, remove, list"),
        };
    }

    private static void ShowModelsList(AgentConfig config)
    {
        var profiles = config.Profiles;
        if (profiles.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No profiles configured. Use 'sif models add <name> --url <url> --model <model>' to add one.[/]");
            AnsiConsole.MarkupLine("[dim]Or use 'sif setup' for interactive setup.[/]");
            return;
        }

        AnsiConsole.MarkupLine($"[bold]Model Profiles[/] [dim](current: {config.CurrentProfile ?? "default"})[/]");
        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Name");
        table.AddColumn("Model");
        table.AddColumn("Provider");
        table.AddColumn("Compact");
        table.AddColumn("Active");

        foreach (var (name, profile) in profiles.OrderBy(p => p.Key))
        {
            var isActive = (config.CurrentProfile ?? "default") == name;
            var compactLabel = profile.CompactionThreshold.HasValue
                ? $"{profile.CompactionThreshold.Value / 1000:0.0}k"
                : "[dim]global[/]";

            table.AddRow(
                isActive ? $"[bold]{name.EscapeMarkup()}[/]" : name.EscapeMarkup(),
                profile.Model.EscapeMarkup(),
                profile.Provider?.EscapeMarkup() ?? "[dim](none)[/]",
                compactLabel,
                isActive ? "[green]✓[/]" : "");
        }

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]Use 'sif models switch' to browse models, or 'sif models switch <name>' to change profiles.[/]");
        AnsiConsole.MarkupLine("[dim]Use 'sif models add <name> --url <url> --model <model> [--compact <tokens>] [--timeout <seconds>]' to add a profile.[/]");
        AnsiConsole.MarkupLine("[dim]Use 'sif models remove <name>' to delete a profile.[/]");
    }

    private static async Task<int> AddProfile(AgentConfig config, string[] args)
    {
        if (args.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Usage: sif models add <name> --url <url> --model <model> [--key <key>] [--compact <threshold>] [--timeout <seconds>][/]");
            return 1;
        }

        var name = args[0];
        string? baseUrl = null, apiKey = null, model = null;
        int? compactThreshold = null;
        int? modelTimeoutSeconds = null;
        bool nextIsValue = false;
        string? pendingFlag = null;

        for (var i = 1; i < args.Length; i++)
        {
            if (nextIsValue)
            {
                nextIsValue = false;
                if (pendingFlag == "--url" || pendingFlag == "-u") baseUrl = args[i];
                else if (pendingFlag == "--key" || pendingFlag == "-k") apiKey = args[i];
                else if (pendingFlag == "--model" || pendingFlag == "-m") model = args[i];
                else if (pendingFlag == "--compact" || pendingFlag == "--compact-threshold")
                {
                    if (int.TryParse(args[i], out var compact)) compactThreshold = compact;
                }
                else if (pendingFlag == "--timeout" || pendingFlag == "--model-timeout")
                {
                    if (int.TryParse(args[i], out var timeout)) modelTimeoutSeconds = timeout;
                }
                pendingFlag = null;
                continue;
            }

            if (args[i] is "--url" or "-u" or "--key" or "-k" or "--model" or "-m" or "--compact" or "--compact-threshold" or "--timeout" or "--model-timeout")
            {
                nextIsValue = true;
                pendingFlag = args[i];
                continue;
            }

            if (args[i].StartsWith("--url=")) baseUrl = args[i]["--url=".Length..];
            else if (args[i].StartsWith("-u=")) baseUrl = args[i][3..];
            else if (args[i].StartsWith("--key=")) apiKey = args[i]["--key=".Length..];
            else if (args[i].StartsWith("-k=")) apiKey = args[i][3..];
            else if (args[i].StartsWith("--model=")) model = args[i]["--model=".Length..];
            else if (args[i].StartsWith("-m=")) model = args[i][3..];
            else if (args[i].StartsWith("--compact="))
            {
                var val = args[i]["--compact=".Length..];
                if (int.TryParse(val, out var compact)) compactThreshold = compact;
            }
            else if (args[i].StartsWith("--compact-threshold="))
            {
                var val = args[i]["--compact-threshold=".Length..];
                if (int.TryParse(val, out var compact)) compactThreshold = compact;
            }
            else if (args[i].StartsWith("--timeout="))
            {
                var val = args[i]["--timeout=".Length..];
                if (int.TryParse(val, out var timeout)) modelTimeoutSeconds = timeout;
            }
            else if (args[i].StartsWith("--model-timeout="))
            {
                var val = args[i]["--model-timeout=".Length..];
                if (int.TryParse(val, out var timeout)) modelTimeoutSeconds = timeout;
            }
        }

        if (string.IsNullOrEmpty(baseUrl))
        {
            AnsiConsole.MarkupLine("[yellow]--url is required.[/]");
            return 1;
        }
        if (string.IsNullOrEmpty(model))
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
            {
                AnsiConsole.MarkupLine("[yellow]--model is required in a non-interactive terminal.[/]");
                return 1;
            }
            model = await PromptForModelAsync(baseUrl, apiKey ?? "", config.Model);
        }

        if (config.Profiles.ContainsKey(name))
        {
            if (!AnsiConsole.Confirm($"Profile '{name.EscapeMarkup()}' already exists. Overwrite?", false))
                return 1;
        }

        // Create or update the provider
        var providerName = name;
        config.Providers[providerName] = new ProviderConfig
        {
            Name = providerName,
            BaseUrl = baseUrl.TrimEnd('/'),
            ApiKey = string.IsNullOrEmpty(apiKey) ? null : apiKey,
            TimeoutSeconds = modelTimeoutSeconds
        };

        config.Profiles[name] = new ModelProfile
        {
            Name = name,
            Provider = providerName,
            Model = model,
            Temperature = null,
            MaxTokens = null,
            ThinkingEnabled = true,
            CompactionThreshold = compactThreshold
        };

        // If this is the first profile or user wants to switch to it, make it active
        if (config.CurrentProfile == null || config.Profiles.Count == 1)
            config.CurrentProfile = name;

        config.Save();
        AnsiConsole.MarkupLine($"[green]Profile '{name.EscapeMarkup()}' saved.[/]");
        return 0;
    }

    private static async Task<int> SwitchProfile(AgentConfig config, string[] args)
    {
        var name = args.Length == 0 ? await PromptForModelProfile(config) : args[0];
        if (name is null)
            return 0;
        if (TrySwitchProfile(config, name))
            return 0;

        AnsiConsole.MarkupLine($"[red]Profile '{name.EscapeMarkup()}' not found. Use 'sif models list' to see available profiles.[/]");
        return 1;
    }

    private static int RemoveProfile(AgentConfig config, string[] args)
    {
        if (args.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Usage: sif models remove <name>[/]");
            return 1;
        }

        var name = args[0];
        if (!config.Profiles.ContainsKey(name))
        {
            AnsiConsole.MarkupLine($"[red]Profile '{name.EscapeMarkup()}' not found.[/]");
            return 1;
        }

        var force = args.Length > 1 && (args[1] is "-y" or "--yes" or "--force");

        if (config.Profiles.Count == 1)
        {
            AnsiConsole.MarkupLine("[yellow]Cannot remove the last profile. Use 'sif config --set' to change settings instead.[/]");
            return 1;
        }

        if (!force && !AnsiConsole.Confirm($"Remove profile '{name.EscapeMarkup()}'?", false))
            return 1;

        config.Profiles.Remove(name);

        if (config.CurrentProfile == name)
        {
            config.CurrentProfile = config.Profiles.Keys.First();
            AnsiConsole.MarkupLine($"[dim]Switched to profile '{config.CurrentProfile.EscapeMarkup()}' (was active).[/]");
        }

        config.Save();
        AnsiConsole.MarkupLine($"[green]Profile '{name.EscapeMarkup()}' removed.[/]");
        return 0;
    }

    private static int ShowHelpAndExit(string message)
    {
        AnsiConsole.MarkupLine($"[yellow]{message.EscapeMarkup()}[/]");
        return 1;
    }

    private static int RunVscode(string[] args)
    {
        var command = args.FirstOrDefault()?.ToLowerInvariant();
        switch (command)
        {
            case null:
            case "":
            case "help":
            case "-h":
            case "--help":
                AnsiConsole.MarkupLine("[bold]sif vscode[/] - Manage the companion VS Code extension");
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("  [bold]install[/]  Install or update the extension");
                AnsiConsole.MarkupLine("  [bold]remove[/]   Remove the extension");
                AnsiConsole.MarkupLine("  [bold]status[/]   Show extension install status");
                return 0;
            case "install":
            case "update":
                InstallVscodeExtension();
                return 0;
            case "remove":
            case "uninstall":
                RemoveVscodeExtension();
                return 0;
            case "status":
                ShowVscodeExtensionStatus();
                return 0;
            default:
                return ShowHelpAndExit($"Unknown vscode command: {command}");
        }
    }

    private static void InstallVscodeExtension()
    {
        const string extensionId = "sif.sif-vscode";
        const string packageResource = "sif.vscode.package.json";
        const string extensionResource = "sif.vscode.extension.js";
        const string readmeResource = "sif.vscode.README.md";

        var packageJson = ReadEmbeddedResource(packageResource);
        var extensionJs = ReadEmbeddedResource(extensionResource);
        var readme = ReadEmbeddedResource(readmeResource);

        var version = ReadVscodeExtensionVersion(packageJson);
        var installDir = Path.Combine(GetVscodeExtensionsRoot(), $"{extensionId}-{version}");

        RemoveVscodeExtension();

        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "package.json"), packageJson);
        File.WriteAllText(Path.Combine(installDir, "extension.js"), extensionJs);
        File.WriteAllText(Path.Combine(installDir, "README.md"), readme);

        AnsiConsole.MarkupLine($"[green]VS Code extension installed:[/] {installDir.EscapeMarkup()}");
        AnsiConsole.MarkupLine("[dim]Restart VS Code if it is already running.[/]");
    }

    private static string ReadEmbeddedResource(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource not found: {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string ReadVscodeExtensionVersion(string packageJson)
    {
        using var doc = JsonDocument.Parse(packageJson);
        return doc.RootElement.TryGetProperty("version", out var version) &&
               !string.IsNullOrWhiteSpace(version.GetString())
            ? version.GetString()!
            : "0.1.0";
    }

    private static void ShowVscodeExtensionStatus()
    {
        const string extensionPrefix = "sif.sif-vscode-";
        var extensionsRoot = GetVscodeExtensionsRoot();

        if (!Directory.Exists(extensionsRoot))
        {
            AnsiConsole.MarkupLine("[yellow]VS Code extensions directory was not found.[/]");
            AnsiConsole.MarkupLine($"[dim]{extensionsRoot.EscapeMarkup()}[/]");
            return;
        }

        var installs = Directory.EnumerateDirectories(extensionsRoot, extensionPrefix + "*").ToArray();
        if (installs.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]The sif VS Code extension is not installed.[/]");
            AnsiConsole.MarkupLine("[dim]Run `sif vscode install` to install it.[/]");
            return;
        }

        foreach (var install in installs)
            AnsiConsole.MarkupLine($"[green]Installed:[/] {install.EscapeMarkup()}");
    }

    private static async Task<int> RunUninstall(string[] args)
    {
        var force = args.Any(arg => arg is "-y" or "--yes" or "--force");
        var removeConfig = args.Any(arg => arg is "--config" or "--remove-config");

        if (!force)
        {
            AnsiConsole.MarkupLine("[yellow]This will uninstall the sif global tool and remove the companion VS Code extension.[/]");
            if (removeConfig)
                AnsiConsole.MarkupLine($"[yellow]It will also delete {AgentConfig.ConfigPath.EscapeMarkup()}.[/]");

            if (!AnsiConsole.Confirm("Continue?", false))
            {
                AnsiConsole.MarkupLine("[dim]Uninstall cancelled.[/]");
                return 1;
            }
        }

        RemoveVscodeExtension();

        if (removeConfig)
            RemoveConfigFile();

        AnsiConsole.MarkupLine("[dim]Removing .NET global tool package sif.agent...[/]");
        var result = await RunProcessAsync("dotnet", ["tool", "uninstall", "--global", "sif.agent"]);
        if (result.ExitCode == 0)
        {
            if (!string.IsNullOrWhiteSpace(result.Output))
                AnsiConsole.WriteLine(result.Output.Trim());
            AnsiConsole.MarkupLine("[green]sif uninstalled.[/]");
            return 0;
        }

        var combined = string.Join('\n', new[] { result.Output, result.Error }.Where(text => !string.IsNullOrWhiteSpace(text))).Trim();
        AnsiConsole.MarkupLine("[red]Failed to uninstall sif.agent.[/]");
        if (!string.IsNullOrWhiteSpace(combined))
            AnsiConsole.WriteLine(combined);
        return result.ExitCode == 0 ? 1 : result.ExitCode;
    }

    private static void RemoveVscodeExtension()
    {
        const string extensionPrefix = "sif.sif-vscode-";
        var extensionsRoot = GetVscodeExtensionsRoot();

        if (!Directory.Exists(extensionsRoot))
            return;

        foreach (var dir in Directory.EnumerateDirectories(extensionsRoot, extensionPrefix + "*"))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                AnsiConsole.MarkupLine($"[dim]Removed VS Code extension: {dir.EscapeMarkup()}[/]");
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[yellow]Warning:[/] Could not remove VS Code extension {dir.EscapeMarkup()}: {ex.Message.EscapeMarkup()}");
            }
        }
    }

    private static string GetVscodeExtensionsRoot()
    {
        var extensionsRoot = Environment.GetEnvironmentVariable("VSCODE_EXTENSIONS");
        return string.IsNullOrWhiteSpace(extensionsRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".vscode", "extensions")
            : extensionsRoot;
    }

    private static void RemoveConfigFile()
    {
        try
        {
            if (File.Exists(AgentConfig.ConfigPath))
            {
                File.Delete(AgentConfig.ConfigPath);
                AnsiConsole.MarkupLine($"[dim]Removed config: {AgentConfig.ConfigPath.EscapeMarkup()}[/]");
            }
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[yellow]Warning:[/] Could not remove config: {ex.Message.EscapeMarkup()}");
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunProcessAsync(string fileName, string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi);
        if (process == null)
            return (1, "", $"Failed to start {fileName}.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await outputTask, await errorTask);
    }

    private readonly record struct SlashSuggestion(string Insert, string Display, string Description);

    private static readonly (string Name, string Description, bool TakesArgs)[] ChatSlashCommands =
    [
        ("/help", "Show available commands", false),
        ("/clear", "Clear conversation history and the active goal; keep the system prompt", false),
        ("/compact", "Summarize older conversation history now", false),
        ("/context", "Show the last model request and persisted-state summary", true),
        ("/goal", "Set, inspect, or clear a session goal", true),
        ("/model", "Select a saved profile or provider model, or switch by name", true),
        ("/resume", "Load a saved conversation", true),
        ("/sys", "Change the system prompt", true),
        ("/vscode", "Show detected VS Code terminal/editor context", false),
        ("/debug", "Show recent errors", true),
        ("/quit", "Exit the chat session", false),
        ("/exit", "Exit the chat session", false),
    ];

    private static readonly Dictionary<string, (string Name, string Description, bool TakesArgs)[]> ChatSlashSubcommands =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["/context"] =
            [
                ("stats", "Show the last model request and persisted-state summary", false),
                ("full", "Show the complete last model request and tool schemas", false),
                ("history", "Show persisted conversation history", false),
                ("list", "List stored context entries", false),
                ("search", "Search stored context", true),
                ("read", "Read a stored entry by id, optionally focused by query", true),
                ("delete", "Delete a stored context entry", true),
                ("drop", "Remove recent non-system chat messages", true),
                ("clear", "Clear conversation history and keep the system prompt", false),
                ("clear-history", "Clear conversation history and keep the system prompt", false),
                ("clear-store", "Delete stored context entries for this session", false),
                ("clear all", "Clear chat history and stored context", false),
                ("help", "Show available commands", false),
            ],
            ["/model"] =
            [
                ("list", "List model profiles and show current one", false),
            ],
            ["/goal"] =
            [
                ("clear", "Clear the active goal", false),
            ],
            ["/debug"] =
            [
                ("latest", "Show full details of the most recent error", false),
                ("list", "Show recent error entries", false),
            ],
        };

    private static List<SlashSuggestion> ComputeSlashSuggestions(string text)
    {
        if (text.Length == 0 || text[0] != '/' || text.Contains('\n'))
            return [];

        var firstSpace = text.IndexOf(' ');
        if (firstSpace < 0)
        {
            return ChatSlashCommands
                .Where(c => c.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                .Select(c => new SlashSuggestion(c.Name + (c.TakesArgs ? " " : ""), c.Name, c.Description))
                .Take(8)
                .ToList();
        }

        var head = text[..firstSpace];
        if (!ChatSlashSubcommands.TryGetValue(head, out var subs))
            return [];

        var rest = text[(firstSpace + 1)..].TrimStart();
        return subs
            .Where(s => s.Name.StartsWith(rest, StringComparison.OrdinalIgnoreCase))
            .Select(s => new SlashSuggestion(
                head + " " + s.Name + (s.TakesArgs ? " " : ""),
                head + " " + s.Name,
                s.Description))
            .Take(8)
            .ToList();
    }

    // Pressing Enter on a partial top-level command (e.g. "/c") runs the
    // highlighted suggestion ("/clear") instead of submitting the fragment.
    // Subcommands and arguments are left alone so free-form text is never rewritten.
    internal static string ResolveSlashSubmission(string text, int suggestionIndex = 0)
    {
        if (text.Contains(' '))
            return text;

        var suggestions = ComputeSlashSuggestions(text);
        if (suggestions.Count == 0 || suggestions.Any(s => s.Display.Equals(text, StringComparison.OrdinalIgnoreCase)))
            return text;

        return suggestions[Math.Clamp(suggestionIndex, 0, suggestions.Count - 1)].Display;
    }

    private async Task<string?> ReadChatInputAsync(Lazy<List<string>> files, List<string> inputHistory)
    {
        const string PromptText = "> ";
        const string PromptMarkup = "[blue]>[/] ";
        var sb = new StringBuilder();
        int cursor = 0;
        int historyIndex = inputHistory.Count;
        string? historyDraft = null;
        int renderedRowCount = 1;
        int renderedCursorRow = 0;
        var currentSuggestions = new List<SlashSuggestion>();
        int suggestionIndex = 0;
        bool suggestionNavigated = false;
        bool suggestionsDismissed = false;
        bool suggestionNavigationInProgress = false;
        string suggestionFilter = "";
        bool redrawPending = false;

        void Redraw()
        {
            var width = Math.Max(Console.WindowWidth - 1, 1);
            var indent = PromptText.Length; // visible characters in "> "
            var effectiveWidth = Math.Max(width - indent, 1);
            var text = sb.ToString();

            // While arrowing through suggestions the input holds the highlighted
            // command, but the list stays filtered by what was originally typed.
            if (!suggestionNavigationInProgress && text != suggestionFilter)
            {
                suggestionFilter = text;
                suggestionsDismissed = false;
                suggestionNavigated = false;
                suggestionIndex = 0;
            }
            currentSuggestions = suggestionsDismissed ? [] : ComputeSlashSuggestions(suggestionFilter);
            if (suggestionIndex >= currentSuggestions.Count)
                suggestionIndex = 0;

            var lines = text.Split('\n');
            var wrappedLines = lines
                .Select(line => TerminalInputLayout.WrapLine(line, effectiveWidth))
                .ToList();
            var visibleLines = wrappedLines.Sum(line => line.Count);
            var cursorPosition = TerminalInputLayout.GetCursorPosition(text, cursor, effectiveWidth, indent);

            // Move from the old cursor position back to the top of the previous render.
            for (int i = 0; i < renderedCursorRow; i++)
                Console.Write("\x1b[A");

            // Clear the whole previous render, including rows left behind after deletions.
            Console.Write("\r");
            for (int i = 0; i < renderedRowCount; i++)
            {
                Console.Write("\x1b[2K");
                if (i < renderedRowCount - 1)
                    Console.Write("\x1b[B");
            }

            for (int i = 0; i < renderedRowCount - 1; i++)
                Console.Write("\x1b[A");

            // Re-render from scratch and wrap manually so long input lines have stable rows.
            AnsiConsole.Write(new Markup(PromptMarkup));
            for (int i = 0; i < wrappedLines.Count; i++)
            {
                var segments = wrappedLines[i];
                for (int segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
                {
                    if (segmentIndex > 0)
                        Console.Write("\n" + new string(' ', indent));

                    Console.Write(segments[segmentIndex]);
                }

                if (i < wrappedLines.Count - 1) Console.Write("\n" + new string(' ', indent));
            }

            if (currentSuggestions.Count > 0)
            {
                var pad = currentSuggestions.Max(s => s.Display.Length) + 2;
                for (int i = 0; i < currentSuggestions.Count; i++)
                {
                    var suggestion = currentSuggestions[i];
                    var line = "  " + suggestion.Display.PadRight(pad) + suggestion.Description;
                    if (line.Length > width)
                        line = line[..width];
                    Console.Write("\n" + (i == suggestionIndex ? "\x1b[1;36m" : "\x1b[2m") + line + "\x1b[0m");
                }
            }

            var totalRows = visibleLines + currentSuggestions.Count;
            for (int i = 0; i < totalRows - cursorPosition.Row - 1; i++)
                Console.Write("\x1b[A");

            Console.Write("\r");
            for (int i = 0; i < cursorPosition.Column; i++)
                Console.Write("\x1b[C");

            renderedRowCount = totalRows;
            renderedCursorRow = cursorPosition.Row;
            redrawPending = false;
        }

        void SetInput(string text)
        {
            sb.Clear();
            sb.Append(text);
            cursor = sb.Length;
            Redraw();
        }

        void MoveCursorToRenderedBottom()
        {
            for (int i = 0; i < renderedRowCount - renderedCursorRow - 1; i++)
                Console.Write("\x1b[B");

            Console.Write("\r");
        }

        bool TryReadEscapeSequence(string sequence)
        {
            foreach (var expected in sequence)
            {
                var waited = 0;
                while (!Console.KeyAvailable && waited < 50)
                {
                    Thread.Sleep(2);
                    waited += 2;
                }

                if (!Console.KeyAvailable)
                    return false;

                var next = Console.ReadKey(intercept: true);
                if (next.KeyChar != expected)
                    return false;
            }

            return true;
        }

        async Task<string> ReadBracketedPasteAsync()
        {
            var pasted = new BracketedPasteBuffer();

            while (true)
            {
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(20);
                    continue;
                }

                var next = Console.ReadKey(intercept: true);
                if (pasted.Append(next.KeyChar))
                    return pasted.GetText();
            }
        }

        Console.Write("\u001b[?2004h");
        try
        {
            AnsiConsole.Write(new Markup(PromptMarkup));

            while (true)
            {
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(20);
                    continue;
                }

                var key = Console.ReadKey(intercept: true);
                var hasQueuedWindowsInput = OperatingSystem.IsWindows() && Console.KeyAvailable;

                void RedrawAfterEdit()
                {
                    if (hasQueuedWindowsInput)
                        redrawPending = true;
                    else
                        Redraw();
                }

                if (key.Key == ConsoleKey.Escape && TryReadEscapeSequence("[200~"))
                {
                    var pasted = await ReadBracketedPasteAsync();
                    sb.Insert(cursor, pasted);
                    cursor += pasted.Length;
                    Redraw();
                    continue;
                }

                // Windows console hosts that do not emit bracketed-paste markers
                // queue pasted text as ordinary key events. If more input follows an
                // Enter, keep it as part of the paste instead of submitting one line.
                if (OperatingSystem.IsWindows() &&
                    TerminalInputClassifier.IsQueuedPasteNewline(key, hasQueuedWindowsInput))
                {
                    sb.Insert(cursor, '\n');
                    cursor++;
                    RedrawAfterEdit();
                    continue;
                }

                void AcceptSuggestion()
                {
                    SetInput(currentSuggestions[suggestionIndex].Insert);
                }

                // Fill the highlighted suggestion into the input line while keeping
                // the list filtered by what was originally typed.
                void NavigateToSuggestion()
                {
                    suggestionNavigationInProgress = true;
                    try
                    {
                        SetInput(currentSuggestions[suggestionIndex].Insert);
                    }
                    finally
                    {
                        suggestionNavigationInProgress = false;
                    }
                }

                void ClearSuggestions()
                {
                    if (currentSuggestions.Count == 0)
                        return;
                    suggestionFilter = sb.ToString();
                    suggestionsDismissed = true;
                    Redraw();
                }

                if (key.Key == ConsoleKey.Enter)
                {
                    if (redrawPending)
                        Redraw();

                    if (key.Modifiers.HasFlag(ConsoleModifiers.Alt))
                    {
                        sb.Insert(cursor, '\n');
                        cursor++;
                        Redraw();
                        continue;
                    }
                    if (currentSuggestions.Count > 0 && suggestionNavigated)
                    {
                        AcceptSuggestion();
                        continue;
                    }
                    if (currentSuggestions.Count > 0)
                    {
                        var resolved = ResolveSlashSubmission(sb.ToString(), suggestionIndex);
                        if (resolved != sb.ToString())
                        {
                            sb.Clear();
                            sb.Append(resolved);
                            cursor = sb.Length;
                        }
                    }
                    ClearSuggestions();
                    MoveCursorToRenderedBottom();
                    Console.WriteLine();
                    return sb.ToString();
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (cursor > 0)
                    {
                        sb.Remove(cursor - 1, 1);
                        cursor--;
                        Redraw();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Delete)
                {
                    if (cursor < sb.Length)
                    {
                        sb.Remove(cursor, 1);
                        Redraw();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.UpArrow)
                {
                    if (currentSuggestions.Count > 0)
                    {
                        suggestionNavigated = true;
                        suggestionIndex = (suggestionIndex - 1 + currentSuggestions.Count) % currentSuggestions.Count;
                        NavigateToSuggestion();
                        continue;
                    }
                    if (inputHistory.Count > 0 && historyIndex > 0)
                    {
                        if (historyIndex == inputHistory.Count)
                            historyDraft = sb.ToString();

                        historyIndex--;
                        SetInput(inputHistory[historyIndex]);
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.DownArrow)
                {
                    if (currentSuggestions.Count > 0)
                    {
                        suggestionNavigated = true;
                        suggestionIndex = (suggestionIndex + 1) % currentSuggestions.Count;
                        NavigateToSuggestion();
                        continue;
                    }
                    if (historyIndex < inputHistory.Count)
                    {
                        historyIndex++;
                        SetInput(historyIndex == inputHistory.Count ? historyDraft ?? "" : inputHistory[historyIndex]);
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Home)
                {
                    cursor = 0;
                    Redraw();
                    continue;
                }

                if (key.Key == ConsoleKey.End)
                {
                    cursor = sb.Length;
                    Redraw();
                    continue;
                }

                if (key.Key == ConsoleKey.LeftArrow)
                {
                    if (cursor > 0)
                    {
                        cursor--;
                        Redraw();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.RightArrow)
                {
                    if (cursor < sb.Length)
                    {
                        cursor++;
                        Redraw();
                    }
                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C)
                {
                    ClearSuggestions();
                    return null;
                }

                if (key.Key == ConsoleKey.Escape)
                {
                    ClearSuggestions();
                    continue;
                }

                if (key.Key == ConsoleKey.Tab)
                {
                    if (currentSuggestions.Count > 0)
                    {
                        AcceptSuggestion();
                        continue;
                    }

                    // Find the word starting with # before the cursor
                    string currentText = sb.ToString();
                    int hashIdx = -1;
                    for (int i = cursor - 1; i >= 0; i--)
                    {
                        if (currentText[i] == '#') { hashIdx = i; break; }
                        if (char.IsWhiteSpace(currentText[i])) break;
                    }

                    if (hashIdx >= 0)
                    {
                        string prefix = currentText.Substring(hashIdx + 1, cursor - (hashIdx + 1));
                        var matches = files.Value
                            .Where(f => f.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        if (matches.Count > 0)
                        {
                            string? choice = null;
                            if (matches.Count == 1)
                            {
                                choice = matches[0];
                            }
                            else
                            {
                                choice = AnsiConsole.Prompt(
                                    new SelectionPrompt<string>()
                                        .Title("Select a file")
                                        .PageSize(10)
                                        .AddChoices(matches));
                            }

                            if (choice != null)
                            {
                                sb.Remove(hashIdx + 1, prefix.Length);
                                sb.Insert(hashIdx + 1, choice);
                                cursor = hashIdx + 1 + choice.Length;
                                Redraw();
                            }
                        }
                    }
                    continue;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    sb.Insert(cursor, key.KeyChar);
                    cursor++;
                    RedrawAfterEdit();
                }
            }
        }
        finally
        {
            Console.Write("\u001b[?2004l");
        }
    }

    private List<string> GetFiles()
    {
        var root = Environment.CurrentDirectory;
        var files = new List<string>();
        try
        {
            var excludeDirs = new HashSet<string> { ".git", "bin", "obj", "node_modules", ".vs", ".vscode", ".gemini" };

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (!parts.Any(p => excludeDirs.Contains(p) || p.StartsWith(".")))
                {
                    files.Add(relative.Replace(Path.DirectorySeparatorChar, '/'));
                }
            }
        }
        catch { }
        return files;
    }
}
