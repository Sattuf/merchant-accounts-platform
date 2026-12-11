using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.GenAI;
using Google.GenAI.Types;
using Platform.Application;

namespace Platform.Infrastructure.Extraction;

/// <summary>Reads a page with Gemini (inline file + JSON schema). Same prompt and schema as Claude.</summary>
public sealed class GeminiDocumentReader(Client client, string model) : IDocumentReader
{
    public const string DefaultModel = "gemini-3.8-flash";

    public string Provider => "gemini";

    public string Model => model;

    /// <summary>Waits before each retry of a temporary error (overload, rate limit). Settable so tests need not wait.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(15)];

    private async Task<GenerateContentResponse> SendAsync(List<Content> contents, GenerateContentConfig config, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Each call gets its own limit, so one stalled connection cannot use up the whole budget.
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            call.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                return await client.Models.GenerateContentAsync(model: model, contents: contents, config: config, cancellationToken: call.Token);
            }
            catch (Exception e) when (attempt < RetryDelays.Count && !ct.IsCancellationRequested && IsTemporary(e))
            {
                await Task.Delay(RetryDelays[attempt], ct);
            }
        }
    }

    /// <summary>Overload (503), server errors, rate limits (429) and a stalled call are worth retrying; a bad key or request is not.</summary>
    internal static bool IsTemporary(Exception e) => e switch
    {
        ClientError c => c.Message.Contains("429", StringComparison.Ordinal) || c.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal)
            || c.Message.Contains("rate", StringComparison.OrdinalIgnoreCase) || c.Message.Contains("quota", StringComparison.OrdinalIgnoreCase),
        ServerError => true,
        OperationCanceledException or TimeoutException or HttpRequestException => true,
        _ => false,
    };

    public async Task<PageReading> ReadAsync(ReadingRequest request, CancellationToken ct = default)
    {
        if (request.MimeType is not ("application/pdf" or "image/png" or "image/jpeg"))
            throw new ReaderException($"Unsupported file type {request.MimeType}.");

        var contents = new List<Content>
        {
            new()
            {
                Role = "user",
                Parts =
                [
                    new Part { InlineData = new Blob { Data = request.Content, MimeType = request.MimeType } },
                    new Part { Text = LedgerReading.UserPrompt(request) },
                ],
            },
        };
        var config = new GenerateContentConfig
        {
            SystemInstruction = new Content { Parts = [new Part { Text = LedgerReading.SystemPrompt }] },
            ResponseMimeType = "application/json",
            ResponseJsonSchema = JsonNode.Parse(LedgerReading.Schema),
        };

        var response = await SendAsync(contents, config, ct);
        var candidate = response.Candidates?.FirstOrDefault() ?? throw new ReaderException("Gemini returned no answer.");
        var text = new StringBuilder();
        foreach (var part in candidate.Content?.Parts ?? []) if (part.Text is { } t && part.Thought != true) text.Append(t);
        if (text.Length == 0) throw new ReaderException($"Gemini returned no text (finish reason: {candidate.FinishReason}).");
        try
        {
            return LedgerReading.Parse(text.ToString());
        }
        catch (JsonException e)
        {
            throw new ReaderException($"Gemini's answer is not valid JSON: {e.Message}");
        }
    }
}
