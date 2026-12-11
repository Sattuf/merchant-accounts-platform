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

        var response = await client.Models.GenerateContentAsync(model: model, contents: contents, config: config, cancellationToken: ct);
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
