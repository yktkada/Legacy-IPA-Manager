using System.IO;
using System.Windows;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.Views;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
public sealed class PerfAndSafetyFixes20261229Tests
{
    [Fact]
    public void AtomicFileWriter_FlushToDiskFalse_WritesTargetAndCleansStaging()
    {
        using var ws = new TestWorkspace("flush-opt");
        var target = Path.Combine(ws.Root, "data.bin");
        var staging = target + ".part";
        var ok = AtomicFileWriter.WriteWithStaging(
            target,
            staging,
            stream =>
            {
                stream.Write("hello-flush"u8);
                return true;
            },
            flushToDisk: false);

        Assert.True(ok);
        Assert.False(File.Exists(staging));
        Assert.Equal("hello-flush", File.ReadAllText(target));
    }

    [Fact]
    public void SettingsDraft_BackupFlushToDisk_DefaultsTrue_AndSecurityResetRestoresTrue()
    {
        var draft = new SettingsDraft();
        Assert.True(draft.BackupFlushToDisk);
        draft.BackupFlushToDisk = false;
        Assert.False(draft.Clone().BackupFlushToDisk);
        draft.ResetGroup(SettingsGroup.Security);
        Assert.True(draft.BackupFlushToDisk);
    }

    [Fact]
    public void AfcBackupContracts_IncludesFlushToDiskFlag()
    {
        Assert.Equal("--flush-to-disk", AfcBackupContracts.FlagFlushToDisk);
    }

    [Fact]
    public void Afc2UicacheOptions_DefaultCommand_PreservesStderr()
    {
        var opts = new CyDownloadRefresh.Core.Ssh.Afc2UicacheOptions("00000000-0000000000000000");
        Assert.DoesNotContain("2>/dev/null", opts.Command);
        Assert.Contains("uicache", opts.Command);
    }

    [Fact]
    public async Task ProcessRunner_RunAsync_StartsProcessOffCallingSyncContext()
    {
        var prevCtx = SynchronizationContext.Current;
        var ctx = new TrackingSyncContext();
        Task<ProcessRunResult> task;
        SynchronizationContext.SetSynchronizationContext(ctx);
        try
        {
            var opts = new ProcessRunOptions
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = new[] { "/c", "echo", "off-ui" },
                TotalTimeout = TimeSpan.FromSeconds(15),
                IdleTimeout = TimeSpan.FromSeconds(15),
                ExcludeFromKillAll = true,
            };
            task = IdeviceShared.ProcessRunner.RunAsync(opts, TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }

        var res = await task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Equal(ProcessStopReason.Exited, res.StopReason);
        Assert.Equal(0, res.ExitCode);
        Assert.Contains(res.StdOutLines, l => l.Contains("off-ui", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Ui")]
    public void SettingsWindow_ScrollPreviewBoxesMarkDirty_AndLostFocusKeepsFieldItemsSource()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var owner = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
                var vm = (MainViewModel)owner.DataContext;
                var win = new SettingsWindow(vm, owner);
                try
                {
                    var thresholdBox = (System.Windows.Controls.TextBox)win.FindName("ScrollPreviewThresholdBox");
                    var intervalBox = (System.Windows.Controls.TextBox)win.FindName("ScrollPreviewIntervalBox");
                    var applyBtn = (System.Windows.Controls.Button)win.FindName("ApplyButton");
                    var fieldsList = (System.Windows.Controls.ListBox)win.FindName("FieldsList");
                    var backupFlushCheck = (System.Windows.Controls.CheckBox)win.FindName("BackupFlushToDiskCheck");

                    Assert.NotNull(backupFlushCheck);
                    Assert.True(backupFlushCheck.IsChecked);

                    var initialSource = fieldsList.ItemsSource;
                    Assert.False(applyBtn.IsEnabled);

                    thresholdBox.Text = "60";
                    Assert.True(applyBtn.IsEnabled);

                    intervalBox.Text = "120";
                    thresholdBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                    Assert.Same(initialSource, fieldsList.ItemsSource);
                }
                finally
                {
                    win.Close();
                    owner.Close();
                    vm.DetachAppEvents();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private sealed class TrackingSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => ThreadPool.QueueUserWorkItem(_ => d(state));
    }
}
