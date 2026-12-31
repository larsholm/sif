using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

/// <summary>What the model is told about its tools and about upcoming compaction.</summary>
public sealed class ModelContextTests
{
    [Fact]
    public void SystemPromptSeparatesActiveToolsFromThoseToEnable()
    {
        var prompt = AgentApp.BuildDefaultSystemPrompt(AgentConfig.CreateDefaultTools())!;

        Assert.Contains("access to these tools: bash, read, edit, write, ctx_search, ctx_read, ctx_summarize.", prompt);
        var optional = Assert.Single(prompt.Split('\n'), line => line.Contains("tool_catalog"));
        Assert.All(new[] { "'sleep'", "'serve'", "'ctx_index'", "'ctx_stats'" }, tool => Assert.Contains(tool, optional));
        Assert.DoesNotContain("Use 'sleep'", prompt);
    }

    [Fact]
    public void SystemPromptLeavesOutToolsThatAreNotConfigured()
    {
        var prompt = AgentApp.BuildDefaultSystemPrompt(["read"])!;

        Assert.Contains("Use 'read'", prompt);
        Assert.DoesNotContain("tool_catalog", prompt);
        Assert.DoesNotContain("'bash'", prompt);
        Assert.DoesNotContain("ctx_", prompt);
    }

    [Fact]
    public void CompactionWarningIsGivenOncePerCycle()
    {
        var client = new AgentClient(new AgentConfig());

        Assert.Null(client.TakeCompactionWarning(null));
        Assert.Null(client.TakeCompactionWarning(0.69));
        Assert.Contains("at 70%", client.TakeCompactionWarning(0.7));
        Assert.Null(client.TakeCompactionWarning(0.9));

        client.ResetCompactionWarning();
        Assert.Null(client.TakeCompactionWarning(1.0));
        Assert.NotNull(client.TakeCompactionWarning(0.8));

        Assert.Null(client.TakeCompactionWarning(0.2));
        Assert.NotNull(client.TakeCompactionWarning(0.8));
    }

    [Fact]
    public void CompactionProgressUsesTheLimitThatIsReachedFirst()
    {
        var history = new List<ChatMessage> { new("user", new string('x', 4000)) };
        var config = new AgentConfig { CompactionThreshold = 2000 };
        var client = new AgentClient(config);

        Assert.Equal(0.5, HistoryCompactor.GetCompactionProgress(history, client, config, hasContextTool: true)!.Value, 1);
        Assert.Null(HistoryCompactor.GetCompactionProgress(history, client, config, hasContextTool: false));

        config.DetectedContextLength = 2000;
        Assert.True(HistoryCompactor.GetCompactionProgress(history, client, config, hasContextTool: true) > 0.6);

        config.CompactionThreshold = 0;
        Assert.Null(HistoryCompactor.GetCompactionProgress(history, client, config, hasContextTool: true));
    }
}
