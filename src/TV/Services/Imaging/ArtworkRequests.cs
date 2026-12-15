namespace TV.Services.Imaging;

/// <summary>One transfer per artwork key. An abandoned card releases just
/// its own interest. Once the last reader leaves, cancel queued I/O too.</summary>
internal sealed class ArtworkRequests<T>
{
    private sealed class Job(Func<CancellationToken, Task<T>> operation) : IDisposable
    {
        internal readonly CancellationTokenSource Lifetime = new();
        public void Dispose() => Lifetime.Dispose();
        internal int Readers;
        internal Task<T>? Result;
        internal Task<T> Start() => Result ??= Task.Run(() => operation(Lifetime.Token));
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    internal bool Contains(string key)
    {
        lock (_sync) return _jobs.ContainsKey(key);
    }

    internal async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Job job;
        Task<T> result;
        lock (_sync)
        {
            if (!_jobs.TryGetValue(key, out job!)) _jobs.Add(key, job = new Job(operation));
            job.Readers++;
            result = job.Start();
        }
        try { return await result.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            bool last;
            lock (_sync)
            {
                last = --job.Readers == 0;
                if (last && _jobs.TryGetValue(key, out var current) && current == job) _jobs.Remove(key);
            }
            if (last) _ = RetireAsync(job, result);
        }
    }

    private static async Task RetireAsync(Job job, Task<T> result)
    {
        try
        {
            if (!result.IsCompleted) await job.Lifetime.CancelAsync().ConfigureAwait(false);
            await result.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log($"封面任务结束 {ex.GetType().Name}"); }
        finally { job.Dispose(); }
    }
}
