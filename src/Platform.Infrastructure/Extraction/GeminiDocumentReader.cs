using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.GenAI;
using Google.GenAI.Types;
using Platform.Application;

namespace Platform.Infrastructure.Extraction;

/// <summary>Reads a page with Gemini (inline file + JSON schema). Same prompt and schema as Claude.</summary>
public sealed class GeminiDocumentReader(Client client, string model, IReadOnlyList<string>? fallbackModels = null) : IDocumentReader
{
    public const string DefaultModel = "gemini-3.8-flash";

    /// <summary>Tried in order when the main model stays overloaded after its retries.</summary>
    public static readonly IReadOnlyList<string> DefaultFallbackModels = ["gemini-3.7-flash", "gemini-3.5-flash"];

    private readonly IReadOnlyList<string> models = [model, .. (fallbackModels ?? DefaultFallbackModels).Where(m => m != model)];

    public string Provider => "gemini";

    public string Model => model;

    /// <summary>Waits before each retry of a temporary error (overload, rate limit). Settable so tests need not wait.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10)];

    private async Task<(GenerateContentResponse Response, string Model)> SendAsync(List<Content> contents, GenerateContentConfig config, CancellationToken ct)
    {
        for (var m = 0; ; m++)
        {
            for (var attempt = 0; ; attempt++)
            {
                // Each call gets its own limit, so one stalled connection cannot use up the whole budget.
                using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
                call.CancelAfter(TimeSpan.FromSeconds(90));
                try
                {
                    return (await client.Models.GenerateContentAsync(model: models[m], contents: contents, config: config, cancellationToken: call.Token), models[m]);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && IsTemporary(e))
                {
                    if (attempt < RetryDelays.Count) { await Task.Delay(RetryDelays[attempt], ct); continue; }
                    if (m + 1 < models.Count) break;   // this model stays busy: try the next one
                    throw new ReaderException($"Gemini is overloaded on every model tried ({string.Join(", ", models)}): {e.Message}");
                }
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
            MediaResolution = MediaResolution.MediaResolutionHigh,   // handwriting needs the full detail of the image
        };

        var (response, usedModel) = await SendAsync(contents, config, ct);
        var candidate = response.Candidates?.FirstOrDefault() ?? throw new ReaderException("Gemini returned no answer.");
        var text = new StringBuilder();
        foreach (var part in candidate.Content?.Parts ?? []) if (part.Text is { } t && part.Thought != true) text.Append(t);
        if (text.Length == 0) throw new ReaderException($"Gemini returned no text (finish reason: {candidate.FinishReason}).");
        try
        {
            return LedgerReading.Parse(text.ToString()) with { Model = usedModel };
        }
        catch (JsonException e)
        {
            throw new ReaderException($"Gemini's answer is not valid JSON: {e.Message}");
        }
    }
}
