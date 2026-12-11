using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Messages;
using Platform.Application;

namespace Platform.Infrastructure.Extraction;

/// <summary>
/// Reads a page with Claude (vision + structured output). A refusal, a cut-off answer or invalid JSON throws
/// <see cref="ReaderException"/>, so the next configured provider (Gemini) is tried. The SDK retries 429/5xx itself.
/// </summary>
public sealed class ClaudeDocumentReader(AnthropicClient client, string model) : IDocumentReader
{
    public const string DefaultModel = "claude-opus-5-5";

    public string Provider => "claude";

    public string Model => model;

    public async Task<PageReading> ReadAsync(ReadingRequest request, CancellationToken ct = default)
    {
        var data = Convert.ToBase64String(request.Content);
        ContentBlockParam file = request.MimeType switch
        {
            "application/pdf" => new DocumentBlockParam { Source = new Base64PdfSource { Data = data } },
            "image/png" => new ImageBlockParam { Source = new Base64ImageSource { Data = data, MediaType = MediaType.ImagePng } },
            "image/jpeg" => new ImageBlockParam { Source = new Base64ImageSource { Data = data, MediaType = MediaType.ImageJpeg } },
            _ => throw new ReaderException($"Unsupported file type {request.MimeType}."),
        };

        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 64000,   // streamed: a long page plus thinking must not be cut off
            System = LedgerReading.SystemPrompt,
            Thinking = new ThinkingConfigAdaptive(),
            OutputConfig = new OutputConfig
            {
                Effort = Effort.High,   // reading handwriting is accuracy-sensitive
                Format = new JsonOutputFormat { Schema = SchemaElements() },
            },
            Messages =
            [
                new UserMessageParam
                {
                    Content = new List<ContentBlockParam> { file, new TextBlockParam { Text = LedgerReading.UserPrompt(request) } },
                },
            ],
        };

        var text = new StringBuilder();
        string? stopReason = null;
        await foreach (var e in client.Messages.CreateStreaming(parameters, ct))
        {
            if (e.TryPickContentBlockDelta(out var block) && block.Delta.TryPickText(out var delta)) text.Append(delta.Text);
            else if (e.TryPickDelta(out var message) && message.Delta.StopReason is { } reason) stopReason = reason.Raw();
        }

        if (stopReason == "refusal") throw new ReaderException("Claude declined to read this document.");
        if (stopReason == "max_tokens") throw new ReaderException("Claude's answer was cut off.");
        try
        {
            return LedgerReading.Parse(text.ToString());
        }
        catch (JsonException e)
        {
            throw new ReaderException($"Claude's answer is not valid JSON: {e.Message}");
        }
    }

    private static readonly Dictionary<string, JsonElement> Schema =
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(LedgerReading.Schema)!;

    private static Dictionary<string, JsonElement> SchemaElements() => new(Schema);
}
