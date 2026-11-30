using System.Text;
using System.Text.Json;
using PDFtoImage;
using SkiaSharp;

namespace PdfSolverMvc.Services;

/// <summary>
/// Dedicated Gemini Vision extractor for complex layouts, scanned engineering tables, and fallback cross-validation.
/// Formats strikethrough into clean Markdown spans and isolates table boundaries.
/// </summary>
public class GeminiVisionExtractor
{
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _fallbackModel;
    private readonly bool _enabled;
    private readonly int _renderDpi;
    private readonly int _maxOutputTokens;
    private readonly ILogger<GeminiVisionExtractor> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public GeminiVisionExtractor(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<GeminiVisionExtractor> logger)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(60);

        _apiKey = (configuration["Gemini:ApiKey"] ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? string.Empty).Trim();
        _model = (configuration["Gemini:Model"] ?? "gemini-3.8-flash").Trim();
        _fallbackModel = (configuration["Gemini:FallbackModel"] ?? "gemini-3.5-flash").Trim();
        _enabled = configuration.GetValue<bool?>("Gemini:Enabled") ?? true;
        _renderDpi = Math.Clamp(configuration.GetValue<int?>("Gemini:RenderDpi") ?? 200, 120, 300);
        _maxOutputTokens = Math.Clamp(configuration.GetValue<int?>("Gemini:MaxOutputTokens") ?? 4096, 512, 8192);
        _logger = logger;
    }

    public bool IsConfigured => _enabled && !string.IsNullOrWhiteSpace(_apiKey);
    public string ActiveModel => _model;

    public async Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Gemini API is disabled or API key is not configured.");
        }

        try
        {
            byte[] pngBytes = await Task.Run(() =>
            {
                using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
                using var bitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: _renderDpi));
#pragma warning restore CA1416
                using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                return data.ToArray();
            }, cancellationToken);

            var prompt =
                "You are an expert Document Intelligence parser for complex engineering tables. " +
                "Extract the EXACT table rows and columns matching the original document with zero hallucinations. " +
                "STRICT TABLE BOUNDARY ISOLATION: Extract ONLY the table cells. Do NOT include page footers, revision codes, or page numbers (e.g. 'M5TY-5-14-4007-Rev 1' or '3 of 5') inside table data rows. " +
                "STRIKETHROUGH: Detect ALL crossed-out or strikethrough text (black, red, blue, green). " +
                "Wrap struck text in ~~text~~. Merge adjacent struck words into single clean spans: ~~PROCESS - WET SOUR SERVICE~~. " +
                "Preserve multi-row headers cleanly (e.g. 'Design Temp (°C) Min' and 'Design Temp (°C) Max'). " +
                "Return ONLY valid JSON: {\"rows\":[[\"cell1\",\"cell2\"]],\"summary\":\"summary\"}.";

            var payload = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new object[]
                        {
                            new { text = prompt },
                            new
                            {
                                inlineData = new
                                {
                                    mimeType = "image/png",
                                    data = Convert.ToBase64String(pngBytes)
                                }
                            }
                        }
                    }
                },
                generationConfig = new
                {
                    temperature = 0.0,
                    maxOutputTokens = _maxOutputTokens,
                    responseMimeType = "application/json",
                    thinkingConfig = new { thinkingLevel = "LOW" }
                }
            };

            return await PostAndParseTableAsync(payload, $"VisionPage_{zeroBasedPageIndex + 1}", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gemini Vision extraction failed on page {Page}: {Reason}", zeroBasedPageIndex + 1, reason);
            return new GeminiExtractionResult(false, new(), string.Empty, Error: ex.Message);
        }
    }

    private async Task<GeminiExtractionResult> PostAndParseTableAsync(object payload, string tag, CancellationToken cancellationToken)
    {
        var serializedPayload = JsonSerializer.Serialize(payload);
        var attempts = new List<(string Model, int DelayMs)>
        {
            (_model, 0),
            (_model, 800)
        };
        if (!string.IsNullOrWhiteSpace(_fallbackModel) && !_fallbackModel.Equals(_model, StringComparison.OrdinalIgnoreCase))
        {
            attempts.Add((_fallbackModel, 300));
        }

        for (int i = 0; i < attempts.Count; i++)
        {
            var (modelName, delayMs) = attempts[i];
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken);
            }

            var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(modelName)}:generateContent";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Headers.Add("x-goog-api-key", _apiKey);
                request.Content = new StringContent(serializedPayload, Encoding.UTF8, "application/json");

                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    int status = (int)response.StatusCode;
                    bool shouldFallback = status is 429 or 500 or 502 or 503 or 504 ||
                                          (!modelName.Equals(_fallbackModel, StringComparison.OrdinalIgnoreCase) && status >= 400);
                    if (shouldFallback && i < attempts.Count - 1)
                    {
                        _logger.LogWarning("Gemini Vision {Model} returned HTTP {Status} ({Tag}); retrying/falling back.", modelName, status, tag);
                        continue;
                    }
                    throw new InvalidOperationException($"Gemini Vision HTTP {status}: {body}");
                }

                using var doc = JsonDocument.Parse(body);
                var usage = GeminiService.ParseUsageMetadata(doc.RootElement, modelName);
                string? text = null;
                if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() > 0)
                {
                    var cand = cands[0];
                    if (cand.TryGetProperty("content", out var content) &&
                        content.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0 &&
                        parts[0].TryGetProperty("text", out var tEl))
                    {
                        text = tEl.GetString();
                    }
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    return new GeminiExtractionResult(false, new(), string.Empty, Error: "Empty response from Gemini Vision.", Usage: usage);
                }

                var cleanJson = StripCodeFence(text);
                var parsed = JsonSerializer.Deserialize<GeminiTablePayload>(cleanJson, JsonOptions);
                var rows = parsed?.Rows?
                    .Where(r => r != null && r.Any(c => !string.IsNullOrWhiteSpace(c)))
                    .Select(r => r.Select(c => PdfGridExtractor.MergeAdjacentStruckMarkdown((c ?? string.Empty).Trim())).ToList())
                    .ToList() ?? new List<List<string>>();

                if (rows.Count == 0)
                {
                    return new GeminiExtractionResult(false, new(), string.Empty, Error: "Zero rows returned by Gemini Vision.", Usage: usage);
                }

                int maxCols = rows.Max(r => r.Count);
                foreach (var r in rows)
                {
                    while (r.Count < maxCols) r.Add(string.Empty);
                }

                var sb = new StringBuilder();
                foreach (var r in rows)
                {
                    int lastNonEmpty = r.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
                    if (lastNonEmpty >= 0)
                    {
                        sb.AppendLine(string.Join(" | ", r.Take(lastNonEmpty + 1)));
                    }
                }

                return new GeminiExtractionResult(true, rows, sb.ToString().Trim(), parsed?.Summary, Usage: usage);
            }
            catch (Exception ex) when ((ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)) && i < attempts.Count - 1)
            {
                _logger.LogWarning(ex, "Gemini Vision {Model} timed out or failed ({Tag}); retrying/falling back.", modelName, tag);
            }
        }

        return new GeminiExtractionResult(false, new(), string.Empty, Error: "All Gemini Vision attempts failed.");
    }

    private static string StripCodeFence(string text)
    {
        var cleaned = text.Trim();
        if (cleaned.StartsWith("```"))
        {
            var firstNl = cleaned.IndexOf('\n');
            var lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNl > 0 && lastFence > firstNl)
            {
                cleaned = cleaned[(firstNl + 1)..lastFence].Trim();
            }
        }
        return cleaned;
    }

    private sealed class GeminiTablePayload
    {
        public List<List<string?>>? Rows { get; set; }
        public string? Summary { get; set; }
    }
}
