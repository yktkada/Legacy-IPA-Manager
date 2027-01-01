using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class CoreP3RegressionTests(ITestOutputHelper output)
{
    private static void SetField<T>(object target, string name, T value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, name);
        field.SetValue(target, value);
    }

    private static T GetField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, name);
        return (T)field.GetValue(target)!;
    }

    [Fact]
    public void P3_01_AppDatabase_EnterWrite_WrapsDisposedWriteGateAsAppDatabase()
    {
        using var ws = new TestWorkspace("p3-01-appdb-enterwrite");
        var db = AppDatabase.Open(ws.Full("library.db"));
        var writeGate = GetField<SemaphoreSlim>(db, "_writeGate");

        // 模拟 Dispose 与 EnterWrite 竞态：_writeGate 已释放且 _disposed 已置 1
        writeGate.Dispose();
        SetField(db, "_disposed", 1);

        // 直接调内部 EnterWrite，验证与 Read<T> 对称抛出 ObjectDisposedException 且 ObjectName 与 ThrowIf(IsDisposed, this) 一致
        var enterWrite = typeof(AppDatabase).GetMethod("EnterWrite", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(AppDatabase), "EnterWrite");
        var tie = Assert.Throws<TargetInvocationException>(() => enterWrite.Invoke(db, [100]));
        var ode = Assert.IsType<ObjectDisposedException>(tie.InnerException);
        Assert.Equal(typeof(AppDatabase).FullName, ode.ObjectName);
    }

    [Fact]
    public void P3_02_IconBlobStore_ExecuteWrite_CorruptWithHeldReadGate_DoesNotDeleteOrRetry()
    {
        using var ws = new TestWorkspace("p3-02-iconstore-corrupt");
        var store = IconBlobStore.ForDirectory(ws.Root);
        try
        {
            var dbPath = store.DatabasePath;

            // 先初始化 schema，再覆盖主库头制造 SQLITE_NOTADB
            var putResult = store.PutIfAbsent("seed", [1, 2, 3, 4], DateTime.UtcNow);
            Assert.True(putResult);

            // 释放已有连接并写入损坏头
            var writer = GetField<SqliteConnection?>(store, "_writer");
            writer?.Dispose();
            SetField<SqliteConnection?>(store, "_writer", null);
            SetField(store, "_schemaReady", false);
            var reader = GetField<SqliteConnection?>(store, "_reader");
            reader?.Dispose();
            SetField<SqliteConnection?>(store, "_reader", null);
            SqliteConnection.ClearAllPools();

            var corruptBytes = Encoding.ASCII.GetBytes("NOT A SQLITE DATABASE HEADER !!!!!!!!!!!!!!!!!");
            File.WriteAllBytes(dbPath, corruptBytes);

            // 模拟另一读线程持续占用 _readGate，使 ResetWaitTimeout 超时
            var readGate = GetField<SemaphoreSlim>(store, "_readGate");
            readGate.Wait(TestContext.Current.CancellationToken);
            try
            {
                var ex = Assert.Throws<SqliteException>(() => store.PutIfAbsent("k", [5, 6, 7], DateTime.UtcNow));
                Assert.True(ex.SqliteErrorCode is 11 or 26, $"Unexpected SqliteErrorCode={ex.SqliteErrorCode}");
                // 读锁未释放时不得删掉损坏文件或重建空库
                Assert.True(File.Exists(dbPath));
                Assert.Equal(corruptBytes, File.ReadAllBytes(dbPath));
                Assert.Null(GetField<SqliteConnection?>(store, "_writer"));
                Assert.False(GetField<bool>(store, "_schemaReady"));
            }
            finally
            {
                readGate.Release();
            }
        }
        finally
        {
            IconBlobStore.CloseDirectory(ws.Root);
        }
    }

    [Fact]
    public void P3_03_Plist_ReadXmlValue_UnknownElementWithChildren_MatchesXElementValue()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>NestedUnknown</key>
                <custom>alpha<inner>beta<!-- ignored -->gamma</inner>delta</custom>
                <key>EmptyUnknown</key>
                <custom-empty/>
                <key>After</key>
                <string>ok</string>
            </dict>
            </plist>
            """;

        var parsed = Plist.Parse(Encoding.UTF8.GetBytes(xml)) as Dictionary<string, object?>;
        Assert.NotNull(parsed);
        Assert.Equal("alphabetagammadelta", parsed["NestedUnknown"]);
        Assert.Equal("", parsed["EmptyUnknown"]);
        Assert.Equal("ok", parsed["After"]);
    }

    [Fact]
    public void P3_04_AdvancedFilter_SelectedLookupCache_DetectsInPlaceSameLengthReplacement()
    {
        var originCond = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.Origin,
            Enabled = true,
            Selected = ["AppStore"],
        };

        Assert.Contains("AppStore", originCond.GetOriginSet());
        originCond.Selected[0] = "Cydia";
        var updatedOrigin = originCond.GetOriginSet();
        Assert.DoesNotContain("AppStore", updatedOrigin);
        Assert.Contains("Cydia", updatedOrigin);

        var archCond = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.Arch,
            Enabled = true,
            Selected = ["armv7"],
        };
        Assert.True(archCond.MatchArchCached("armv7"));
        archCond.Selected.Clear();
        archCond.Selected.Add("arm64");
        Assert.False(archCond.MatchArchCached("armv7"));
        Assert.True(archCond.MatchArchCached("arm64"));

        var stateCond = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.State,
            Enabled = true,
            Selected = ["Ok"],
        };
        Assert.True(stateCond.MatchStateCached("Ok"));
        stateCond.Selected[0] = "Failed";
        Assert.False(stateCond.MatchStateCached("Ok"));
        Assert.True(stateCond.MatchStateCached("Failed"));
    }

    [Fact]
    public void P3_05_DeviceCompat_Parse_UsesInvariantCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            custom.NumberFormat.NegativeSign = "N";
            CultureInfo.CurrentCulture = custom;

            Span<int> buf = stackalloc int[16];
            Assert.Equal(1, DeviceCompat.TryParseSpan("v10.3.4".AsSpan(), buf, out var count));
            Assert.Equal(3, count);
            Assert.Equal(10, buf[0]);
            Assert.Equal(3, buf[1]);
            Assert.Equal(4, buf[2]);

            // >16 段走慢路径
            const string longVer = "1.2.3.4.5.6.7.8.9.10.11.12.13.14.15.16.17.18";
            Assert.True(DeviceCompat.TryParse(longVer, out var parts));
            Assert.Equal(18, parts.Length);
            Assert.Equal(18, parts[17]);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task P3_07_MainViewModel_FlushSettingsAsync_UnderRecoveryBarrier_FaultsSoDirtyIsNotCleared()
    {
        using var ws = new TestWorkspace("p3-07-flush-barrier");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            SetField(vm, "_dbRecoveryBarrier", true);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.FlushSettingsAsync());
            Assert.Contains("恢复", ex.Message);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void P3_08_LibraryView_ToggleGroupFast_ReportsWhetherFastPathWasUsed()
    {
        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed };
        var rows = new List<PackageRow>
        {
            new() { Id = 1, BundleId = "com.test", DisplayName = "Test", Version = "1.0", FilePath = @"C:\a1.ipa", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 2, BundleId = "com.test", DisplayName = "Test", Version = "2.0", FilePath = @"C:\a2.ipa", ParseState = ParseStates.Ok, ExistsFlag = true },
        };
        view.ReplaceAll(rows);
        _ = view.Build();

        // 正常快路径
        _ = view.ToggleGroupFast("com.test");
        Assert.True(view.LastToggleUsedFastPath);

        // 未知组 → 退回全量 Build()
        _ = view.ToggleGroupFast("com.missing.group");
        Assert.False(view.LastToggleUsedFastPath);

        // 非折叠模式 → 不走快路径
        view.BundleMode = LibraryBundleDisplayMode.Off;
        _ = view.ToggleGroupFast("com.test");
        Assert.False(view.LastToggleUsedFastPath);
    }

    [Fact]
    public void P3_11_MainViewModel_LibrarySortSeq_AdvancesWithSortAndSkipsWhileAsyncBuildInFlight()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            Assert.Equal(0, vm.LibrarySortRequestSeq);
            Assert.Equal(0, vm.LastAppliedLibrarySortSeq);

            // 同步路径：SetLibrarySort 立即推进并完成
            vm.SetLibrarySort(LibrarySortField.Name, descending: false);
            Assert.Equal(1, vm.LibrarySortRequestSeq);
            Assert.Equal(1, vm.LastAppliedLibrarySortSeq);

            // 同步路径：SetLibrarySort 会取消在途异步重建并立即以最新 sortSeq 完成
            using var fakeCts = new CancellationTokenSource();
            SetField<CancellationTokenSource?>(vm, "_libraryBuildCts", fakeCts);
            vm.SetLibrarySort(LibrarySortField.AppSize, descending: true);
            Assert.True(fakeCts.IsCancellationRequested);
            Assert.Equal(2, vm.LibrarySortRequestSeq);
            Assert.Equal(2, vm.LastAppliedLibrarySortSeq);

            // 若目标排序请求序号尚未应用（模拟大库异步排序在途），LastAppliedLibrarySortSeq 保持落后
            var expectedPendingSeq = vm.LibrarySortRequestSeq + 1;
            SetField(vm, "_librarySortRequestSeq", expectedPendingSeq);
            Assert.True(vm.LastAppliedLibrarySortSeq < expectedPendingSeq);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void B5_DeviceInit_WithBeginUpdateBeforeQueueVm_EmitsZeroPropertyChangesAndKeepsAllFields()
    {
        var queue = new IdeviceGui.Services.QueueService(
            new FakeCliRunner(),
            new FakeAfcHelper(),
            new IdeviceGui.Services.ReadbackService(new FakeCliRunner()),
            new Progress<IdeviceGui.Services.QueueEvent>(),
            new Progress<IdeviceGui.Services.LogLine>());

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 3; i++)
        {
            var device = new DeviceInfo { Udid = $"udid-{i}", Online = true };
            device.BeginUpdate();
            try
            {
                device.Name = $"iPhone Test {i}";
                device.Product = "iPhone4,1";
                device.Version = "7.1.1";
                device.CpuArch = "armv7";
                device.Build = "11D201";
                device.Color = "white";
                device.Ecid = "3316085039912";
                device.Serial = $"SERIAL{i}";
                device.ModelNumber = "MD235";
                device.HardwareModel = "N94AP";
                device.SetCachedTotalBytes(16L * 1024 * 1024 * 1024);
            }
            finally
            {
                device.EndUpdate();
            }

            var vmEvents = 0;
            var queueVm = new DeviceQueueViewModel(queue, device);
            queueVm.PropertyChanged += (_, _) => vmEvents++;

            Assert.Equal(0, vmEvents);
            Assert.Equal($"iPhone Test {i} (iOS 7.1.1)", queueVm.Header);
            Assert.Contains("16GB", queueVm.TabHeader);
            Assert.Equal("MD235", queueVm.Device.ModelNumber);
            Assert.Equal("N94AP", queueVm.Device.HardwareModel);
            Assert.Equal("3316085039912", queueVm.Device.Ecid);
        }
        sw.Stop();
        output.WriteLine($"B5 pre-populated 3x DeviceInfo+DeviceQueueViewModel elapsed: {sw.Elapsed.TotalMilliseconds:F3} ms");
    }
}
