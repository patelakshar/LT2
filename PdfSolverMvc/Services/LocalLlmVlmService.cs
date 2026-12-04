using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PDFtoImage;
using SkiaSharp;

namespace PdfSolverMvc.Services;

// Local Ollama VLM + LLM service; dormant until enabled in config or explicitly started/toggled from UI.
public sealed class LocalLlmVlmService
{
    private readonly HttpClient _httpClient;
    private volatile bool _enabled;
    private readonly string _baseUrl;
    private readonly string _visionModel;
    private readonly string _textModel;
    private readonly int _renderDpi;
    private readonly int _maxImageDim;
    private readonly ILogger<LocalLlmVlmService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true
    };

    public LocalLlmVlmService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<LocalLlmVlmService> logger)
    {
        _httpClient = httpClient;
        int timeoutSec = Math.Clamp(configuration.GetValue<int?>("Ollama:TimeoutSeconds") ?? 180, 30, 600);
        _httpClient.Timeout = TimeSpan.FromSeconds(timeoutSec);

        _enabled = configuration.GetValue<bool?>("Ollama:Enabled") ?? false;
        _baseUrl = (configuration["Ollama:BaseUrl"] ?? "http://localhost:11434").TrimEnd('/');
        _visionModel = configuration["Ollama:VisionModel"] ?? "qwen2.5vl:3b";
        _textModel = configuration["Ollama:TextModel"] ?? _visionModel;
        _renderDpi = Math.Clamp(configuration.GetValue<int?>("Ollama:RenderDpi") ?? 135, 100, 220);
        _maxImageDim = Math.Clamp(configuration.GetValue<int?>("Ollama:MaxImageDim") ?? 960, 720, 1600);
        _logger = logger;
    }

    public bool IsEnabled => _enabled;
    public string ActiveVisionModel => _visionModel;
    public string ActiveTextModel => _textModel;

    public void SetRuntimeEnabled(bool enabled) => _enabled = enabled;

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default, bool forceCheck = false)
    {
        if (!_enabled && !forceCheck) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var resp = await _httpClient.GetAsync($"{_baseUrl}/api/tags", cts.Token);
            if (!resp.IsSuccessStatusCode) return false;

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            return body.Contains(GetModelBaseName(_visionModel), StringComparison.OrdinalIgnoreCase) ||
                   body.Contains(GetModelBaseName(_textModel), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Reachable, bool ModelReady, string Message)> EnsureRunningAndStatusAsync(
        bool startIfStopped = false,
        CancellationToken cancellationToken = default)
    {
        var (reachable, hasModel) = await ProbeServerAsync(cancellationToken);
        if (!reachable && startIfStopped)
        {
            TryStartOllamaServerProcess();
            for (int i = 0; i < 8; i++)
            {
                await Task.Delay(500, cancellationToken);
                (reachable, hasModel) = await ProbeServerAsync(cancellationToken);
                if (reachable) break;
            }
        }

        if (!reachable)
        {
            return (false, false, $"Ollama is not running at {_baseUrl}. Start Ollama (`ollama serve`) and try again.");
        }

        return hasModel
            ? (true, true, $"Ollama is running with '{_visionModel}' ready.")
            : (true, false, $"Ollama is running, but model '{_visionModel}' is not pulled yet (`ollama pull {_visionModel}`).");
    }

    private async Task<(bool Reachable, bool HasModel)> ProbeServerAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var resp = await _httpClient.GetAsync($"{_baseUrl}/api/tags", cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, false);

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            bool hasModel = body.Contains(GetModelBaseName(_visionModel), StringComparison.OrdinalIgnoreCase) ||
                            body.Contains(GetModelBaseName(_textModel), StringComparison.OrdinalIgnoreCase);
            return (true, hasModel);
        }
        catch
        {
            return (false, false);
        }
    }

    private void TryStartOllamaServerProcess()
    {
        try
        {
            var exe = OperatingSystem.IsWindows()
                ? "ollama.exe"
                : (File.Exists("/usr/local/bin/ollama") ? "/usr/local/bin/ollama" : "ollama");
            var psi = new ProcessStartInfo(exe, "serve")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not auto-start Ollama process");
        }
    }

    public async Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string reason,
        string? cleanReferenceText = null,
        CancellationToken cancellationToken = default,
        bool forceRun = false)
    {
        if (!_enabled && !forceRun)
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Local Ollama VLM is disabled.");
        }

        try
        {
            byte[] imgBytes = RenderCappedPng(pdfFilePath, zeroBasedPageIndex);
            var refSection = string.IsNullOrWhiteSpace(cleanReferenceText)
                ? string.Empty
                : "\n\nLOCAL PYTHON/OCR WORD REFERENCE (use exact numbers/codes/units from this reference; never guess unseen text):\n" +
                  (cleanReferenceText.Length > 2800 ? cleanReferenceText[..2800] : cleanReferenceText);

            var prompt =
                "Extract the full engineering table/datasheet on this PDF page into strict JSON: " +
                "{\"rows\":[[\"c1\",\"c2\",...]],\"summary\":\"1-line summary\"}.\n" +
                "Rules: (1) Every row MUST have the exact same column count (pad blank cells with \"\"). " +
                "(2) Wrap ONLY visually crossed-out/struck text in ~~text~~ (do not strike uncrossed lines). " +
                "(3) Keep side-by-side panels aligned in columns without slicing labels. " +
                "(4) Preserve exact numbers, decimals, MESC codes, DN sizes, units (°C, bar.g, m3/h), and signs." +
                $"\nTrigger: {reason}.{refSection}";

            var rawText = await CallOllamaChatAsync(
                _visionModel,
                prompt,
                new[] { Convert.ToBase64String(imgBytes) },
                numPredict: 1536,
                cancellationToken);

            return ParseTableJsonResult(rawText, _visionModel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local Ollama VLM extraction failed on page {Page}", zeroBasedPageIndex + 1);
            return new GeminiExtractionResult(false, new(), string.Empty, Error: ex.Message);
        }
    }

    public async Task<(bool Verified, string Summary)> VerifyPageLayoutWithVlmAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        List<List<string>> extractedRows,
        CancellationToken cancellationToken = default,
        bool forceRun = false)
    {
        if (!_enabled && !forceRun) return (false, string.Empty);

        try
        {
            byte[] imgBytes = RenderCappedPng(pdfFilePath, zeroBasedPageIndex);
            var sampleRows = string.Join("\n", extractedRows.Take(12).Select(r => string.Join(" | ", r.Where(c => !string.IsNullOrWhiteSpace(c)).Take(8))));
            if (sampleRows.Length > 1200) sampleRows = sampleRows[..1200];

            var prompt =
                "Visually inspect this PDF page image against the sample extracted rows and reply with short JSON ONLY: " +
                "{\"verified\":true,\"layoutType\":\"table|datasheet|split_zone\",\"summary\":\"1-line verification\"}.\n" +
                $"Sample extracted rows:\n{sampleRows}";

            var raw = await CallOllamaChatAsync(
                _visionModel,
                prompt,
                new[] { Convert.ToBase64String(imgBytes) },
                numPredict: 192,
                cancellationToken);
            if (string.IsNullOrWhiteSpace(raw)) return (false, string.Empty);

            using var doc = JsonDocument.Parse(ExtractJsonObject(raw));
            bool ok = !doc.RootElement.TryGetProperty("verified", out var vEl) || vEl.ValueKind != JsonValueKind.False;
            string sum = doc.RootElement.TryGetProperty("summary", out var sEl) ? (sEl.GetString() ?? string.Empty).Trim() : "Verified";
            return (ok, sum);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Local VLM fast verify skipped on page {Page}", zeroBasedPageIndex + 1);
            return (false, string.Empty);
        }
    }

    public async Task<GeminiExtractionResult> ReconcileWithLlmAsync(
        List<List<string>> candidateRows,
        IReadOnlyList<string> missingTokens,
        string? pythonReferenceText,
        CancellationToken cancellationToken = default,
        bool forceRun = false)
    {
        if ((!_enabled && !forceRun) || missingTokens.Count == 0 || candidateRows.Count == 0)
        {
            return new GeminiExtractionResult(false, candidateRows, string.Empty);
        }

        try
        {
            var tablePreview = string.Join("\n", candidateRows.Take(50).Select(r => string.Join(" | ", r)));
            if (tablePreview.Length > 2800) tablePreview = tablePreview[..2800];
            var prompt =
                "Reconcile this extracted engineering table against missing source tokens without hallucinating.\n" +
                $"MISSING SOURCE TOKENS: {string.Join(", ", missingTokens.Take(30))}\n" +
                "Return strict JSON: {\"rows\":[[\"c1\",\"c2\"]],\"summary\":\"reconciled missing tokens\"}.\n\n" +
                $"CURRENT TABLE:\n{tablePreview}\n\n" +
                (string.IsNullOrWhiteSpace(pythonReferenceText) ? string.Empty : $"SOURCE TEXT:\n{pythonReferenceText[..Math.Min(2500, pythonReferenceText.Length)]}");

            var rawText = await CallOllamaChatAsync(_textModel, prompt, null, numPredict: 1536, cancellationToken);
            return ParseTableJsonResult(rawText, _textModel);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Local LLM reconciliation skipped");
            return new GeminiExtractionResult(false, candidateRows, string.Empty, Error: ex.Message);
        }
    }

    private async Task<string?> CallOllamaChatAsync(
        string model,
        string prompt,
        string[]? base64Images,
        int numPredict,
        CancellationToken cancellationToken)
    {
        var message = new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["content"] = prompt
        };
        if (base64Images is { Length: > 0 })
        {
            message["images"] = base64Images;
        }

        var payload = new
        {
            model,
            stream = false,
            format = "json",
            messages = new[] { message },
            options = new
            {
                temperature = 0.0,
                num_ctx = 4096,
                num_predict = numPredict
            }
        };

        var json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/chat")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        using var resp = await _httpClient.SendAsync(req, cancellationToken);
        var respBody = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Ollama HTTP {(int)resp.StatusCode}: {respBody}");
        }

        using var doc = JsonDocument.Parse(respBody);
        if (doc.RootElement.TryGetProperty("message", out var msgEl) &&
            msgEl.TryGetProperty("content", out var contentEl))
        {
            return contentEl.GetString();
        }
        return null;
    }

    private byte[] RenderCappedPng(string pdfPath, int zeroBasedPageIndex)
    {
        using var fs = File.OpenRead(pdfPath);
#pragma warning disable CA1416
        using var bitmap = Conversion.ToImage(fs, page: (Index)zeroBasedPageIndex, options: new RenderOptions(Dpi: _renderDpi));
#pragma warning restore CA1416

        SKBitmap target = bitmap;
        SKBitmap? resized = null;
        int maxSide = Math.Max(bitmap.Width, bitmap.Height);
        if (maxSide > _maxImageDim)
        {
            double scale = _maxImageDim / (double)maxSide;
            int w = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            int h = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
            resized = bitmap.Resize(new SKImageInfo(w, h), SKFilterQuality.High);
            if (resized != null) target = resized;
        }

        try
        {
            using var image = SKImage.FromBitmap(target);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
            return encoded.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static GeminiExtractionResult ParseTableJsonResult(string? rawText, string modelUsed)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Empty local VLM/LLM response");
        }

        var cleaned = ExtractJsonObject(rawText);
        var parsed = JsonSerializer.Deserialize<OllamaRowsJson>(cleaned, JsonOptions);
        if (parsed?.Rows == null || parsed.Rows.Count == 0)
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Local VLM/LLM returned zero rows");
        }

        var normalized = parsed.Rows
            .Where(r => r != null)
            .Select(r => r.Select(c => (c ?? string.Empty).Trim()).ToList())
            .Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c)))
            .ToList();
        if (normalized.Count == 0)
        {
            return new GeminiExtractionResult(false, new(), string.Empty, Error: "Normalized local VLM rows were empty");
        }

        int maxCols = normalized.Max(r => r.Count);
        foreach (var r in normalized)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }

        var content = string.Join("\n", normalized.Select(r => string.Join(" | ", r)));
        return new GeminiExtractionResult(
            true,
            normalized,
            content,
            parsed.Summary?.Trim(),
            Usage: new GeminiTokenUsage($"Local Ollama ({modelUsed})", 0, 0, 0, 0));
    }

    private static string ExtractJsonObject(string raw)
    {
        var s = raw.Trim();
        s = Regex.Replace(s, @"^```(?:json)?\s*|\s*```$", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline).Trim();
        int first = s.IndexOf('{');
        int last = s.LastIndexOf('}');
        return (first >= 0 && last > first) ? s[first..(last + 1)] : s;
    }

    private static string GetModelBaseName(string modelTag)
    {
        int colon = modelTag.IndexOf(':');
        return colon > 0 ? modelTag[..colon] : modelTag;
    }

    private sealed class OllamaRowsJson
    {
        public List<List<string?>>? Rows { get; set; }
        public string? Summary { get; set; }
    }
}
