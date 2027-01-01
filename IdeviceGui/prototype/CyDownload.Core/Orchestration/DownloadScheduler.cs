using System.IO;
using System.Net.Http;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Net;

namespace CyDownloadRefresh.Core.Orchestration;

/// <summary>一个待下载的任务：包 id + 所属源 + 实际执行体（返回是否命中缓存）+ 可选单项取消令牌。</summary>
public sealed record DownloadJob(
    int Index,
    string PackageId,
    string Repo,
    Func<CancellationToken, Task<bool>> Execute,
    CancellationToken ItemToken = default);

/// <summary>单个任务的结局。</summary>
public sealed record DownloadOutcome(
    int Index,
    string PackageId,
    bool Ok,
    bool FromCache,
    bool Canceled,
    string? Error);

/// <summary>
/// 跨批次共享的全局 + 单源并发限流器（避免多次并发入队各自创建独立信号量导致超额并发）。
/// 原子检查全局与单源额度，杜绝“占着全局槽等单源槽”的队头阻塞与动态调参时的信号量释放竞态。
/// </summary>
public sealed class DownloadConcurrencyLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _repoInUse = new(StringComparer.Ordinal);
    private readonly LinkedList<Waiter> _waiters = new();
    private int _maxGlobal;
    private int _maxPerRepo;
    private int _globalInUse;

    public DownloadConcurrencyLimiter(int maxParallel, int maxPerRepo)
    {
        UpdateLimits(maxParallel, maxPerRepo);
    }

    public int CurrentGlobalInUse
    {
        get { lock (_gate) return _globalInUse; }
    }

    public int GetRepoInUse(string repo)
    {
        lock (_gate) return _repoInUse.TryGetValue(repo, out var count) ? count : 0;
    }

    public void UpdateLimits(int maxParallel, int maxPerRepo)
    {
        var parallel = Math.Clamp(maxParallel, 1, 16);
        var perRepo = Math.Clamp(maxPerRepo, 1, parallel);
        List<Waiter>? granted;
        lock (_gate)
        {
            _maxGlobal = parallel;
            _maxPerRepo = perRepo;
            granted = DispatchLocked();
        }
        DisposeWaiterRegistrations(granted);
    }

    public Task<IDisposable> AcquireAsync(string repo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<IDisposable>(cancellationToken);

        lock (_gate)
        {
            if (CanAcquireLocked(repo))
            {
                AcquireLocked(repo);
                return Task.FromResult<IDisposable>(new Lease(this, repo));
            }

            var waiter = new Waiter(this, repo);
            var node = _waiters.AddLast(waiter);
            waiter.AttachNode(node, cancellationToken);
            return waiter.Tcs.Task;
        }
    }

    private bool CanAcquireLocked(string repo)
    {
        if (_globalInUse >= _maxGlobal) return false;
        var repoCount = _repoInUse.TryGetValue(repo, out var current) ? current : 0;
        return repoCount < _maxPerRepo;
    }

    private void AcquireLocked(string repo)
    {
        _globalInUse++;
        _repoInUse[repo] = _repoInUse.TryGetValue(repo, out var current) ? current + 1 : 1;
    }

    private void Release(string repo)
    {
        List<Waiter>? granted;
        lock (_gate)
        {
            if (_globalInUse > 0) _globalInUse--;
            if (_repoInUse.TryGetValue(repo, out var current))
            {
                if (current <= 1) _repoInUse.Remove(repo);
                else _repoInUse[repo] = current - 1;
            }
            granted = DispatchLocked();
        }
        DisposeWaiterRegistrations(granted);
    }

    private List<Waiter>? DispatchLocked()
    {
        List<Waiter>? granted = null;
        var node = _waiters.First;
        while (node is not null && _globalInUse < _maxGlobal)
        {
            var next = node.Next;
            var waiter = node.Value;
            if (CanAcquireLocked(waiter.Repo))
            {
                _waiters.Remove(node);
                waiter.ClearNode();
                AcquireLocked(waiter.Repo);
                if (!waiter.Tcs.TrySetResult(new Lease(this, waiter.Repo)))
                {
                    // 已在竞态中被取消：立刻归还刚预占的额度并继续扫描队列
                    _globalInUse--;
                    if (_repoInUse.TryGetValue(waiter.Repo, out var current))
                    {
                        if (current <= 1) _repoInUse.Remove(waiter.Repo);
                        else _repoInUse[waiter.Repo] = current - 1;
                    }
                }
                else
                {
                    granted ??= new List<Waiter>();
                    granted.Add(waiter);
                }
            }
            node = next;
        }
        return granted;
    }

    private static void DisposeWaiterRegistrations(List<Waiter>? waiters)
    {
        if (waiters is null) return;
        foreach (var waiter in waiters)
            waiter.DisposeRegistration();
    }

    private void CancelWaiter(Waiter waiter, CancellationToken token)
    {
        lock (_gate)
        {
            if (waiter.Node is not null)
            {
                _waiters.Remove(waiter.Node);
                waiter.ClearNode();
            }
        }
        waiter.Tcs.TrySetCanceled(token);
        waiter.DisposeRegistration();
    }

    private sealed class Waiter(DownloadConcurrencyLimiter owner, string repo)
    {
        public string Repo { get; } = repo;
        public TaskCompletionSource<IDisposable> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; private set; }
        private CancellationTokenRegistration _registration;

        public void AttachNode(LinkedListNode<Waiter> node, CancellationToken token)
        {
            Node = node;
            if (token.CanBeCanceled)
            {
                _registration = token.Register(static state =>
                {
                    var (w, t) = ((Waiter, CancellationToken))state!;
                    w._owner.CancelWaiter(w, t);
                }, (this, token));
            }
        }

        public void ClearNode() => Node = null;
        public void DisposeRegistration() => _registration.Dispose();

        private readonly DownloadConcurrencyLimiter _owner = owner;
    }

    private sealed class Lease(DownloadConcurrencyLimiter owner, string repo) : IDisposable
    {
        private DownloadConcurrencyLimiter? _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(repo);
        }
    }
}

/// <summary>
/// 并行下载调度器（用户 2026-11-17 拍板：默认 4 路、设置可调）。
/// <para>
/// 两条硬约束：
/// <list type="bullet">
/// <item>**全局并发上限**（老源承受力有限，默认 4）；</item>
/// <item>**单源并发上限**（默认 2）：bigboss / apt.gs 这些老服务器并发一高就 502。</item>
/// </list>
/// 单个任务失败会**重试**（默认 3 次尝试、指数退避），仍失败只记录、不拖垮其它任务；
/// 取消时停止派发新任务并等待在跑的任务收尾（不抛给调用方）。
/// </para>
/// </summary>
public static class DownloadScheduler
{
    /// <summary>默认重试次数（含首次）。</summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>退避基数（第 n 次重试等 n × 300ms）。</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(300);

    public static async Task<IReadOnlyList<DownloadOutcome>> RunAsync(
        IReadOnlyList<DownloadJob> jobs,
        int maxParallel,
        int maxPerRepo,
        CancellationToken cancellationToken,
        Action<int>? onStarted = null,
        Action<DownloadOutcome>? onFinished = null,
        DownloadConcurrencyLimiter? limiter = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        var outcomes = new DownloadOutcome[jobs.Count];
        if (jobs.Count == 0) return outcomes;

        var parallel = Math.Clamp(maxParallel, 1, 16);
        var perRepo = Math.Clamp(maxPerRepo, 1, parallel);

        var effectiveLimiter = limiter ?? new DownloadConcurrencyLimiter(parallel, perRepo);

        try
        {
            await Parallel.ForEachAsync(
                jobs,
                new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
                async (job, token) =>
                {
                    using var waitCts = job.ItemToken.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(token, job.ItemToken)
                        : null;
                    var waitToken = waitCts?.Token ?? token;

                    IDisposable lease;
                    try
                    {
                        lease = await effectiveLimiter.AcquireAsync(job.Repo, waitToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (job.ItemToken.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        var canceledOutcome = new DownloadOutcome(
                            job.Index, job.PackageId, Ok: false, FromCache: false, Canceled: true, Error: "canceled");
                        outcomes[job.Index] = canceledOutcome;
                        onFinished?.Invoke(canceledOutcome);
                        return;
                    }

                    using (lease)
                    {
                        if (job.ItemToken.IsCancellationRequested)
                        {
                            var canceledOutcome = new DownloadOutcome(
                                job.Index, job.PackageId, Ok: false, FromCache: false, Canceled: true, Error: "canceled");
                            outcomes[job.Index] = canceledOutcome;
                            onFinished?.Invoke(canceledOutcome);
                            return;
                        }

                        onStarted?.Invoke(job.Index);

                        var outcome = await RunOneAsync(job, token).ConfigureAwait(false);
                        outcomes[job.Index] = outcome;
                        onFinished?.Invoke(outcome);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消是正常收尾：把没跑完的标成取消（已跑完的结果保留）
            for (var index = 0; index < outcomes.Length; index++)
            {
                outcomes[index] ??= new DownloadOutcome(
                    index, jobs[index].PackageId, Ok: false, FromCache: false, Canceled: true, Error: "canceled");
            }
        }

        return outcomes;
    }

    private static async Task<DownloadOutcome> RunOneAsync(DownloadJob job, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        using var linkedCts = job.ItemToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, job.ItemToken)
            : null;
        var effectiveToken = linkedCts?.Token ?? cancellationToken;

        for (var attempt = 1; attempt <= DefaultMaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (job.ItemToken.IsCancellationRequested)
            {
                return new DownloadOutcome(job.Index, job.PackageId, Ok: false, FromCache: false,
                    Canceled: true, Error: "canceled");
            }

            try
            {
                var fromCache = await job.Execute(effectiveToken).ConfigureAwait(false);
                return new DownloadOutcome(job.Index, job.PackageId, Ok: true, FromCache: fromCache,
                    Canceled: false, Error: null);
            }
            catch (OperationCanceledException) when (job.ItemToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // 单项取消不中止整批 Parallel.ForEachAsync（审查 F-2）
                return new DownloadOutcome(job.Index, job.PackageId, Ok: false, FromCache: false,
                    Canceled: true, Error: "canceled");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < DefaultMaxAttempts && IsTransient(ex))
            {
                lastError = ex;
                try
                {
                    await Task.Delay(RetryDelay * attempt, effectiveToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (job.ItemToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return new DownloadOutcome(job.Index, job.PackageId, Ok: false, FromCache: false,
                        Canceled: true, Error: "canceled");
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
                break;
            }
        }

        return new DownloadOutcome(job.Index, job.PackageId, Ok: false, FromCache: false, Canceled: false,
            Error: lastError?.GetType().Name + ": " + lastError?.Message);
    }

    /// <summary>确定性失败（404/403/410/校验失败/缺少 Filename/非 HTTP 重定向/畸形结构）不重试，避免白打老源（M6-3）。</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpDownloadException http => http.StatusCode is null or >= 500 or 408 or 429,
        DebFetchException fetch => fetch.InnerException is not null && IsTransient(fetch.InnerException),
        OperationCanceledException or HttpRequestException or IOException or TimeoutException => true,
        _ => false,
    };

    /// <summary>单源并发上限的默认值（老源 502 较多，先保守）。</summary>
    public const int DefaultMaxPerRepo = 2;
}
