using System.IO;
using System.Text;
using System.Windows.Threading;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;
using GuiSettingsStore = IdeviceGui.Services.Data.SettingsStore;
using GuiUiLanguage = IdeviceGui.Services.UiLanguage;

namespace IdeviceGui.Tests;

public sealed class H3BatchTests
{
    [Fact]
    public void Hd16_CyFileLog_WritesUtf8NoBom_AndRotatesWithoutPerLineLength()
    {
        using var ws = new TestWorkspace("h3-hd16-filelog");
        var logPath = Path.Combine(ws.Root, "cydownload.log");
        var payload = new string('A', 2000);

        using (var log = new CyDownloadRefresh.Infrastructure.FileLog(logPath, maxBytes: 64 * 1024))
        {
            for (var i = 0; i < 45; i++)
                log.Info($"line-{i:D2}-{payload}");
        }

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".1"));

        var head = File.ReadAllBytes(logPath);
        Assert.False(head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF);
        var backupHead = File.ReadAllBytes(logPath + ".1");
        Assert.False(backupHead.Length >= 3 && backupHead[0] == 0xEF && backupHead[1] == 0xBB && backupHead[2] == 0xBF);
        Assert.Contains("line-44-", Encoding.UTF8.GetString(head));
    }

    [Fact]
    public void Hd18_PeekStartupSettingsExtended_ReadsAndCachesSuppressLowIntegrityWarning()
    {
        using var ws = new TestWorkspace("h3-hd18-suppress");
        var dbPath = Path.Combine(ws.Root, "library.db");
        var cachePath = Path.Combine(ws.Root, "startup-prefs.ini");
        using (var db = AppDatabase.Open(dbPath))
        {
            GuiSettingsStore.SetString(db, GuiUiLanguage.SettingKey, GuiUiLanguage.English);
            GuiSettingsStore.SetString(db, SettingsDraft.SuppressLowIntegrityWarningKey, "true");
        }

        var first = GuiUiLanguage.PeekStartupSettingsExtended(dbPath);
        Assert.Equal(GuiUiLanguage.English, first.Language);
        Assert.True(first.SuppressLowIntegrityWarning);
        Assert.True(File.Exists(cachePath));
        Assert.Contains(SettingsDraft.SuppressLowIntegrityWarningKey + "=1", File.ReadAllText(cachePath));

        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddSeconds(2));
        var second = GuiUiLanguage.PeekStartupSettingsExtended(dbPath);
        Assert.True(second.SuppressLowIntegrityWarning);

        // 旧签名仍保持兼容
        var compat = GuiUiLanguage.PeekStartupSettings(dbPath);
        Assert.Equal(GuiUiLanguage.English, compat.Language);
    }

    [Fact]
    public void Hd19_SqlitePrimitives_DefaultBusyTimeout_IsSharedByDeviceProfileDatabase()
    {
        Assert.Equal(15_000, SqlitePrimitives.DefaultBusyTimeoutMs);
        Assert.Equal(TimeSpan.FromSeconds(30), DeviceToolTimeouts.IconHelperNoOutputTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), DeviceToolTimeouts.IconHelperTotalTimeout);
        Assert.Equal(TimeSpan.FromSeconds(35), DeviceToolTimeouts.IconHelperHardTimeout);

        using var ws = new TestWorkspace("h3-hd19-db");
        var dbPath = Path.Combine(ws.Root, "devices.db");
        using var db = DeviceProfileDatabase.Open(dbPath);
        Assert.Equal(5000, db.WriteWaitMs);

        var key = DeviceProfileKey.Create("u1", "123", "iPhone7,2", "SN1", "10.3.3");
        Assert.True(db.Upsert(key, "1", 16_000_000_000));
        Assert.Equal("1", db.TryGet(key)?.EnclosureColor);
    }

    [Fact]
    public async Task H1gP201_ProbeAfc2Async_ChecksExitCodeAndUsesAfcProtocolParser()
    {
        using var ws = new TestWorkspace("h3-h1gp201");
        var exe = Path.Combine(ws.Root, "AfcHelper.exe");
        File.WriteAllText(exe, "");

        var nonZeroRunner = new ProcessDeviceToolRunner(
            ws.Root,
            (_, _) => Task.FromResult(new ProcessRunResult
            {
                StopReason = ProcessStopReason.Exited,
                ExitCode = 2,
                Elapsed = TimeSpan.Zero,
                StdOutLines = ["afc2=1", "channel=afc2-usb"],
                StdErrLines = [],
            }));
        var nonZero = await nonZeroRunner.ProbeAfc2Async("UDID", TestContext.Current.CancellationToken);
        Assert.False(nonZero.Available);
        Assert.Equal("none", nonZero.Channel);

        var notStartedRunner = new ProcessDeviceToolRunner(
            ws.Root,
            (_, _) => Task.FromResult(new ProcessRunResult
            {
                StopReason = ProcessStopReason.StartError,
                ExitCode = -1,
                Elapsed = TimeSpan.Zero,
                StartError = "boom",
                StdOutLines = ["afc2=1", "channel=afc2-usb"],
                StdErrLines = [],
            }));
        var notStarted = await notStartedRunner.ProbeAfc2Async("UDID", TestContext.Current.CancellationToken);
        Assert.False(notStarted.Available);
        Assert.Contains("boom", notStarted.RawOutput);

        var okRunner = new ProcessDeviceToolRunner(
            ws.Root,
            (_, _) => Task.FromResult(new ProcessRunResult
            {
                StopReason = ProcessStopReason.Exited,
                ExitCode = 0,
                Elapsed = TimeSpan.Zero,
                StdOutLines = ["  AFC2 = 1 ", " Channel = afc2-usb  "],
                StdErrLines = [],
            }));
        var ok = await okRunner.ProbeAfc2Async("UDID", TestContext.Current.CancellationToken);
        Assert.True(ok.Available);
        Assert.Equal("afc2-usb", ok.Channel);
    }

    [Fact]
    public void H1gP202_IdeviceInfoParser_SharedStrictPrefixBetweenCliRunnerAndDeviceToolRunner()
    {
        string[] sample =
        [
            "NANDInfo: ProductType: fake",
            "DeviceName:NoSpace",
            "DeviceNameAlias: Wrong",
            "DeviceName:   My: iPhone  ",
            "ProductType: iPhone6,2",
        ];

        var expected = IdeviceInfoParser.FindValue(sample, "DeviceName");
        Assert.Equal("My: iPhone", expected);
        Assert.Equal(expected, CliRunner.FindValue(sample, "DeviceName"));
        Assert.Equal(expected, ProcessDeviceToolRunner.FindInfoValue(sample, "DeviceName"));
        Assert.Equal(string.Empty, IdeviceInfoParser.FindValue(sample, "Missing"));
        Assert.Equal(string.Empty, CliRunner.FindValue(["DeviceName:NoSpace"], "DeviceName"));
    }

    [Fact]
    public void H1gP301_CliRunnerThrowIfCanceled_ThrowsEvenWhenCallerTokenNotCanceled()
    {
        var canceledResult = new ProcessRunResult
        {
            StopReason = ProcessStopReason.Canceled,
            ExitCode = -1,
            Elapsed = TimeSpan.Zero,
            TimeoutDetail = "canceled-by-runner",
            StdOutLines = [],
            StdErrLines = [],
        };

        var ex = Assert.Throws<OperationCanceledException>(
            () => CliRunner.ThrowIfCanceled(canceledResult, CancellationToken.None));
        Assert.Contains("canceled-by-runner", ex.Message);

        var exitedResult = new ProcessRunResult
        {
            StopReason = ProcessStopReason.Exited,
            ExitCode = 0,
            Elapsed = TimeSpan.Zero,
            StdOutLines = [],
            StdErrLines = [],
        };
        CliRunner.ThrowIfCanceled(exitedResult, CancellationToken.None);
    }

    [Fact]
    public void P1GuiP202_VirtualLibraryList_ProgressiveSplitMetrics_CompletesWithoutException()
    {
        RunOnStaDispatcher(async () =>
        {
            var list = new VirtualLibraryList();
            var initial = Enumerable.Range(0, 5)
                .Select(i => MakeRow(i))
                .ToList();
            list.ReplaceAll(initial);

            var next = Enumerable.Range(0, 50)
                .Select(i => MakeRow(i + 100))
                .ToList();

            var ok = await list.ReplaceProgressivelyAsync(next, null, TestContext.Current.CancellationToken);
            Assert.True(ok);
            Assert.Equal(50, list.Count);
            Assert.Equal("App 100", list[0].NameText);
            Assert.Equal("App 149", list[49].NameText);
        });
    }

    private static void RunOnStaDispatcher(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            async Task RunAsync()
            {
                try { await body(); }
                catch (Exception ex) { failure = ex; }
                finally { frame.Continue = false; }
            }
            dispatcher.BeginInvoke(new Action(() => _ = RunAsync()));
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static LibraryRow MakeRow(int id) => new()
    {
        Id = id,
        FilePath = $@"C:\fake\app-{id}.ipa",
        FileName = $"app-{id}.ipa",
        Name = $"App {id}",
    };
}
