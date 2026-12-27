using System.Text.Json;
using sif.agent;
using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class ToolCallHistoryTests
{
    private static ChatMessage Calls(params string[] ids) => new(
        "assistant", "", toolCalls: ids.Select(id => new ModelRequestToolCall(id, "read", $$"""{"path":"{{id}}"}""")).ToArray());

    private static ChatMessage Result(string id, string? content = null) => new("tool", content ?? "result " + id, id);

    [Fact]
    public void PriorTurnToolCallsAreSentAsPairs()
    {
        var messages = AgentClient.ToRequestMessages(
            [new("user", "one"), Calls("a", "b"), Result("a"), Result("b"), new("assistant", "done"), new("user", "two")],
            imagesAllowed: true);

        var assistant = Assert.IsType<OpenAI.Chat.AssistantChatMessage>(messages[1]);
        Assert.Equal(["a", "b"], assistant.ToolCalls.Select(call => call.Id));
        Assert.Equal("""{"path":"a"}""", assistant.ToolCalls[0].FunctionArguments.ToString());
        Assert.Equal("a", Assert.IsType<OpenAI.Chat.ToolChatMessage>(messages[2]).ToolCallId);
        Assert.Equal("b", Assert.IsType<OpenAI.Chat.ToolChatMessage>(messages[3]).ToolCallId);
        Assert.Equal(6, messages.Count);
    }

    [Fact]
    public void UnansweredCallsAreLeftOut()
    {
        var messages = ToolCallHistory.ForRequest(
            [new("user", "one"), Calls("a", "b"), Result("a"), new("user", "two"), Calls("c"), new("user", "three")]);

        Assert.Equal(["user", "assistant", "tool", "user", "user"], messages.Select(message => message.Role));
        Assert.Equal("a", Assert.Single(messages[1].ToolCalls).Id);
    }

    [Fact]
    public void IdsReusedBetweenAndWithinRoundsPairInOrder()
    {
        List<ChatMessage> history =
            [Calls("x", "x"), Result("x", "first"), Result("x", "second"), Calls("x"), Result("x", "third")];

        var messages = ToolCallHistory.ForRequest(history);

        Assert.Equal(["", "first", "second", "", "third"], messages.Select(message => message.Content));
        Assert.Equal([2, 0, 0, 1, 0], messages.Select(message => message.ToolCalls.Count));
    }

    [Fact]
    public void TextFormHasNoToolMessages()
    {
        var messages = ToolCallHistory.ForRequest([new("user", "one"), Calls("a"), Result("a")], toolCallsAsText: true);

        Assert.Equal(["user", "assistant"], messages.Select(message => message.Role));
        Assert.Empty(messages[1].ToolCalls);
        Assert.Equal("Tool call from prior turn: read with arguments: {\"path\":\"a\"}\nResult:\nresult a", messages[1].Content);
    }

    [Fact]
    public void CompactionKeepsPairsTogether()
    {
        List<ChatMessage> history =
            [new("user", "task"), Calls("a"), Result("a"), Calls("b", "c"), Result("b"), Result("c")];

        var (summarized, retained) = HistoryCompactor.PartitionMessagesForCompaction(history, 1, 1);
        Assert.Equal(history[1..3], summarized);
        Assert.Equal([history[0], .. history[3..]], retained);

        (summarized, _) = HistoryCompactor.PartitionMessagesForCompaction(history, 2, int.MaxValue);
        Assert.Empty(summarized);
    }

    [Fact]
    public void ShrunkArgumentsStayAJsonObjectAndPointToTheOriginal()
    {
        var arguments = JsonSerializer.Serialize(new { path = "a.html", content = new string('x', 50000), overwrite = true });

        var call = Assert.Single(ToolCallHistory.ShrinkArguments(
            [new ModelRequestToolCall("a", "write", arguments)], 3000, _ => "ctx_1"));

        Assert.True(call.Arguments.Length < 3500);
        var root = JsonDocument.Parse(call.Arguments).RootElement;
        Assert.Equal("a.html", root.GetProperty("path").GetString());
        Assert.True(root.GetProperty("overwrite").GetBoolean());
        Assert.Contains("ctx_1", root.GetProperty("content").GetString());
    }

    [Fact]
    public void PairsSurviveSavingAndReopening()
    {
        var root = Path.Combine(Path.GetTempPath(), "sif-tests-" + Guid.NewGuid().ToString("N"));
        var contextSession = ContextStore.GetSessionId();
        try
        {
            var store = ConversationStore.Create(root, "model");
            store.Save([new("user", "one"), Calls("a"), Result("a")]);

            Assert.True(ConversationStore.TryOpen(root, store.Session.Id, out _, out var history, out var error), error);
            Assert.Equal(Calls("a").ToolCalls, history![1].ToolCalls);
            Assert.Equal("a", history[2].ToolCallId);
        }
        finally
        {
            ContextStore.UseSession(contextSession);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GoalEvidenceNamesTheToolsThatRan()
    {
        var evidence = GoalEvaluator.BuildEvidence([new("user", "one"), Calls("a"), Result("a")]);

        Assert.Contains("Tool call: read with arguments: {\"path\":\"a\"}", evidence);
        Assert.Contains("[tool]\nresult a", evidence);
    }
}
