namespace PdfSolverMvc.Services;

/// <summary>
/// Lightweight progress tracker for in-flight PDF extraction jobs.
/// </summary>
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
            _jobs[jobId] = new JobProgress
            {
                JobId = jobId,
                FileName = fileName,
                TotalPages = totalPages,
                CurrentPage = 0,
                StartedAtUtc = DateTime.UtcNow,
                IsComplete = false
            };
            return jobId;
        }
    }

    public void UpdateProgress(string jobId, int currentPage, int totalPages = 0)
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
            _jobs.TryGetValue(jobId, out var job);
            return job;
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
}
