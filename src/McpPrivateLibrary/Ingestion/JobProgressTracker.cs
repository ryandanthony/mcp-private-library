using McpPrivateLibrary.Data;
using McpPrivateLibrary.Models;

namespace McpPrivateLibrary.Ingestion;

/// <summary>
/// Thread-safe progress counters for one job. Workers only bump counters; a single ticker copies
/// them onto the <see cref="Job"/> row about once a second along with the current throughput.
/// Keeping the DB write on a timer means progress costs the same no matter how many workers run,
/// and the reported rate decays to zero (instead of freezing) if the pipeline stalls.
/// </summary>
internal sealed class JobProgressTracker
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly Job _job;
    private readonly LibraryStore _store;
    private readonly ILogger _logger;
    private int _filesTotal;
    private int _filesProcessed;
    private int _chunksTotal;
    private int _chunksEmbedded;

    public JobProgressTracker(Job job, LibraryStore store, ILogger logger)
    {
        _job = job;
        _store = store;
        _logger = logger;
    }

    public void AddChunksTotal(int count) => Interlocked.Add(ref _chunksTotal, count);
    public void AddFilesProcessed(int count) => Interlocked.Add(ref _filesProcessed, count);
    public void AddChunksEmbedded(int count) => Interlocked.Add(ref _chunksEmbedded, count);

    public void SetFiles(int processed, int total)
    {
        Volatile.Write(ref _filesProcessed, processed);
        Volatile.Write(ref _filesTotal, total);
    }

    /// <summary>
    /// Runs one pipeline phase under <paramref name="status"/>, persisting progress while it runs.
    /// Rates are a rolling window during the phase; when it ends they settle on the phase average.
    /// </summary>
    public async Task RunPhaseAsync(JobStatus status, Func<Task> work, CancellationToken ct)
    {
        _job.Status = status;
        CopyCounters();
        await _store.UpdateJobProgressAsync(_job, ct);

        var files = new RateMeter(_job.FilesProcessed);
        var chunks = new RateMeter(_job.ChunksEmbedded);

        using var tickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ticker = TickAsync(files, chunks, tickerCts.Token);
        try
        {
            await work();
        }
        finally
        {
            await tickerCts.CancelAsync();
            await ticker;
            CopyCounters();
            // A phase that never moved a counter leaves the earlier phase's average in place.
            _job.FilesPerSecond = files.Average(_job.FilesProcessed) ?? _job.FilesPerSecond;
            _job.ChunksPerSecond = chunks.Average(_job.ChunksEmbedded) ?? _job.ChunksPerSecond;
        }

        await _store.UpdateJobProgressAsync(_job, ct);
    }

    private async Task TickAsync(RateMeter files, RateMeter chunks, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                CopyCounters();
                _job.FilesPerSecond = files.Sample(_job.FilesProcessed) ?? _job.FilesPerSecond;
                _job.ChunksPerSecond = chunks.Sample(_job.ChunksEmbedded) ?? _job.ChunksPerSecond;
                try
                {
                    await _store.UpdateJobProgressAsync(_job, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Progress is cosmetic; a blip here must not fail the job.
                    _logger.LogWarning(ex, "Job {JobId}: failed to persist progress.", _job.Id);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void CopyCounters()
    {
        _job.FilesTotal = Volatile.Read(ref _filesTotal);
        _job.FilesProcessed = Volatile.Read(ref _filesProcessed);
        _job.ChunksTotal = Volatile.Read(ref _chunksTotal);
        _job.ChunksEmbedded = Volatile.Read(ref _chunksEmbedded);
    }

    /// <summary>Items per second over a short rolling window, plus the average since creation.</summary>
    private sealed class RateMeter
    {
        private static readonly TimeSpan Window = TimeSpan.FromSeconds(15);

        private readonly Queue<(long Timestamp, int Count)> _samples = new();
        private readonly long _startTimestamp = TimeProvider.System.GetTimestamp();
        private readonly int _startCount;

        public RateMeter(int startCount)
        {
            _startCount = startCount;
            _samples.Enqueue((_startTimestamp, startCount));
        }

        /// <summary>Records the current count. Null until the counter first moves.</summary>
        public double? Sample(int count)
        {
            var now = TimeProvider.System.GetTimestamp();
            _samples.Enqueue((now, count));
            while (_samples.Count > 2 && TimeProvider.System.GetElapsedTime(_samples.Peek().Timestamp, now) > Window)
                _samples.Dequeue();

            var oldest = _samples.Peek();
            return count == _startCount ? null : PerSecond(count - oldest.Count, oldest.Timestamp, now);
        }

        public double? Average(int count) => count == _startCount
            ? null
            : PerSecond(count - _startCount, _startTimestamp, TimeProvider.System.GetTimestamp());

        private static double PerSecond(int delta, long from, long to)
            => delta / Math.Max(0.001, TimeProvider.System.GetElapsedTime(from, to).TotalSeconds);
    }
}
