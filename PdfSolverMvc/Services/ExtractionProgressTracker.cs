namespace PdfSolverMvc.Services;

// Keeps track of in-progress PDF extraction jobs (including active engine/tool) for UI polling.
public class ExtractionProgressTracker
{
    private readonly Dictionary<string, JobProgress> _jobs = new();
    private readonly object _lock = new();

    public class JobProgress
    {
        public string JobId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public int TotalPages { get; set; }
        public int CurrentPage { get; set; }
        public string CurrentTool { get; set; } = "Preparing extraction...";
        public List<string> ToolsUsed { get; set; } = new();
        public DateTime StartedAtUtc { get; set; }
        public DateTime? CompletedAtUtc { get; set; }
        public bool IsComplete { get; set; }
        public string? ErrorMessage { get; set; }
        public string? RedirectUrl { get; set; }
    }

    public string CreateJob(string fileName, int totalPages, string? specificJobId = null)
    {
        lock (_lock)
        {
            var jobId = string.IsNullOrWhiteSpace(specificJobId) ? Guid.NewGuid().ToString("N") : specificJobId;
            if (_jobs.TryGetValue(jobId, out var existing))
            {
                existing.FileName = fileName;
                if (totalPages > 0) existing.TotalPages = totalPages;
                existing.CurrentPage = 0;
                existing.IsComplete = false;
                existing.ErrorMessage = null;
                return jobId;
            }

            _jobs[jobId] = new JobProgress
            {
                JobId = jobId,
                FileName = fileName,
                TotalPages = totalPages,
                CurrentPage = 0,
                CurrentTool = "Preparing extraction...",
                StartedAtUtc = DateTime.UtcNow,
                IsComplete = false
            };
            return jobId;
        }
    }

    public void UpdateProgress(string jobId, int currentPage, int totalPages = 0, string? currentTool = null)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
            {
                if (totalPages > 0)
                {
                    job.TotalPages = totalPages;
                }
                job.CurrentPage = job.TotalPages > 0 ? Math.Min(currentPage, job.TotalPages) : currentPage;
                if (!string.IsNullOrWhiteSpace(currentTool))
                {
                    ApplyToolLocked(job, currentTool);
                }
            }
        }
    }

    public void UpdateTool(string jobId, string currentTool)
    {
        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(currentTool)) return;
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
            {
                ApplyToolLocked(job, currentTool);
            }
        }
    }

    public void CompleteJob(string jobId, string? redirectUrl = null)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
            {
                job.CurrentPage = job.TotalPages > 0 ? job.TotalPages : 1;
                job.CurrentTool = "Completed";
                job.IsComplete = true;
                job.CompletedAtUtc = DateTime.UtcNow;
                job.RedirectUrl = redirectUrl;
            }
        }
    }

    public void FailJob(string jobId, string errorMessage)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
            {
                job.CurrentTool = "Failed";
                job.IsComplete = true;
                job.ErrorMessage = errorMessage;
                job.CompletedAtUtc = DateTime.UtcNow;
            }
        }
    }

    public JobProgress? GetProgress(string jobId)
    {
        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
            {
                return null;
            }

            return new JobProgress
            {
                JobId = job.JobId,
                FileName = job.FileName,
                TotalPages = job.TotalPages,
                CurrentPage = job.CurrentPage,
                CurrentTool = job.CurrentTool,
                ToolsUsed = job.ToolsUsed.ToList(),
                StartedAtUtc = job.StartedAtUtc,
                CompletedAtUtc = job.CompletedAtUtc,
                IsComplete = job.IsComplete,
                ErrorMessage = job.ErrorMessage,
                RedirectUrl = job.RedirectUrl
            };
        }
    }

    public void CleanupOldJobs(TimeSpan maxAge)
    {
        lock (_lock)
        {
            var cutoff = DateTime.UtcNow - maxAge;
            var oldJobs = _jobs
                .Where(kvp => kvp.Value.CompletedAtUtc.HasValue && kvp.Value.CompletedAtUtc < cutoff)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var jobId in oldJobs)
            {
                _jobs.Remove(jobId);
            }
        }
    }

    private static void ApplyToolLocked(JobProgress job, string currentTool)
    {
        job.CurrentTool = currentTool;
        var shortTag = ExtractShortToolName(currentTool);
        if (!string.IsNullOrWhiteSpace(shortTag) &&
            !job.ToolsUsed.Contains(shortTag, StringComparer.OrdinalIgnoreCase))
        {
            job.ToolsUsed.Add(shortTag);
        }
    }

    internal static string ExtractShortToolName(string currentTool)
    {
        if (currentTool.Contains("Poppler", StringComparison.OrdinalIgnoreCase)) return "C++ Poppler";
        if (currentTool.Contains("Multi-Tool", StringComparison.OrdinalIgnoreCase)) return "Multi-Tool Consensus";
        if (currentTool.Contains("Tabula", StringComparison.OrdinalIgnoreCase)) return "Java Tabula";
        if (currentTool.Contains("PDFBox", StringComparison.OrdinalIgnoreCase) || currentTool.Contains("Java", StringComparison.OrdinalIgnoreCase)) return "Java PDFBox";
        if (currentTool.Contains("pdf-inspector", StringComparison.OrdinalIgnoreCase)) return "Rust (pdf_oxide + inspector)";
        if (currentTool.Contains("Rust", StringComparison.OrdinalIgnoreCase)) return "Rust (pdf_oxide)";
        if (currentTool.Contains("OpenCv", StringComparison.OrdinalIgnoreCase)) return "OpenCvSharp4";
        if (currentTool.Contains("PDFtoImage", StringComparison.OrdinalIgnoreCase) || currentTool.Contains("SkiaSharp", StringComparison.OrdinalIgnoreCase)) return "PDFtoImage + SkiaSharp";
        if (currentTool.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase)) return "Sdcb.PaddleOCR";
        if (currentTool.Contains("Gemini", StringComparison.OrdinalIgnoreCase)) return "Gemini AI";
        if (currentTool.Contains("0-Token", StringComparison.OrdinalIgnoreCase)) return "0-Token Scanner";
        if (currentTool.Contains("Smart Memory", StringComparison.OrdinalIgnoreCase) || currentTool.Contains("Smart Correction Memory", StringComparison.OrdinalIgnoreCase)) return "Smart Memory";
        if (currentTool.Contains("VendorTemplate", StringComparison.OrdinalIgnoreCase)) return "VendorTemplate";
        if (currentTool.Contains("CorrectionMemory", StringComparison.OrdinalIgnoreCase)) return "CorrectionMemory";
        if (currentTool.Contains("PdfPig", StringComparison.OrdinalIgnoreCase)) return "PdfPig";
        int paren = currentTool.IndexOf('(');
        return (paren > 0 ? currentTool[..paren] : currentTool).Trim();
    }
}
