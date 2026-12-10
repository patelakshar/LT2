using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using PDFtoImage;
using SkiaSharp;

namespace PdfSolverMvc.Services;

public sealed class GeminiService : IGeminiService
{
    private readonly HttpClient _httpClient;
    private readonly List<string> _apiKeys;
    private readonly List<string> _models;
    private readonly bool _enabled;
    private readonly int _renderDpi;
    private readonly int _analyzerDpi;
    private readonly int _maxOutputTokens;
    private readonly string _layoutCachePath;
    private readonly ConcurrentDictionary<string, PageLayoutPlan> _layoutCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> _modelCooldownUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<GeminiService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true
    };

    public GeminiService(
        HttpClient httpClient,
        IConfiguration configuration,
        IWebHostEnvironment env,
        ILogger<GeminiService> logger)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(90);

        _apiKeys = LoadApiKeys(configuration, env.ContentRootPath);
        _models = LoadModels(configuration, env.ContentRootPath);
        _enabled = configuration.GetValue<bool?>("Gemini:Enabled") ?? true;
        _renderDpi = Math.Clamp(configuration.GetValue<int?>("Gemini:RenderDpi") ?? 250, 120, 350);
        _analyzerDpi = Math.Clamp(configuration.GetValue<int?>("Gemini:AnalyzerDpi") ?? 110, 80, 160);
        _maxOutputTokens = Math.Clamp(configuration.GetValue<int?>("Gemini:MaxOutputTokens") ?? 16384, 512, 65536);
        _layoutCachePath = Path.Combine(env.ContentRootPath, "UploadedPdfs", "layout_patterns.json");
        _logger = logger;

        CleanupOldCacheFile();
    }

    public bool IsConfigured => _enabled && _apiKeys.Count > 0;
    public int ConfiguredKeyCount => _enabled ? _apiKeys.Count : 0;
    public string ActiveModel => _models[0];
    public IReadOnlyList<string> ModelChain => _models;

    public async Task<PageLayoutPlan> AnalyzePageLayoutAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string layoutFingerprint,
        CancellationToken cancellationToken = default)
    {
        if (_layoutCache.TryGetValue(layoutFingerprint, out var cached))
        {
            return cached with { FromCache = true };
        }

        if (!IsConfigured)
        {
            return new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>());
        }

        try
        {
            byte[] pngBytes = await RenderPagePngAsync(pdfFilePath, zeroBasedPageIndex, _analyzerDpi, 80, cancellationToken);

            var prompt =
                "Look at this PDF page layout and return only JSON: " +
                "{\"pageType\":\"bordered_table|column_matrix|multi_zone|mixed_zones|prose|scanned\"," +
                "\"splitXPct\":null or 0..1," +
                "\"zones\":[{\"name\":\"Header|Left Notes|Valve Table|DN Matrix|Body\",\"tool\":\"bordered|column_grid|prose|ocr\",\"xLeftPct\":0..1,\"xRightPct\":0..1,\"yTopPct\":0..1,\"yBottomPct\":0..1}]," +
                "\"notes\":\"short summary\"}. " +
                "Coordinates are 0..1 from top-left.";

            var payload = BuildPayload(prompt, pngBytes, maxTokens: 512);
            var apiResponse = await PostAndGetTextAsync(payload, $"Layout p{zeroBasedPageIndex + 1}", cancellationToken);
            if (string.IsNullOrWhiteSpace(apiResponse.Text))
            {
                return new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>(), Usage: apiResponse.Usage);
            }

            var cleanedJson = ExtractJsonObject(StripCodeFence(apiResponse.Text));
            var parsed = JsonSerializer.Deserialize<LayoutPlanJson>(cleanedJson, JsonOptions);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.PageType))
            {
                return new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>(), Usage: apiResponse.Usage);
            }

            var zones = new List<LayoutZonePlan>();
            if (parsed.Zones != null)
            {
                foreach (var z in parsed.Zones)
                {
                    zones.Add(new LayoutZonePlan(
                        string.IsNullOrWhiteSpace(z.Name) ? "Zone" : z.Name.Trim(),
                        NormalizeTool(z.Tool),
                        Math.Clamp(z.XLeftPct, 0.0, 1.0),
                        Math.Clamp(z.XRightPct <= z.XLeftPct ? 1.0 : z.XRightPct, 0.0, 1.0),
                        Math.Clamp(z.YTopPct, 0.0, 1.0),
                        Math.Clamp(z.YBottomPct <= z.YTopPct ? 1.0 : z.YBottomPct, 0.0, 1.0)));
                }
            }

            double? splitX = parsed.SplitXPct is >= 0.2 and <= 0.8 ? parsed.SplitXPct : null;
            var plan = new PageLayoutPlan(
                true,
                parsed.PageType.Trim().ToLowerInvariant(),
                splitX,
                zones,
                parsed.Notes?.Trim(),
                FromCache: false,
                Usage: apiResponse.Usage);

            _layoutCache[layoutFingerprint] = plan with { Usage = null };
            return plan;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Layout analysis skipped on page {Page}", zeroBasedPageIndex + 1);
            return new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>());
        }
    }

    private const string MasterExtractionPrompt =
        "You are a precision engineering document extraction engine specializing in Piping Material Specifications (PMS), valve/component matrices, and API equipment datasheets.\n" +
        "Extract all content from the provided page into strict valid JSON (no markdown fences or commentary): {\"rows\":[[\"cell1\",\"cell2\"]],\"summary\":\"short 1-line summary\"}.\n\n" +
        "CRITICAL RULES:\n" +
        "1. RECTANGULAR GRID: Every row in \"rows\" MUST have the exact same column count (pad shorter rows with \"\"). Never drop words, headers, footers, notes, units, signs (+/-), or blank cells.\n" +
        "2. STRIKETHROUGH (~~...~~): Wrap ONLY text visually crossed out (horizontal, diagonal, or colored strike line) in ~~struck text~~. Evaluate per token/phrase, NEVER per row/line: do not bleed ~~...~~ onto uncrossed stacked lines above/below, neighboring uncrossed MESC/DN/description cells, uncrossed blue/red revision text, bold section headers (Pipes, Flanges, Fittings, Reducing fittings, Valves, Instruments, Miscellaneous), or underlines/borders. Join contiguous struck phrases across hyphens/slashes/parens (e.g. ~~DN 15-50~~, ~~Body: ASTM A182-F316~~). Keep standalone -, –, /, ., --- and Remarks statuses (Deleted, Revised, Newly added, To be provided later) plain. If an entire row is deleted (Remarks = \"Deleted\" or whole row struck), wrap every non-empty alphanumeric cell in that row (except Remarks) in ~~...~~.\n" +
        "3. MULTI-ZONE SPLIT PAGES: When a page has independent Left and Right tables/zones (e.g. Left: Component Material Description / Design limits + Notes / Bolting; Right: Valves + Miscellaneous / Branch connections + Code legend + Title block), extract the ENTIRE Left Zone top-to-bottom first, then the ENTIRE Right Zone top-to-bottom. Never merge Left and Right items onto shared rows.\n" +
        "4. ROW INTEGRITY: Keep multi-line cells (e.g. Valve description + Stem 120mm (Note ...), Body: + Trim:, fastener coatings, wrapped Notes) inside a single logical row. Never collapse multi-column tables (PIPING COMPONENTS DN 15..1050, Design limits, Branch connections 90 degrees, Table of schedules, Code legend, BOLTING, datasheets) into space-joined single strings; never merge sub-table titles into data rows.\n" +
        "5. READING ORDER, PUNCTUATION & BANNERS: Keep strict left-to-right reading order inside wrapped paragraphs (keep °C, °F, subscripts, colored tokens in place). Preserve exact spacing after commas/hyphens (e.g. 19, 33, AISI 316, PTFE, Flange - 300#, Valve - Extended Stem 120mm) and never split words across columns. Capture the full top running header (DEP ... Page X of Y) in row 1 and full bottom footer (M5TY-...-Rev 1, Metric units) at the end; ignore small margin revision triangles (1). Never guess or invent unseen text.";

    public async Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string reason,
        string? cleanReferenceText = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Gemini API key is missing.");
        }

        try
        {
            byte[] pngBytes = await RenderPagePngAsync(pdfFilePath, zeroBasedPageIndex, _renderDpi, 90, cancellationToken);

            var refSection = string.IsNullOrWhiteSpace(cleanReferenceText)
                ? string.Empty
                : "\n\nPDF TEXT REFERENCE (verify zero dropped tokens, exact codes/numbers, and full header/footer words; use the image for layout zones, column alignment, blank cells, and visual strikethroughs):\n" +
                  (cleanReferenceText.Length > 12000 ? cleanReferenceText[..12000] : cleanReferenceText);

            var prompt = MasterExtractionPrompt + refSection;

            var payload = BuildPayload(prompt, pngBytes, _maxOutputTokens);
            return await SendGeminiTableRequestAsync(payload, $"Vision p{zeroBasedPageIndex + 1}", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gemini vision failed on page {Page} ({Reason})", zeroBasedPageIndex + 1, reason);
            return new GeminiExtractionResult(false, new(), string.Empty, Error: ex.Message);
        }
    }

    public async Task<GeminiExtractionResult> RepairTableFromTextAsync(
        string compactPageText,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(compactPageText))
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Gemini API key is missing or text is empty.");
        }

        try
        {
            var trimmed = compactPageText.Length > 16000 ? compactPageText[..16000] : compactPageText;
            var prompt = MasterExtractionPrompt + "\n\nRepair text spacing, column alignment, and split/merged rows for this extracted PDF text without dropping tokens or altering numbers/units:\n\nTEXT:\n" + trimmed;

            var payload = BuildPayload(prompt, pngBytes: null, _maxOutputTokens);
            return await SendGeminiTableRequestAsync(payload, "TextRepair", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gemini text repair failed ({Reason})", reason);
            return new GeminiExtractionResult(false, new(), string.Empty, Error: ex.Message);
        }
    }

    public async Task<RuleProposalResult> ProposeRulesFromPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string tablePreview,
        IReadOnlyList<string> missingTokens,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return new RuleProposalResult(false, new(), null, Error: "Gemini API key is not configured.");
        }

        try
        {
            byte[] pngBytes = await RenderPagePngAsync(pdfFilePath, zeroBasedPageIndex, _analyzerDpi, 85, cancellationToken);
            var prompt = AiRuleLearnerService.BuildRuleDiscoveryPrompt(tablePreview, missingTokens);
            var payload = BuildPayload(prompt, pngBytes, maxTokens: 1536);
            var apiResponse = await PostAndGetTextAsync(payload, $"LearnRules p{zeroBasedPageIndex + 1}", cancellationToken);
            return AiRuleLearnerService.ParseRuleProposalJson(apiResponse.Text, ActiveModel, apiResponse.Usage);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gemini rule learning failed on page {Page}", zeroBasedPageIndex + 1);
            return new RuleProposalResult(false, new(), null, Error: ex.Message);
        }
    }

    private static Task<byte[]> RenderPagePngAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        int dpi,
        int quality,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, quality);
            return data.ToArray();
        }, cancellationToken);
    }

    private static object BuildPayload(string prompt, byte[]? pngBytes, int maxTokens)
    {
        object[] parts = pngBytes == null
            ? new object[] { new { text = prompt } }
            : new object[]
            {
                new { text = prompt },
                new { inlineData = new { mimeType = "image/png", data = Convert.ToBase64String(pngBytes) } }
            };

        return new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts
                }
            },
            generationConfig = new
            {
                temperature = 0.0,
                maxOutputTokens = maxTokens,
                responseMimeType = "application/json",
                thinkingConfig = new { thinkingLevel = "LOW" }
            }
        };
    }

    private async Task<GeminiExtractionResult> SendGeminiTableRequestAsync(object payload, string tag, CancellationToken cancellationToken)
    {
        var apiResponse = await PostAndGetTextAsync(payload, tag, cancellationToken);
        if (string.IsNullOrWhiteSpace(apiResponse.Text))
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Empty response from Gemini.", Usage: apiResponse.Usage);
        }

        var cleanedJson = ExtractJsonObject(StripCodeFence(apiResponse.Text));
        var parsed = JsonSerializer.Deserialize<GeminiJsonPayload>(cleanedJson, JsonOptions);

        var rows = new List<List<string>>();
        if (parsed?.Rows != null)
        {
            foreach (var rawRow in parsed.Rows)
            {
                if (rawRow == null) continue;
                var cleanRow = rawRow.Select(c => PdfPigStrikethroughService.NormalizeCellText(c ?? string.Empty)).ToList();
                if (cleanRow.Any(c => !string.IsNullOrWhiteSpace(c)))
                {
                    rows.Add(cleanRow);
                }
            }
        }

        if (rows.Count == 0)
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Gemini returned 0 rows.", Usage: apiResponse.Usage);
        }

        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        int maxCols = rows.Max(r => r.Count);
        foreach (var r in rows)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }

        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0)
            {
                sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
            }
        }

        return new GeminiExtractionResult(true, rows, sb.ToString().Trim(), parsed?.Summary, Usage: apiResponse.Usage);
    }

    public static GeminiTokenUsage ParseUsageMetadata(JsonElement root, string modelName)
    {
        int inputTokens = 0;
        int outputTokens = 0;
        int thinkingTokens = 0;
        int totalTokens = 0;

        if (root.TryGetProperty("usageMetadata", out var usageEl))
        {
            if (usageEl.TryGetProperty("promptTokenCount", out var pEl) && pEl.TryGetInt32(out var pVal))
                inputTokens = pVal;
            if (usageEl.TryGetProperty("candidatesTokenCount", out var cEl) && cEl.TryGetInt32(out var cVal))
                outputTokens = cVal;
            if (usageEl.TryGetProperty("thoughtsTokenCount", out var tEl) && tEl.TryGetInt32(out var tVal))
                thinkingTokens = tVal;
            if (usageEl.TryGetProperty("totalTokenCount", out var totEl) && totEl.TryGetInt32(out var totVal))
                totalTokens = totVal;
        }

        if (totalTokens == 0 && (inputTokens > 0 || outputTokens > 0 || thinkingTokens > 0))
        {
            totalTokens = inputTokens + outputTokens + thinkingTokens;
        }

        return new GeminiTokenUsage(modelName, inputTokens, outputTokens, thinkingTokens, totalTokens);
    }

    // Try 3.8 -> 3.5 -> 3 in the same order across every API key
    private async Task<(string? Text, GeminiTokenUsage? Usage)> PostAndGetTextAsync(object payload, string tag, CancellationToken cancellationToken)
    {
        if (_apiKeys.Count == 0)
        {
            throw new InvalidOperationException("No valid Gemini API key configured.");
        }

        var serializedPayload = JsonSerializer.Serialize(payload);
        var errors = new List<string>();

        for (int mIdx = 0; mIdx < _models.Count; mIdx++)
        {
            var modelName = _models[mIdx];
            bool hasMoreModels = mIdx < _models.Count - 1;
            if (hasMoreModels && _modelCooldownUntil.TryGetValue(modelName, out var until) && DateTime.UtcNow < until)
            {
                continue;
            }

            int timeoutSeconds = hasMoreModels ? 9 : 25;
            bool allKeysUnavailable = true;
            int transientKeyFailures = 0;

            for (int keyIdx = 0; keyIdx < _apiKeys.Count; keyIdx++)
            {
                var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(modelName)}:generateContent";
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    request.Headers.Add("x-goog-api-key", _apiKeys[keyIdx]);
                    request.Content = new StringContent(serializedPayload, Encoding.UTF8, "application/json");

                    using var response = await _httpClient.SendAsync(request, attemptCts.Token);
                    var body = await response.Content.ReadAsStringAsync(attemptCts.Token);

                    if (!response.IsSuccessStatusCode)
                    {
                        int status = (int)response.StatusCode;
                        if (status is not (404 or 503 or 429)) allKeysUnavailable = false;
                        else transientKeyFailures++;
                        string shortErr = body.Length > 200 ? body[..200] + "..." : body;
                        errors.Add($"Key#{keyIdx + 1} ({modelName}): HTTP {status} {shortErr}".Trim());
                        _logger.LogWarning("Gemini {Model} Key#{KeyNumber} returned HTTP {Status} ({Tag}).", modelName, keyIdx + 1, status, tag);
                        if (hasMoreModels && transientKeyFailures >= 2) break;
                        continue;
                    }

                    allKeysUnavailable = false;
                    using var doc = JsonDocument.Parse(body);
                    var (text, finishReason) = ExtractCandidateText(doc.RootElement);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        errors.Add($"Key#{keyIdx + 1} ({modelName}): empty candidate (finishReason={finishReason ?? "none"})");
                        continue;
                    }

                    var usage = ParseUsageMetadata(doc.RootElement, modelName);
                    return (text, usage);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    transientKeyFailures++;
                    errors.Add($"Key#{keyIdx + 1} ({modelName}): timed out after {timeoutSeconds}s");
                    _logger.LogWarning("Gemini {Model} Key#{KeyNumber} timed out after {Seconds}s ({Tag}).", modelName, keyIdx + 1, timeoutSeconds, tag);
                    if (hasMoreModels && transientKeyFailures >= 2) break;
                }
                catch (HttpRequestException ex)
                {
                    allKeysUnavailable = false;
                    errors.Add($"Key#{keyIdx + 1} ({modelName}): {ex.Message}");
                    _logger.LogWarning(ex, "Gemini {Model} Key#{KeyNumber} request error ({Tag}).", modelName, keyIdx + 1, tag);
                }
            }

            if (hasMoreModels && allKeysUnavailable)
            {
                _modelCooldownUntil[modelName] = DateTime.UtcNow.AddMinutes(30);
            }
        }

        throw new InvalidOperationException($"All Gemini API attempts failed ({string.Join(" | ", errors)}).");
    }

    internal static (string? Text, string? FinishReason) ExtractCandidateText(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
        {
            return (null, null);
        }

        var cand = candidates[0];
        string? finishReason = cand.TryGetProperty("finishReason", out var frEl) && frEl.ValueKind == JsonValueKind.String
            ? frEl.GetString()
            : null;

        if (!cand.TryGetProperty("content", out var contentEl) ||
            !contentEl.TryGetProperty("parts", out var parts) ||
            parts.GetArrayLength() == 0)
        {
            return (null, finishReason);
        }

        var nonThoughtParts = new List<string>();
        string? fallbackText = null;
        foreach (var part in parts.EnumerateArray())
        {
            if (!part.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                continue;

            var val = textEl.GetString();
            if (string.IsNullOrWhiteSpace(val)) continue;

            fallbackText ??= val;
            bool isThought = part.TryGetProperty("thought", out var thEl) && thEl.ValueKind == JsonValueKind.True;
            if (!isThought)
            {
                nonThoughtParts.Add(val);
            }
        }

        return (nonThoughtParts.Count > 0 ? string.Join("\n", nonThoughtParts) : fallbackText, finishReason);
    }

    private static string ExtractJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        int firstBrace = text.IndexOf('{');
        int lastBrace = text.LastIndexOf('}');
        return firstBrace >= 0 && lastBrace > firstBrace
            ? text[firstBrace..(lastBrace + 1)]
            : text;
    }

    private static string StripCodeFence(string text)
    {
        var cleaned = text.Trim();
        if (cleaned.StartsWith("```"))
        {
            var firstNewline = cleaned.IndexOf('\n');
            var lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && lastFence > firstNewline)
            {
                cleaned = cleaned[(firstNewline + 1)..lastFence].Trim();
            }
        }
        return cleaned;
    }

    private static string NormalizeTool(string? tool)
    {
        var t = (tool ?? "column_grid").Trim().ToLowerInvariant();
        return t is "bordered" or "column_grid" or "prose" or "ocr" ? t : "column_grid";
    }

    private void CleanupOldCacheFile()
    {
        try
        {
            if (File.Exists(_layoutCachePath)) File.Delete(_layoutCachePath);
        }
        catch
        {
            // Ignore cleanup issues
        }
    }

    internal static bool IsPlaceholderKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return true;
        var k = key.Trim();
        return k.Contains("YOUR_GEMINI_API_KEY", StringComparison.OrdinalIgnoreCase) ||
               k.Contains("YOUR_API_KEY", StringComparison.OrdinalIgnoreCase) ||
               k.Equals("changeme", StringComparison.OrdinalIgnoreCase) ||
               k.Equals("placeholder", StringComparison.OrdinalIgnoreCase) ||
               k.Equals("null", StringComparison.OrdinalIgnoreCase) ||
               (k.StartsWith('<') && k.EndsWith('>'));
    }

    internal static List<string> LoadApiKeys(IConfiguration configuration, string contentRootPath)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddKeys(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var part in raw.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!IsPlaceholderKey(part) && seen.Add(part))
                {
                    keys.Add(part);
                }
            }
        }

        ReadDevSettings(contentRootPath, addKey: AddKeys, addModel: null);

        AddKeys(Environment.GetEnvironmentVariable("GEMINI_API_KEYS"));
        AddKeys(Environment.GetEnvironmentVariable("GEMINI_API_KEY"));

        foreach (var child in configuration.GetSection("Gemini:ApiKeys").GetChildren())
            AddKeys(child.Value);
        AddKeys(configuration["Gemini:ApiKeys"]);
        AddKeys(configuration["Gemini:ApiKey"]);

        return keys;
    }

    internal static List<string> LoadModels(IConfiguration configuration, string contentRootPath)
    {
        var models = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddModel(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            foreach (var part in name.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part) && seen.Add(part))
                {
                    models.Add(part);
                }
            }
        }

        // Dev settings overrides primary/fallback models when present
        var devModels = new List<string>();
        ReadDevSettings(contentRootPath, addKey: null, addModel: m => { if (!string.IsNullOrWhiteSpace(m)) devModels.Add(m.Trim()); });
        foreach (var m in devModels) AddModel(m);

        AddModel(configuration["Gemini:Model"]);
        AddModel(configuration["Gemini:FallbackModel"]);
        foreach (var child in configuration.GetSection("Gemini:FallbackModels").GetChildren())
            AddModel(child.Value);
        AddModel(configuration["Gemini:FallbackModels"]);

        if (models.Count == 0)
        {
            AddModel("gemini-3.8-flash");
            AddModel("gemini-3.5-flash");
            AddModel("gemini-3-flash-preview");
        }
        else if (models.Count == 1)
        {
            AddModel("gemini-3.5-flash");
            AddModel("gemini-3-flash-preview");
        }
        else if (!models.Any(m => m.Contains("gemini-3-flash", StringComparison.OrdinalIgnoreCase)))
        {
            AddModel("gemini-3-flash-preview");
        }

        return models;
    }

    private static void ReadDevSettings(string contentRootPath, Action<string?>? addKey, Action<string?>? addModel)
    {
        try
        {
            var devPath = Path.Combine(contentRootPath, "appsettings.Development.json");
            if (!File.Exists(devPath)) return;

            using var doc = JsonDocument.Parse(File.ReadAllText(devPath));
            if (!doc.RootElement.TryGetProperty("Gemini", out var geminiEl)) return;

            if (addKey != null)
            {
                if (geminiEl.TryGetProperty("ApiKeys", out var keysEl) && keysEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in keysEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String) addKey(item.GetString());
                    }
                }
                if (geminiEl.TryGetProperty("ApiKey", out var keyEl) && keyEl.ValueKind == JsonValueKind.String)
                {
                    addKey(keyEl.GetString());
                }
            }

            if (addModel != null)
            {
                if (geminiEl.TryGetProperty("Model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                    addModel(mEl.GetString());
                if (geminiEl.TryGetProperty("FallbackModel", out var fbEl) && fbEl.ValueKind == JsonValueKind.String)
                    addModel(fbEl.GetString());
                if (geminiEl.TryGetProperty("FallbackModels", out var fbsEl) && fbsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in fbsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String) addModel(item.GetString());
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed appsettings.Development.json
        }
    }

    private sealed class GeminiJsonPayload
    {
        public List<List<string?>>? Rows { get; set; }
        public string? Summary { get; set; }
    }

    private sealed class LayoutPlanJson
    {
        public string? PageType { get; set; }
        public double? SplitXPct { get; set; }
        public List<LayoutZoneJson>? Zones { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class LayoutZoneJson
    {
        public string? Name { get; set; }
        public string? Tool { get; set; }
        public double XLeftPct { get; set; }
        public double XRightPct { get; set; } = 1.0;
        public double YTopPct { get; set; }
        public double YBottomPct { get; set; } = 1.0;
    }
}
