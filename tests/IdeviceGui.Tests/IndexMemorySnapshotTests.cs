using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;
using IndexStrings = IdeviceIndex.Resources.Strings;

namespace IdeviceGui.Tests;

public sealed class IndexMemorySnapshotTests
{
    internal sealed record SeedRow(
        string Id,
        string BundleId,
        string Title,
        string Version,
        string MinOs,
        int MinOsNum,
        long Size,
        int SizeExact,
        int DeviceMask,
        string Icon,
        string Category,
        string Subgenre,
        string Developer,
        string Description,
        string SourceId,
        string SourceUrl);

    internal static string CreateRichIndexDb(TestWorkspace ws, IReadOnlyList<SeedRow> rows)
    {
        var dbPath = Path.Combine(ws.Root, "index.db");
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            INSERT INTO meta VALUES ('schema_version', '1'), ('generated_utc', '2026-12-01T00:00:00Z');
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT NOT NULL,
                version TEXT NOT NULL,
                min_os TEXT NOT NULL,
                min_os_num INTEGER NOT NULL,
                arch_mask INTEGER NOT NULL DEFAULT 1,
                size INTEGER NOT NULL,
                size_exact INTEGER NOT NULL DEFAULT 1,
                device_mask INTEGER NOT NULL DEFAULT 0,
                distribution TEXT NOT NULL DEFAULT 'public',
                icon TEXT NOT NULL DEFAULT '',
                category TEXT NOT NULL DEFAULT '',
                subgenre TEXT NOT NULL DEFAULT '',
                developer TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX ix_entries_bundle ON entries(bundle_lower);
            CREATE TABLE descriptions (entry_id TEXT NOT NULL, lang TEXT NOT NULL, text TEXT NOT NULL);
            CREATE TABLE sources (id INTEGER PRIMARY KEY, entry_id TEXT NOT NULL, source_id TEXT NOT NULL, url TEXT NOT NULL, page TEXT NOT NULL, size INTEGER NOT NULL);
            """;
        cmd.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var insE = conn.CreateCommand();
        insE.Transaction = tx;
        insE.CommandText = "INSERT INTO entries VALUES ($id,$b,$bl,$t,$v,$m,$mn,1,$s,$se,$dm,'public',$ic,$c,$sg,$d)";
        var pId = insE.Parameters.Add("$id", SqliteType.Text);
        var pB = insE.Parameters.Add("$b", SqliteType.Text);
        var pBl = insE.Parameters.Add("$bl", SqliteType.Text);
        var pT = insE.Parameters.Add("$t", SqliteType.Text);
        var pV = insE.Parameters.Add("$v", SqliteType.Text);
        var pM = insE.Parameters.Add("$m", SqliteType.Text);
        var pMn = insE.Parameters.Add("$mn", SqliteType.Integer);
        var pS = insE.Parameters.Add("$s", SqliteType.Integer);
        var pSe = insE.Parameters.Add("$se", SqliteType.Integer);
        var pDm = insE.Parameters.Add("$dm", SqliteType.Integer);
        var pIc = insE.Parameters.Add("$ic", SqliteType.Text);
        var pC = insE.Parameters.Add("$c", SqliteType.Text);
        var pSg = insE.Parameters.Add("$sg", SqliteType.Text);
        var pD = insE.Parameters.Add("$d", SqliteType.Text);

        using var insDesc = conn.CreateCommand();
        insDesc.Transaction = tx;
        insDesc.CommandText = "INSERT INTO descriptions VALUES ($id, 'en', $txt)";
        var dId = insDesc.Parameters.Add("$id", SqliteType.Text);
        var dTxt = insDesc.Parameters.Add("$txt", SqliteType.Text);

        using var insSrc = conn.CreateCommand();
        insSrc.Transaction = tx;
        insSrc.CommandText = "INSERT INTO sources (entry_id, source_id, url, page, size) VALUES ($id, $sid, $url, '', $sz)";
        var sId = insSrc.Parameters.Add("$id", SqliteType.Text);
        var sSid = insSrc.Parameters.Add("$sid", SqliteType.Text);
        var sUrl = insSrc.Parameters.Add("$url", SqliteType.Text);
        var sSz = insSrc.Parameters.Add("$sz", SqliteType.Integer);

        foreach (var r in rows)
        {
            pId.Value = r.Id;
            pB.Value = r.BundleId;
            pBl.Value = r.BundleId.Trim().ToLowerInvariant();
            pT.Value = r.Title;
            pV.Value = r.Version;
            pM.Value = r.MinOs;
            pMn.Value = r.MinOsNum;
            pS.Value = r.Size;
            pSe.Value = r.SizeExact;
            pDm.Value = r.DeviceMask;
            pIc.Value = r.Icon;
            pC.Value = r.Category;
            pSg.Value = r.Subgenre;
            pD.Value = r.Developer;
            insE.ExecuteNonQuery();

            if (!string.IsNullOrEmpty(r.Description))
            {
                dId.Value = r.Id;
                dTxt.Value = r.Description;
                insDesc.ExecuteNonQuery();
            }
            if (!string.IsNullOrEmpty(r.SourceId) || !string.IsNullOrEmpty(r.SourceUrl))
            {
                sId.Value = r.Id;
                sSid.Value = r.SourceId;
                sUrl.Value = r.SourceUrl;
                sSz.Value = r.Size;
                insSrc.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return dbPath;
    }

    internal static List<SeedRow> SampleDataset() =>
    [
        new("e1", "com.alpha.app", "Alpha", "1.0", "5.1", 50100, 10_000_000, 1, 2, "a.png", "Utilities", "Tools", "DevA", "fast utility", "src-1", "https://cdn.example/a1.ipa"),
        new("e2", "com.alpha.app", "Alpha", "2.0", "6.1", 60100, 20_000_000, 1, 6, "", "Utilities", "Productivity", "DevA", "newer alpha", "src-2", "https://cdn.example/a2.ipa"),
        new("e3", "com.alpha.app", "", "0.9", "4.3", 40300, 5_000_000, 1, 2, "a0.png", "Utilities", "", "DevA", "", "src-1", "https://cdn.example/a0.ipa"),
        new("e4", "com.wechat.app", "微信", "5.0", "6.0", 60000, 35_000_000, 1, 2, "wx.png", "Social", "Chat", "Tencent", "即时通讯 tool_100%", "mirror-cn", "https://cn.example/wx.ipa"),
        new("e5", "com.wechat.app", "微信", "6.0", "7.0", 70000, 45_000_000, 1, 6, "wx.png", "Social", "Chat", "Tencent", "朋友圈升级", "mirror-cn", "https://cn.example/wx6.ipa"),
        new("e6", "com.beta.game", "100% Fun_Game", "1.2", "7.1.2", 70102, 80_000_000, 1, 4, "", "Games", "Arcade", "StudioB", "arcade classic", "src-g", "https://games.example/fun.ipa"),
        new("e7", "com.zeta.solo", "支付宝", "9.1", "8.0", 80000, 60_000_000, 1, 2, "zfb.png", "Finance", "", "Ant", "mobile pay", "mirror-ali", "https://ali.example/pay.ipa"),
        new("e8", "com.num.one", "123 Helper", "3.0", "", 0, 0, 1, 0, "", "", "", "SoloDev", "", "", ""),
    ];

    private static List<IndexRow> QueryViaSqliteReference(
        IndexDatabase db,
        IndexQuery query,
        IndexBundleDisplayMode bundleMode,
        out long totalEntries,
        out long totalGroups)
    {
        var merge = bundleMode != IndexBundleDisplayMode.Off;
        var pinyinSort = query.Sort == IndexSort.Title;
        List<IndexRow> rows;
        if (merge)
        {
            rows = db.SearchGroupedWithCancellation(query, 0, 0, includeSourceCount: false, skipSqlOrder: pinyinSort, CancellationToken.None);
            totalGroups = rows.Count;
            totalEntries = rows.Sum(r => r.IsGroup ? r.GroupCount : 1);
            if (pinyinSort && rows.Count > 1)
                rows = IdeviceIndex.MainWindow.SortRowsByPinyinName(rows, query.Descending);
            if (bundleMode == IndexBundleDisplayMode.Adjacent && rows.Count > 0)
                rows = db.ExpandGroupsBatchWithCancellation(query, rows, isCollapsible: false, CancellationToken.None);
        }
        else
        {
            rows = db.SearchWithCancellation(query, 0, 0, includeSourceCount: false, skipSqlOrder: pinyinSort, CancellationToken.None);
            totalEntries = rows.Count;
            totalGroups = rows.Count;
            if (pinyinSort && rows.Count > 1)
                rows = IdeviceIndex.MainWindow.SortRowsByPinyinName(rows, query.Descending);
        }
        return rows;
    }

    private static void AssertRowsEquivalent(IReadOnlyList<IndexRow> expected, IReadOnlyList<IndexRow> actual, string context)
    {
        Assert.True(expected.Count == actual.Count, $"{context}: expected count {expected.Count}, got {actual.Count}");
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.True(
                e.Id == a.Id &&
                e.IsGroup == a.IsGroup &&
                e.IsGroupMember == a.IsGroupMember &&
                e.IsGroupStart == a.IsGroupStart &&
                e.IsGroupEnd == a.IsGroupEnd &&
                e.GroupCount == a.GroupCount &&
                e.GroupKey == a.GroupKey &&
                e.RangeVersionText == a.RangeVersionText &&
                e.RangeMinOsText == a.RangeMinOsText &&
                e.RangeSizeText == a.RangeSizeText,
                $"{context} row[{i}] mismatch: expected ({e.Id}, grp={e.IsGroup}, mem={e.IsGroupMember}, s={e.IsGroupStart}, e={e.IsGroupEnd}, cnt={e.GroupCount}, rv={e.RangeVersionText}, rm={e.RangeMinOsText}, rs={e.RangeSizeText}) vs actual ({a.Id}, grp={a.IsGroup}, mem={a.IsGroupMember}, s={a.IsGroupStart}, e={a.IsGroupEnd}, cnt={a.GroupCount}, rv={a.RangeVersionText}, rm={a.RangeMinOsText}, rs={a.RangeSizeText})");
        }
    }

    [Fact]
    public void Snapshot_EmptyDb_ReturnsZeroRowsCleanly()
    {
        using var ws = new TestWorkspace("snap-empty");
        var dbPath = CreateRichIndexDb(ws, []);
        var db = new IndexDatabase(dbPath);
        foreach (var mode in Enum.GetValues<IndexBundleDisplayMode>())
        {
            var res = db.QueryFullSnapshotWithCancellation(new IndexQuery("", 0, 0, IndexSort.Title, false), mode, CancellationToken.None);
            Assert.Empty(res.Rows);
            Assert.Equal(0, res.TotalEntries);
            Assert.Equal(0, res.TotalGroups);
        }
    }

    [Fact]
    public void Snapshot_AllSortsAndBundleModes_MatchSqliteAndPinyinReference()
    {
        using var ws = new TestWorkspace("snap-sorts-modes");
        var dbPath = CreateRichIndexDb(ws, SampleDataset());
        var db = new IndexDatabase(dbPath);

        foreach (var bundleMode in Enum.GetValues<IndexBundleDisplayMode>())
        {
            foreach (var sort in Enum.GetValues<IndexSort>())
            {
                foreach (var desc in new[] { false, true })
                {
                    var query = new IndexQuery("", 0, 0, sort, desc);
                    var expected = QueryViaSqliteReference(db, query, bundleMode, out var expEntries, out var expGroups);
                    var actualRes = db.QueryFullSnapshotWithCancellation(query, bundleMode, CancellationToken.None);

                    Assert.Equal(expEntries, actualRes.TotalEntries);
                    Assert.Equal(expGroups, actualRes.TotalGroups);
                    AssertRowsEquivalent(expected, actualRes.Rows, $"mode={bundleMode} sort={sort} desc={desc}");

                    var expCounts = new int[AlphabetBuckets.BucketCount];
                    var expFirst = new int[AlphabetBuckets.BucketCount];
                    AlphabetBuckets.BuildIndex(actualRes.Rows, static r => r.BaseTitle, null, expCounts, expFirst);
                    Assert.Equal(expCounts, actualRes.BucketCounts);
                    Assert.Equal(expFirst, actualRes.BucketFirstIndices);
                }
            }
        }
    }

    [Fact]
    public void Snapshot_TextScopesModesMinOsAndAdvancedFilter_MatchSqliteReference()
    {
        using var ws = new TestWorkspace("snap-filters");
        var dbPath = CreateRichIndexDb(ws, SampleDataset());
        var db = new IndexDatabase(dbPath);

        var descScope = IndexSearchScope.CreateEmpty();
        descScope.IsDescription = true;
        var srcScope = IndexSearchScope.CreateEmpty();
        srcScope.IsSource = true;
        var verScope = IndexSearchScope.CreateEmpty();
        verScope.IsVersion = true;
        var catScope = IndexSearchScope.CreateEmpty();
        catScope.IsCategory = true;

        var advOrFilter = new IndexAdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new IndexAdvancedFilterGroup
                {
                    Join = IndexFilterJoin.Or,
                    Conditions =
                    {
                        new IndexAdvancedFilterCondition { Column = IndexFilterColumn.Description, TextMode = IndexTextFilterMode.Contains, Text = "tool_100%" },
                        new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Min = "70", Max = "90" },
                    }
                },
                new IndexAdvancedFilterGroup
                {
                    Join = IndexFilterJoin.And,
                    Conditions =
                    {
                        new IndexAdvancedFilterCondition { Column = IndexFilterColumn.MinOs, Min = "6.0", Max = "8.0" },
                    }
                }
            }
        };

        var advDevAndVer = new IndexAdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new IndexAdvancedFilterGroup
                {
                    Join = IndexFilterJoin.And,
                    Conditions =
                    {
                        new IndexAdvancedFilterCondition { Column = IndexFilterColumn.DeviceFamily, Selected = { "iPhone", "iPad" } },
                        new IndexAdvancedFilterCondition { Column = IndexFilterColumn.Source, TextMode = IndexTextFilterMode.Contains, Text = "cn.example" },
                    }
                }
            }
        };

        IndexQuery[] queries =
        [
            new("a", 0, 0, IndexSort.Title, false),
            new("微", 0, 0, IndexSort.Title, false),
            new("100%", 0, 0, IndexSort.Title, false),
            new("Fun_Game", 0, 0, IndexSort.Title, false, MatchMode: IndexSearchMatchMode.Exact),
            new("com.alpha", 0, 0, IndexSort.Size, true, MatchMode: IndexSearchMatchMode.Prefix),
            new("5.0", 0, 0, IndexSort.Version, false, SearchScope: verScope, MatchMode: IndexSearchMatchMode.Exact),
            new("Productivity", 0, 0, IndexSort.Category, false, SearchScope: catScope),
            new("tool_100%", 0, 0, IndexSort.Title, false, SearchScope: descScope),
            new("mirror-ali", 0, 0, IndexSort.Title, false, SearchScope: srcScope),
            new("", 4, 0, IndexSort.Title, false),
            new("", 0, 60100, IndexSort.MinOs, false, MinOsOp: MinOsOperator.LessOrEqual),
            new("", 0, 60100, IndexSort.MinOs, false, MinOsOp: MinOsOperator.Less),
            new("", 0, 60100, IndexSort.MinOs, false, MinOsOp: MinOsOperator.Equal),
            new("", 0, 60100, IndexSort.MinOs, false, MinOsOp: MinOsOperator.GreaterOrEqual),
            new("", 0, 60100, IndexSort.MinOs, false, MinOsOp: MinOsOperator.Greater),
            new("", 0, 0, IndexSort.Size, true, AdvancedFilter: advOrFilter),
            new("", 0, 0, IndexSort.Title, false, AdvancedFilter: advDevAndVer),
        ];

        foreach (var query in queries)
        {
            foreach (var bundleMode in new[] { IndexBundleDisplayMode.Adjacent, IndexBundleDisplayMode.Collapsed, IndexBundleDisplayMode.Off })
            {
                var expected = QueryViaSqliteReference(db, query, bundleMode, out var expEntries, out var expGroups);
                var actualRes = db.QueryFullSnapshotWithCancellation(query, bundleMode, CancellationToken.None);

                Assert.Equal(expEntries, actualRes.TotalEntries);
                Assert.Equal(expGroups, actualRes.TotalGroups);
                AssertRowsEquivalent(expected, actualRes.Rows, $"q='{query.Text}' mode={bundleMode} op={query.MinOsOp}");
            }
        }
    }

    [Fact]
    public void Snapshot_GetGroupMembers_MatchesSqliteOrder()
    {
        using var ws = new TestWorkspace("snap-group-members");
        var dbPath = CreateRichIndexDb(ws, SampleDataset());
        var db = new IndexDatabase(dbPath);
        var query = new IndexQuery("", 0, 0, IndexSort.Size, true);

        // Warm snapshot via QueryFullSnapshotWithCancellation
        var collapsed = db.QueryFullSnapshotWithCancellation(query, IndexBundleDisplayMode.Collapsed, CancellationToken.None);
        Assert.Contains(collapsed.Rows, r => r.IsGroup && r.GroupKey == "com.alpha.app");

        var membersFromSnap = db.GetGroupMembers(query, "com.alpha.app");
        var freshDb = new IndexDatabase(dbPath);
        var membersFromSqlite = freshDb.GetGroupMembers(query, "com.alpha.app");

        Assert.Equal(3, membersFromSnap.Count);
        AssertRowsEquivalent(membersFromSqlite, membersFromSnap, "GetGroupMembers");
    }

    [Fact]
    public void ExpandGroupsBatch_MoreThan400Groups_UsesChunkedQueryWithoutDroppingGroups()
    {
        using var ws = new TestWorkspace("chunked-expand-450");
        var rows = new List<SeedRow>(900);
        for (var g = 0; g < 450; g++)
        {
            var bid = $"com.chunk.app{g:D3}";
            rows.Add(new($"id-{g}-a", bid, $"App {g:D3}", "1.0", "6.0", 60000, 1000 + g, 1, 2, "", "Games", "", "Dev", "", "", ""));
            rows.Add(new($"id-{g}-b", bid, $"App {g:D3}", "2.0", "7.0", 70000, 2000 + g, 1, 2, "", "Games", "", "Dev", "", "", ""));
        }
        var dbPath = CreateRichIndexDb(ws, rows);
        var db = new IndexDatabase(dbPath);
        var query = new IndexQuery("", 0, 0, IndexSort.Title, false);

        var headers = db.SearchGroupedWithCancellation(query, 450, 0, includeSourceCount: false, skipSqlOrder: false, CancellationToken.None);
        Assert.Equal(450, headers.Count);

        var expanded = db.ExpandGroupsBatchWithCancellation(query, headers, isCollapsible: false, CancellationToken.None);
        Assert.Equal(900, expanded.Count);
        Assert.All(expanded, r => Assert.True(r.IsGroupMember));
    }

    [Fact]
    public void IndexDatabase_QueryFullSnapshot_InvalidatesWhenWalSidecarChangesWithoutCheckpoint()
    {
        using var ws = new TestWorkspace("index-wal-stamp");
        var dbPath = CreateRichIndexDb(ws, [
            new SeedRow("id-1", "com.wal.one", "WalOne", "1.0", "6.0", 60000, 1024, 1, 2, "", "Games", "", "Dev", "Desc", "src1", "https://example.invalid/1.ipa")
        ]);

        try
        {
            using var writer = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            writer.Open();
            using (var setup = writer.CreateCommand())
            {
                setup.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE);";
                setup.ExecuteNonQuery();
            }

            var mainBefore = new FileInfo(dbPath);
            var mainLenBefore = mainBefore.Length;
            var mainTicksBefore = mainBefore.LastWriteTimeUtc.Ticks;

            var db = new IndexDatabase(dbPath);
            var q = new IndexQuery("", 0, int.MaxValue, IndexSort.Title, false);
            var first = db.QueryFullSnapshotWithCancellation(q, IndexBundleDisplayMode.Off, TestContext.Current.CancellationToken);
            Assert.Equal(1, first.TotalEntries);

            using (var ins = writer.CreateCommand())
            {
                ins.CommandText = """
                    INSERT INTO entries VALUES ('id-2','com.wal.two','com.wal.two','WalTwo','2.0','6.0',60000,1,2048,1,2,'public','','Games','','Dev');
                    """;
                ins.ExecuteNonQuery();
            }

            var walInfo = new FileInfo(dbPath + "-wal");
            Assert.True(walInfo.Exists && walInfo.Length > 0);
            var mainAfter = new FileInfo(dbPath);
            Assert.Equal(mainLenBefore, mainAfter.Length);
            Assert.Equal(mainTicksBefore, mainAfter.LastWriteTimeUtc.Ticks);

            var second = db.QueryFullSnapshotWithCancellation(q, IndexBundleDisplayMode.Off, TestContext.Current.CancellationToken);
            Assert.Equal(2, second.TotalEntries);
            Assert.Contains(second.Rows, r => r.Id == "id-2");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class IndexMemorySnapshotUiTests
{
    [Fact]
    public void MainWindow_SearchDebounceIs60ms_AndImeCompositionSkipsIntermediateReload()
    {
        Assert.Equal(60, IdeviceIndex.MainWindow.SearchDebounceMs);

        using var ws = new TestWorkspace("index-ime-debounce");
        var dbPath = IndexMemorySnapshotTests.CreateRichIndexDb(ws, IndexMemorySnapshotTests.SampleDataset());
        var prevData = Environment.GetEnvironmentVariable("IDEVICEINDEX_DATA");
        Environment.SetEnvironmentVariable("IDEVICEINDEX_DATA", ws.Root);

        try
        {
            using var _ = IndexStrings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
            Exception? staException = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var win = new IdeviceIndex.MainWindow(dbPath)
                    {
                        Left = -32000,
                        Top = -32000,
                        Width = 800,
                        Height = 600,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var reloadCount = 0;
                    win.ReloadMeasuredForTests = sample =>
                    {
                        if (string.Equals(sample.Trigger, "search", StringComparison.Ordinal))
                            Interlocked.Increment(ref reloadCount);
                    };

                    try
                    {
                        win.Show();
                        PumpUntil(() => win.RowsForTests.Count > 0, TimeSpan.FromSeconds(5));

                        // Simulate active IME composition: intermediate pinyin keystrokes should NOT trigger search reload.
                        var dev = InputManager.Current.PrimaryKeyboardDevice;
                        var comp = new TextComposition(InputManager.Current, win.SearchBox, "wei");
                        win.SearchBox.RaiseEvent(new TextCompositionEventArgs(dev, comp)
                        {
                            RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent,
                        });
                        win.SearchBox.Text = "w";
                        win.SearchBox.Text = "wei";

                        PumpFor(TimeSpan.FromMilliseconds(140));
                        Assert.Equal(0, Volatile.Read(ref reloadCount));

                        // Commit finalized Chinese character via PreviewTextInput -> fires search once after ~60ms debounce.
                        var committed = new TextComposition(InputManager.Current, win.SearchBox, "微");
                        win.SearchBox.Text = "微";
                        win.SearchBox.RaiseEvent(new TextCompositionEventArgs(dev, committed)
                        {
                            RoutedEvent = TextCompositionManager.PreviewTextInputEvent,
                        });

                        PumpUntil(() => Volatile.Read(ref reloadCount) >= 1, TimeSpan.FromSeconds(3));
                        Assert.Equal(1, Volatile.Read(ref reloadCount));
                        Assert.Equal(2, win.RowsForTests.Count);
                    }
                    finally
                    {
                        win.Close();
                        PumpFor(TimeSpan.FromMilliseconds(50));
                    }
                }
                catch (Exception ex)
                {
                    staException = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (staException is not null) throw staException;
        }
        finally
        {
            Environment.SetEnvironmentVariable("IDEVICEINDEX_DATA", prevData);
        }
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
        Assert.True(condition(), $"Timed out waiting for condition within {timeout}.");
    }

    private static void PumpFor(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }
}
