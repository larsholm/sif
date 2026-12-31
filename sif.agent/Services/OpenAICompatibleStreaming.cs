using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using OpenAI.Chat;

namespace sif.agent;

internal static class OpenAICompatibleStreaming
{
    // Read raw events before SDK deserialization: compatible providers can send
    // finish_reason "error", which the SDK's enum cannot represent.
    public static async IAsyncEnumerable<StreamingChatCompletionUpdate> ReadAsync(
        AsyncCollectionResult<StreamingChatCompletionUpdate> updates,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var page in updates.GetRawPagesAsync().WithCancellation(cancellationToken))
        {
            using var response = page.GetRawResponse();
            var stream = response.ContentStream
                ?? throw new IOException("The model provider returned no response stream.");

            // Some servers answer a streaming request with a plain JSON body and
            // HTTP 200 (LM Studio does this for an unknown path). The SSE parser
            // would find no events in it and the turn would end silently empty.
            if (IsJsonResponse(response))
            {
                using var reader = new StreamReader(stream);
                var body = await reader.ReadToEndAsync(cancellationToken);
                if (TryParseError(body, out var bodyError))
                    throw new ProviderStreamException(bodyError!, body, response);
                throw new InvalidOperationException(
                    "The model provider returned a non-streaming response to a streaming request." +
                    $" Response: {Truncate(body)}");
            }

            var sawEvent = false;
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(cancellationToken))
            {
                if (item.Data == "[DONE]")
                    yield break;
                if (string.IsNullOrWhiteSpace(item.Data))
                    continue;

                sawEvent = true;
                if (ProviderCompletionError.TryParse(item.Data, out var error))
                    throw new ProviderStreamException(error!, item.Data, response);

                yield return ModelReaderWriter.Read<StreamingChatCompletionUpdate>(
                    BinaryData.FromString(item.Data), new ModelReaderWriterOptions("W"))!;
            }

            if (!sawEvent)
                throw new IOException("The model provider ended the stream without sending any data.");
        }
    }

    private static bool IsJsonResponse(PipelineResponse response) =>
        response.Headers.TryGetValue("Content-Type", out var contentType) &&
        contentType is not null &&
        contentType.Contains("json", StringComparison.OrdinalIgnoreCase) &&
        !contentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseError(string body, out ProviderCompletionError? error)
    {
        try
        {
            return ProviderCompletionError.TryParse(body, out error);
        }
        catch (System.Text.Json.JsonException)
        {
            error = null;
            return false;
        }
    }

    private static string Truncate(string text) =>
        text.Length <= 500 ? text : text[..500] + "…";
}

internal sealed class ProviderStreamException : ClientResultException
{
    // Keep the failing event independently of the disposed, unbuffered stream
    // so error formatting, retry classification, and debug logging retain it.
    public string RawEvent { get; }

    public ProviderStreamException(ProviderCompletionError error, string rawEvent, PipelineResponse response)
        : base(string.IsNullOrWhiteSpace(error.Message)
            ? "The model provider stopped generation with an unspecified error."
            : $"The model provider stopped generation: {error.Message}", response)
    {
        RawEvent = rawEvent;
    }
}
