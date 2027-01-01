using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// B3 批量入队性能优化回归（P2-ENQ-1 / P2-ENQ-2）：
/// 1) <c>QueueService.BeginEnqueueBatch</c> 复用 BundleId 索引与单调 OrderIndex，收尾只重排一次，且语义/最终顺序与单条入队等价；
/// 2) <c>DeviceQueueViewModel</c> 批量加入只在收尾重算一次进度，结果与逐行 AddJob 等价；
/// 3) <c>MainViewModel.BatchEnqueueSpaceContext</c> 的 BundleId 集合与待执行区列表保持同步。
/// 全部为纯内存测试，不依赖临时目录。
/// </summary>
public sealed class BatchEnqueuePerfTests
{
    private const string Udid = "0000-batch-enqueue-test";

    private static QueueService NewService() => new(
        new FakeCliRunner(),
        new FakeAfcHelper(),
        readback: null,
        new RecordingProgress<QueueEvent>(),
        new RecordingProgress<LogLine>());

    private static void DisposeService(QueueService service)
    {
        try
        {
            service.ShutdownAsync(TimeSpan.FromMilliseconds(1)).GetAwaiter().GetResult();
        }
        catch
        {
            // 测试清理不抛
        }
    }

    private static QueueService.EnqueueRequest Request(
        string bundleId,
        JobKind kind = JobKind.Install,
        long? fileSizeBytes = 1_000_000,
        long? expectedUncompressedBytes = null,
        string? packageVersion = "1.0") => new(
        Kind: kind,
        BundleId: bundleId,
        FilePath: kind == JobKind.Install ? $@"C:\fake\{bundleId}.ipa" : null,
        PackageKey: kind == JobKind.Install ? $@"C:\fake\{bundleId}.ipa" : null,
        PackageVersion: kind == JobKind.Install ? packageVersion : null,
        ExpectedUncompressedBytes: expectedUncompressedBytes,
        PackageMinOs: null,
        HadInstalledBefore: null,
        PackageDisplayName: null,
        PackageOriginText: null,
        PackageDeviceFamilyText: null,
        ForceInstall: false,
        FileSizeBytes: kind == JobKind.Install ? fileSizeBytes : null);

    private static QueueItem NewItem(
        string bundleId,
        long peakBytes,
        long finalBytes = 0,
        int orderIndex = 0,
        QueueStatus status = QueueStatus.Pending,
        JobKind kind = JobKind.Install)
    {
        var install = kind == JobKind.Install;
        return new QueueItem
        {
            Udid = Udid,
            Kind = kind,
            BundleId = bundleId,
            FilePath = install ? $@"C:\fake\{bundleId}.ipa" : null,
            PackageKey = install ? $@"C:\fake\{bundleId}.ipa" : null,
            PeakBytes = peakBytes,
            FinalBytes = finalBytes,
            OrderIndex = orderIndex,
            Status = status,
        };
    }

    private static int ComparePendingKey(QueueItem left, QueueItem right)
    {
        var byKind = right.Kind == JobKind.Uninstall
            ? (left.Kind == JobKind.Uninstall ? 0 : 1)
            : (left.Kind == JobKind.Uninstall ? -1 : 0);
        if (byKind != 0) return byKind;
        var byPeak = right.PeakBytes.CompareTo(left.PeakBytes);
        return byPeak != 0 ? byPeak : right.FinalBytes.CompareTo(left.FinalBytes);
    }

    // ── 1. 批量 200 条：语义/顺序与单条入队等价，重排只执行 1 次 ──────────────

    [Fact]
    public void 批量入队200条_排序与OrderIndex与单条等价_且ReorderPending只执行1次()
    {
        var requests = new List<QueueService.EnqueueRequest>(200);
        for (var i = 0; i < 200; i++)
        {
            var kind = i % 7 == 0 ? JobKind.Uninstall : JobKind.Install;
            var fileSize = 1_000_000L + (i % 11) * 100_000L;
            long? expected = i % 4 == 0 ? null : 300_000L * (i % 4);
            requests.Add(Request($"com.perf.{i:000}", kind, fileSize, expected));
        }

        var single = NewService();
        var batched = NewService();
        try
        {
            var singleResults = new List<EnqueueResult>(requests.Count);
            foreach (var request in requests)
                singleResults.Add(single.Enqueue(Udid, request));

            Assert.Equal((long)requests.Count, single.ReorderPendingCallCount);

            var batchResults = new List<EnqueueResult>(requests.Count);
            using (var scope = batched.BeginEnqueueBatch(Udid))
            {
                foreach (var request in requests)
                    batchResults.Add(scope.Enqueue(request));

                // 提交前不逐行重排
                Assert.Equal(0, scope.ReorderCalls);
                Assert.Equal(0L, batched.ReorderPendingCallCount);

                Assert.True(scope.Commit());
                Assert.True(scope.IsCommitted);
                Assert.Equal(1, scope.ReorderCalls);
                Assert.Equal(1L, batched.ReorderPendingCallCount);
                Assert.Equal(requests.Count, scope.MutatedCount);

                // 幂等：再次 Commit 不重复重排
                Assert.False(scope.Commit());
                Assert.Equal(1L, batched.ReorderPendingCallCount);
            }

            // Dispose 在已提交后不再重排
            Assert.Equal(1L, batched.ReorderPendingCallCount);

            Assert.Equal(requests.Count, batchResults.Count);
            for (var i = 0; i < requests.Count; i++)
            {
                Assert.Equal(EnqueueDisposition.Added, batchResults[i].Disposition);
                Assert.Equal(singleResults[i].Disposition, batchResults[i].Disposition);
                Assert.Equal(singleResults[i].Item.Status, batchResults[i].Item.Status);
                Assert.Equal(singleResults[i].Item.Kind, batchResults[i].Item.Kind);
                Assert.Equal(singleResults[i].Item.BundleId, batchResults[i].Item.BundleId);
            }

            var singleItems = single.Snapshot(Udid);
            var batchItems = batched.Snapshot(Udid);
            Assert.Equal(requests.Count, singleItems.Count);
            Assert.Equal(requests.Count, batchItems.Count);

            var singleOrder = singleItems.Select(x => x.BundleId).ToArray();
            var batchOrder = batchItems.Select(x => x.BundleId).ToArray();
            Assert.Equal(singleOrder, batchOrder);

            var singleById = singleItems.ToDictionary(x => x.BundleId, StringComparer.OrdinalIgnoreCase);
            foreach (var item in batchItems)
            {
                var baseline = singleById[item.BundleId];
                Assert.Equal(baseline.OrderIndex, item.OrderIndex);
                Assert.Equal(baseline.PeakBytes, item.PeakBytes);
                Assert.Equal(baseline.FinalBytes, item.FinalBytes);
                Assert.Equal(baseline.Kind, item.Kind);
            }

            // 排序键不变量：卸载优先 → PeakBytes 降序 → FinalBytes 降序（OrderIndex 由 ReorderPending 赋为升序序号）
            var pending = batchItems.Where(x => x.Status == QueueStatus.Pending).ToList();
            Assert.Equal(pending.Count, pending.Select(x => x.OrderIndex).Distinct().Count());
            for (var i = 1; i < pending.Count; i++)
                Assert.True(ComparePendingKey(pending[i - 1], pending[i]) <= 0,
                    $"pending 顺序违反排序键：{pending[i - 1].BundleId} → {pending[i].BundleId}");
        }
        finally
        {
            DisposeService(single);
            DisposeService(batched);
        }
    }

    // ── 2. 同 BundleId 语义：Reset / AlreadyRunning / KindConflict ───────────

    [Fact]
    public void 批量入队_Reset_AlreadyRunning_KindConflict语义与单条等价()
    {
        var single = NewService();
        var batched = NewService();
        try
        {
            // 预置三条：reset(安装, 已结束→可重置)、running(安装, 在飞)、conflict(卸载, 未结束→安装冲突)
            void Seed(QueueService service)
            {
                service.Enqueue(Udid, Request("com.batch.reset", fileSizeBytes: 500_000));
                service.Enqueue(Udid, Request("com.batch.running", fileSizeBytes: 400_000));
                service.Enqueue(Udid, Request("com.batch.conflict", JobKind.Uninstall));
                var seeded = service.Snapshot(Udid);
                seeded.First(x => x.BundleId == "com.batch.reset").Status = QueueStatus.Done;
                seeded.First(x => x.BundleId == "com.batch.running").Status = QueueStatus.Installing;
            }

            Seed(single);
            Seed(batched);

            var batchRequests = new[]
            {
                Request("com.batch.new", fileSizeBytes: 900_000),
                Request("com.batch.reset", fileSizeBytes: 600_000, expectedUncompressedBytes: 2_000_000, packageVersion: "2.0"),
                Request("com.batch.running", fileSizeBytes: 300_000),
                Request("com.batch.conflict", fileSizeBytes: 700_000),
                Request("com.batch.new", fileSizeBytes: 800_000, packageVersion: "2.0"),
            };

            var singleResults = new List<EnqueueResult>();
            foreach (var request in batchRequests)
                singleResults.Add(single.Enqueue(Udid, request));

            var batchResults = new List<EnqueueResult>();
            using (var scope = batched.BeginEnqueueBatch(Udid))
            {
                Assert.Equal(0L, batched.ReorderPendingCallCount - 3);   // 预置三条各触发一次单条重排
                foreach (var request in batchRequests)
                    batchResults.Add(scope.Enqueue(request));

                Assert.True(scope.Commit());
                Assert.Equal(1, scope.ReorderCalls);
                Assert.Equal(1L, batched.ReorderPendingCallCount - 3);
                Assert.Equal(3, scope.MutatedCount);   // Added(new) + Reset(reset) + Reset(new)
            }

            var expectedDispositions = new[]
            {
                EnqueueDisposition.Added,
                EnqueueDisposition.Reset,
                EnqueueDisposition.AlreadyRunning,
                EnqueueDisposition.KindConflict,
                EnqueueDisposition.Reset,
            };
            Assert.Equal(expectedDispositions, batchResults.Select(x => x.Disposition).ToArray());
            Assert.Equal(expectedDispositions, singleResults.Select(x => x.Disposition).ToArray());

            // 批内二次入队同 BundleId：复用第一次 Added 的同一行（Reset）
            Assert.Same(batchResults[0].Item, batchResults[4].Item);
            Assert.Equal("2.0", batchResults[4].Item.PackageVersion);
            Assert.Equal(QueueStatus.Pending, batchResults[4].Item.Status);

            // 在飞与冲突项保持原状态/类型
            Assert.Equal(QueueStatus.Installing, batchResults[2].Item.Status);
            Assert.Equal(JobKind.Uninstall, batchResults[3].Item.Kind);
            Assert.Equal(QueueStatus.Pending, batchResults[3].Item.Status);

            var singleItems = single.Snapshot(Udid);
            var batchItems = batched.Snapshot(Udid);
            Assert.Equal(4, singleItems.Count);
            Assert.Equal(4, batchItems.Count);
            Assert.Equal(singleItems.Select(x => x.BundleId).ToArray(), batchItems.Select(x => x.BundleId).ToArray());

            var singleByBundle = singleItems.ToDictionary(x => x.BundleId, StringComparer.OrdinalIgnoreCase);
            foreach (var item in batchItems)
            {
                var baseline = singleByBundle[item.BundleId];
                Assert.Equal(baseline.Status, item.Status);
                Assert.Equal(baseline.Kind, item.Kind);
                Assert.Equal(baseline.PackageVersion, item.PackageVersion);
                Assert.Equal(baseline.OrderIndex, item.OrderIndex);
                Assert.Equal(baseline.PeakBytes, item.PeakBytes);
                Assert.Equal(baseline.FinalBytes, item.FinalBytes);
            }

            // 卸载项待执行区排最前（OrderIndex 0）
            var conflict = batchItems.First(x => x.BundleId == "com.batch.conflict");
            Assert.Equal(0, conflict.OrderIndex);
        }
        finally
        {
            DisposeService(single);
            DisposeService(batched);
        }
    }

    // ── 3. 批内外部单条入队/重置改变版本：缓存索引自动重建不失效 ─────────────

    [Fact]
    public void 批量作用域中途外部单条入队_索引自动重建且不产生重复行()
    {
        var single = NewService();
        var batched = NewService();
        try
        {
            var batchResults = new List<EnqueueResult>();
            using (var scope = batched.BeginEnqueueBatch(Udid))
            {
                batchResults.Add(scope.Enqueue(Request("com.a", fileSizeBytes: 500_000)));
                batchResults.Add(scope.Enqueue(Request("com.b", fileSizeBytes: 400_000)));

                // 外部单条入队插入新包（改变队列版本并触发单条重排）
                var external = batched.Enqueue(Udid, Request("com.external", fileSizeBytes: 900_000));
                Assert.Equal(EnqueueDisposition.Added, external.Disposition);

                // 外部单条重置批内已加入的 com.b
                var externalReset = batched.Enqueue(Udid, Request("com.b", fileSizeBytes: 300_000, packageVersion: "ext"));
                Assert.Equal(EnqueueDisposition.Reset, externalReset.Disposition);
                Assert.Same(batchResults[1].Item, externalReset.Item);

                // 批内继续加入：必须通过重建后的索引识别 com.b 为已存在（Reset 而非重复 Added）
                var resetB = scope.Enqueue(Request("com.b", fileSizeBytes: 700_000, packageVersion: "batch"));
                var addedC = scope.Enqueue(Request("com.c", fileSizeBytes: 600_000));
                batchResults.Add(resetB);
                batchResults.Add(addedC);

                Assert.Equal(EnqueueDisposition.Reset, resetB.Disposition);
                Assert.Same(batchResults[1].Item, resetB.Item);
                Assert.Equal("batch", resetB.Item.PackageVersion);
                Assert.Equal(EnqueueDisposition.Added, addedC.Disposition);

                Assert.True(scope.Commit());
                Assert.Equal(1, scope.ReorderCalls);
            }

            var batchItems = batched.Snapshot(Udid);
            Assert.Equal(4, batchItems.Count);
            Assert.Equal(4, batchItems.Select(x => x.BundleId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Single(batchItems, x => x.BundleId == "com.b");

            // 与按同一操作顺序逐条入队的基线比较最终顺序与属性
            single.Enqueue(Udid, Request("com.a", fileSizeBytes: 500_000));
            single.Enqueue(Udid, Request("com.b", fileSizeBytes: 400_000));
            single.Enqueue(Udid, Request("com.external", fileSizeBytes: 900_000));
            single.Enqueue(Udid, Request("com.b", fileSizeBytes: 300_000, packageVersion: "ext"));
            single.Enqueue(Udid, Request("com.b", fileSizeBytes: 700_000, packageVersion: "batch"));
            single.Enqueue(Udid, Request("com.c", fileSizeBytes: 600_000));

            var singleItems = single.Snapshot(Udid);
            Assert.Equal(singleItems.Select(x => x.BundleId).ToArray(), batchItems.Select(x => x.BundleId).ToArray());
            var singleByBundle = singleItems.ToDictionary(x => x.BundleId, StringComparer.OrdinalIgnoreCase);
            foreach (var item in batchItems)
            {
                var baseline = singleByBundle[item.BundleId];
                Assert.Equal(baseline.OrderIndex, item.OrderIndex);
                Assert.Equal(baseline.PeakBytes, item.PeakBytes);
                Assert.Equal(baseline.FinalBytes, item.FinalBytes);
                Assert.Equal(baseline.Status, item.Status);
                Assert.Equal(baseline.PackageVersion, item.PackageVersion);
            }
        }
        finally
        {
            DisposeService(single);
            DisposeService(batched);
        }
    }

    // ── 3b. 异常/未显式 Commit：Dispose 兜底重排且锁状态完好 ─────────────────

    [Fact]
    public void 批量作用域异常退出_Dispose兜底重排且后续单条入队正常()
    {
        var service = NewService();
        try
        {
            var before = service.ReorderPendingCallCount;

            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var scope = service.BeginEnqueueBatch(Udid);
                scope.Enqueue(Request("com.a", fileSizeBytes: 500_000));
                scope.Enqueue(Request("com.b", fileSizeBytes: 900_000));
                Assert.Equal(0, scope.ReorderCalls);
                throw new InvalidOperationException("模拟批量循环中途异常");
            }));

            // Dispose 兜底提交，重排只发生一次
            Assert.Equal(1L, service.ReorderPendingCallCount - before);
            var items = service.Snapshot(Udid);
            Assert.Equal(2, items.Count);
            Assert.Equal(new[] { 0, 1 }, items.Select(x => x.OrderIndex).OrderBy(x => x).ToArray());
            Assert.Equal("com.b", items[0].BundleId);   // 大包排前

            // 锁未丢失/未破坏：后续单条入队正常
            var next = service.Enqueue(Udid, Request("com.c", fileSizeBytes: 100_000));
            Assert.Equal(EnqueueDisposition.Added, next.Disposition);
            Assert.Equal(3, service.Snapshot(Udid).Count);

            // 已提交/已释放的作用域拒绝继续入队
            var scope2 = service.BeginEnqueueBatch(Udid);
            scope2.Commit();
            Assert.Throws<InvalidOperationException>(() => { scope2.Enqueue(Request("com.d")); });
            scope2.Dispose();
            Assert.Throws<ObjectDisposedException>(() => { scope2.Enqueue(Request("com.d")); });
        }
        finally
        {
            DisposeService(service);
        }
    }

    // ── 4. DeviceQueueViewModel 批量加入：仅重算一次，结果与逐行 AddJob 等价 ──

    private static DeviceQueueViewModel NewQueueVm(QueueService queue, string udid) => new(queue, new DeviceInfo
    {
        Udid = udid,
        Name = "Fake iPhone",
        Product = "iPhone4,1",
        Version = "7.1.1",
        CpuArch = "armv7",
    });

    [Fact]
    public void 批量加入100条含同Id复用_RecomputeProgress仅1次且进度与逐行等价()
    {
        var service = NewService();
        try
        {
            var items = new List<QueueItem>(100);
            QueueItem? reuseTarget = null;
            for (var i = 0; i < 99; i++)
            {
                var status = (i % 10) switch
                {
                    0 => QueueStatus.Done,
                    1 => QueueStatus.Failed,
                    2 => QueueStatus.Cancelled,
                    3 => QueueStatus.Installing,
                    _ => QueueStatus.Pending,
                };
                var kind = i == 5 ? JobKind.Uninstall : JobKind.Install;
                var item = new QueueItem
                {
                    Udid = Udid,
                    Kind = kind,
                    BundleId = $"com.dqvm.{i:000}",
                    FilePath = kind == JobKind.Install ? $@"C:\fake\dqvm{i}.ipa" : null,
                    PackageKey = kind == JobKind.Install ? $@"C:\fake\dqvm{i}.ipa" : null,
                    PeakBytes = 1_000 + (i % 13) * 100L,
                    FinalBytes = 500 + (i % 7) * 50L,
                    OrderIndex = i,
                    Status = status,
                    Note = i % 10 == 1 ? "failed" : null,
                    ExpectedUncompressedBytes = i % 10 == 3 ? 5_000 : null,
                };
                if (i == 10) reuseTarget = item;
                items.Add(item);
            }

            // 第 100 条：与第 11 条同 Id（AddJob 走 UpdateFrom 原地覆盖，不新增行）
            Assert.NotNull(reuseTarget);
            items.Add(reuseTarget!);

            var seqVm = NewQueueVm(service, Udid);
            var batchVm = NewQueueVm(service, Udid);
            var space = new DiskUsage(true, 10L * 1024 * 1024 * 1024, 6L * 1024 * 1024 * 1024);
            seqVm.Device.SetSpace(space);
            batchVm.Device.SetSpace(space);

            // 逐行 AddJob：每次都会重算
            foreach (var item in items)
                seqVm.AddJob(item);
            Assert.Equal(items.Count, seqVm.RecomputeProgressCountForTesting);
            Assert.Equal(99, seqVm.Jobs.Count);

            // 批量加入：循环期间零重算，CommitBatchAdd 只重算一次
            var startCount = batchVm.RecomputeProgressCountForTesting;
            batchVm.BeginBatchAdd();
            foreach (var item in items)
                batchVm.AddJob(item);
            Assert.Equal(startCount, batchVm.RecomputeProgressCountForTesting);
            Assert.Equal(0, batchVm.RecomputeProgressCountForTesting);
            Assert.Equal(99, batchVm.Jobs.Count);

            batchVm.CommitBatchAdd();
            Assert.Equal(1, batchVm.RecomputeProgressCountForTesting);

            // 嵌套 Begin/Commit：最外层才重算
            batchVm.BeginBatchAdd();
            batchVm.BeginBatchAdd();
            batchVm.AddJob(NewItem("com.dqvm.nested", peakBytes: 2_000, orderIndex: 101));
            batchVm.CommitBatchAdd();
            Assert.Equal(1, batchVm.RecomputeProgressCountForTesting);
            batchVm.CommitBatchAdd();
            Assert.Equal(2, batchVm.RecomputeProgressCountForTesting);

            // 空批次不重算
            batchVm.BeginBatchAdd();
            batchVm.CommitBatchAdd();
            Assert.Equal(2, batchVm.RecomputeProgressCountForTesting);

            // 移除嵌套测试加入的那一条，恢复与逐行基线同构的 99 行后再比较
            var nestedId = batchVm.Jobs.First(j => j.BundleId == "com.dqvm.nested").Id;
            batchVm.RemoveJob(nestedId);

            Assert.Equal(seqVm.Jobs.Select(j => j.Id).ToArray(), batchVm.Jobs.Select(j => j.Id).ToArray());
            Assert.Equal(seqVm.ProgressTotal, batchVm.ProgressTotal);
            Assert.Equal(seqVm.ProgressDone, batchVm.ProgressDone);
            Assert.Equal(seqVm.ProgressFailed, batchVm.ProgressFailed);
            Assert.Equal(seqVm.ProgressUnfinished, batchVm.ProgressUnfinished);
            Assert.Equal(seqVm.ProgressFraction, batchVm.ProgressFraction);
            Assert.Equal(seqVm.ProgressVisual, batchVm.ProgressVisual);
            Assert.Equal(seqVm.ProgressText, batchVm.ProgressText);
            Assert.Equal(seqVm.SpaceAfterText, batchVm.SpaceAfterText);
            Assert.Equal(seqVm.IsSpaceAfterLow, batchVm.IsSpaceAfterLow);
            Assert.Equal(
                seqVm.TabBlocks.Select(b => (b.Id, b.Visual)).ToArray(),
                batchVm.TabBlocks.Select(b => (b.Id, b.Visual)).ToArray());
            Assert.Equal(
                seqVm.Jobs.Select(j => (j.Id, j.Kind, j.Status, j.PeakBytes, j.OrderIndex, j.BundleId)).ToArray(),
                batchVm.Jobs.Select(j => (j.Id, j.Kind, j.Status, j.PeakBytes, j.OrderIndex, j.BundleId)).ToArray());

            // AddJobs 便捷入口：异常安全且同样只重算一次
            var beforeAddJobs = batchVm.RecomputeProgressCountForTesting;
            batchVm.AddJobs(new[] { NewItem("com.dqvm.single", peakBytes: 3_000, orderIndex: 102) });
            Assert.Equal(beforeAddJobs + 1, batchVm.RecomputeProgressCountForTesting);
            Assert.Equal(100, batchVm.Jobs.Count);
        }
        finally
        {
            DisposeService(service);
        }
    }

    // ── 5. BatchEnqueueSpaceContext：BundleId 集合与 pending 列表同步 ─────────

    [Fact]
    public void 空间上下文_RecordEnqueued等价替换与插入_集合与列表保持同步()
    {
        // BatchEnqueueSpaceContext 构造函数约定传入已按 PeakBytes 降序排列的 pendingSorted。
        var pending = new List<QueueItem>
        {
            NewItem("com.b", peakBytes: 300, finalBytes: 100, orderIndex: 1),
            NewItem("com.c", peakBytes: 200, finalBytes: 80, orderIndex: 2),
            NewItem("com.a", peakBytes: 100, finalBytes: 50, orderIndex: 0),
        };
        var context = new MainViewModel.BatchEnqueueSpaceContext(
            skipCheck: false,
            isStale: false,
            freeBytes: 10_000,
            spaceCapturedUtc: DateTimeOffset.UtcNow,
            inFlightUnreflected: new List<(QueueItem Item, string? DoneBundleId)>(),
            pendingSorted: pending);

        string[] Bundles() => context.PendingSortedForTesting.Select(x => x.BundleId).ToArray();

        Assert.Equal(new[] { "com.b", "com.c", "com.a" }, Bundles());
        Assert.True(context.PendingBundlesContainsForTesting("com.a"));
        Assert.True(context.PendingBundlesContainsForTesting("com.b"));
        Assert.True(context.PendingBundlesContainsForTesting("com.c"));
        Assert.False(context.PendingBundlesContainsForTesting("com.none"));

        // 重复 BundleId：替换为新的 Pending 条目并按峰值重新插入
        var oldA = pending.First(x => x.BundleId == "com.a");
        var newA = NewItem("com.a", peakBytes: 400, orderIndex: 99);
        context.RecordEnqueued(newA);
        Assert.Equal(new[] { "com.a", "com.b", "com.c" }, Bundles());
        Assert.DoesNotContain(oldA, context.PendingSortedForTesting);
        Assert.Contains(newA, context.PendingSortedForTesting);
        Assert.True(context.PendingBundlesContainsForTesting("com.a"));
        Assert.Equal(3, context.PendingSortedForTesting.Count);

        // 新 BundleId：插入正确位置并登记集合
        var newD = NewItem("com.d", peakBytes: 250, orderIndex: 5);
        context.RecordEnqueued(newD);
        Assert.Equal(new[] { "com.a", "com.b", "com.d", "com.c" }, Bundles());
        Assert.True(context.PendingBundlesContainsForTesting("com.d"));

        // 同 BundleId 但状态变成 Suspended：移除旧 pending 条目且不再插入集合
        var suspendedB = NewItem("com.b", peakBytes: 999, status: QueueStatus.Suspended);
        context.RecordEnqueued(suspendedB);
        Assert.Equal(new[] { "com.a", "com.d", "com.c" }, Bundles());
        Assert.False(context.PendingBundlesContainsForTesting("com.b"));

        // 大小写不敏感匹配（OrdinalIgnoreCase）
        var upperA = NewItem("COM.A", peakBytes: 50, orderIndex: 7);
        context.RecordEnqueued(upperA);
        Assert.Equal(new[] { "com.d", "com.c", "COM.A" }, Bundles());
        Assert.Single(context.PendingSortedForTesting, x => string.Equals(x.BundleId, "com.a", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(upperA, context.PendingSortedForTesting);
        Assert.True(context.PendingBundlesContainsForTesting("com.a"));

        // Uninstall 条目不计入空间投影
        var beforeKind = context.PendingSortedForTesting.Count;
        context.RecordEnqueued(NewItem("com.uninstall", peakBytes: 5_000, kind: JobKind.Uninstall));
        Assert.Equal(beforeKind, context.PendingSortedForTesting.Count);
        Assert.False(context.PendingBundlesContainsForTesting("com.uninstall"));

        // skipCheck=true 时直接跳过，不改列表与集合
        var skipPending = new List<QueueItem> { NewItem("com.skip", peakBytes: 100, orderIndex: 0) };
        var skipContext = new MainViewModel.BatchEnqueueSpaceContext(
            skipCheck: true,
            isStale: false,
            freeBytes: 0,
            spaceCapturedUtc: DateTimeOffset.UtcNow,
            inFlightUnreflected: new List<(QueueItem Item, string? DoneBundleId)>(),
            pendingSorted: skipPending);
        skipContext.RecordEnqueued(NewItem("com.skip.new", peakBytes: 500, orderIndex: 1));
        Assert.Single(skipContext.PendingSortedForTesting);
        Assert.True(skipContext.PendingBundlesContainsForTesting("com.skip"));
        Assert.False(skipContext.PendingBundlesContainsForTesting("com.skip.new"));

        // CheckCandidate 投影与用当前列表重建的上下文结果完全一致（集合未污染投影）
        var rebuilt = new MainViewModel.BatchEnqueueSpaceContext(
            skipCheck: false,
            isStale: false,
            freeBytes: 10_000,
            spaceCapturedUtc: context.SpaceCapturedUtc,
            inFlightUnreflected: new List<(QueueItem Item, string? DoneBundleId)>(),
            pendingSorted: context.PendingSortedForTesting.ToList());
        foreach (var (bundleId, peakBytes) in new[] { ("com.candidate", 600L), ("com.d", 1_000_000L), ("com.a", 10L) })
        {
            var leftOk = context.CheckCandidate(bundleId, peakBytes, out var leftRequired);
            var rightOk = rebuilt.CheckCandidate(bundleId, peakBytes, out var rightRequired);
            Assert.Equal(rightOk, leftOk);
            Assert.Equal(rightRequired, leftRequired);
        }
    }
}
