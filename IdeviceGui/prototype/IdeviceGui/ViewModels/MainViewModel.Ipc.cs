using System.Threading;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using System.IO;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Ipc;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;

namespace IdeviceGui.ViewModels;

internal sealed partial class MainViewModel
{
    private int _inFlightIpcCount;

    /// <summary>关窗时 IPC 导入请求没在宽限内收尾：跳过库与文件日志释放。</summary>
    private bool _ipcShutdownIncomplete;

    // ── IPC 命名管道适配（I3，docs/12 §3.3） ──────────────────────────────────

    PipeHelloInfo IImportPipeHandler.GetHelloInfo() => GetIpcHelloSnapshot();

    Task<PipeRefreshInfo> IImportPipeHandler.RefreshAsync(CancellationToken ct) => RefreshFromIpcAsync(ct);

    Task<ImportFileResult> IImportPipeHandler.ImportFileAsync(string path, CancellationToken ct) =>
        ImportFileFromIpcAsync(path, ct);

    internal PipeHelloInfo GetIpcHelloSnapshot()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.1";
        IReadOnlyList<string> roots = _db is null || IsDbAccessBlocked
            ? Array.Empty<string>()
            : ScanRootStore.List(_db).Where(r => r.Enabled).Select(r => r.Path).ToList();
        return new PipeHelloInfo(version, ImportPipeServer.ProtocolVersion, _ipaFolder, roots);
    }

    internal async Task<PipeRefreshInfo> RefreshFromIpcAsync(CancellationToken ct)
    {
        if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested || _db is null)
            return new PipeRefreshInfo(false, 0, "", "busy");

        if (IsScanBusy())
            return new PipeRefreshInfo(false, 0, "", "busy");

        Interlocked.Increment(ref _inFlightIpcCount);
        try
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested || _db is null)
                return new PipeRefreshInfo(false, 0, "", "busy");
            var tcs = new TaskCompletionSource<PipeRefreshInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiMarshaller.Report(() => _ = SafeFireAndForget.Run(() => RunRefreshOnUiAsync(tcs), "IPC 刷新"));
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightIpcCount);
        }
    }

    private async Task RunRefreshOnUiAsync(TaskCompletionSource<PipeRefreshInfo> tcs)
    {
        try
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested || _db is null || IsScanBusy())
            {
                tcs.TrySetResult(new PipeRefreshInfo(false, 0, "", "busy"));
                return;
            }

            await RunManualScanAsync(forceReparse: false, label: "IPC 刷新").ConfigureAwait(true);
            tcs.TrySetResult(new PipeRefreshInfo(true, _lastScanAdded, _lastScanSummary));
        }
        catch (Exception ex)
        {
            tcs.TrySetResult(new PipeRefreshInfo(false, 0, "", ex.Message));
        }
    }

    internal async Task<ImportFileResult> ImportFileFromIpcAsync(string path, CancellationToken ct)
    {
        if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested || _scanner is null)
            return new ImportFileResult(false, "busy");

        Interlocked.Increment(ref _inFlightIpcCount);
        try
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested || _scanner is null)
                return new ImportFileResult(false, "busy");

            var result = await _scanner.ImportFileAsync(path, ct).ConfigureAwait(false);
            if (result.Ok)
            {
                _log.Report(LogLine.End($"IPC 入库：{result.Name} {result.Version} ({result.BundleId})"));
            }
            else
            {
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_IpcImportSkippedFormat), Path.GetFileName(path), result.Error ?? Strings.Main_Status_UnknownValue),
                    logMessage: $"IPC 入库跳过：{path}（{result.Error}）");
            }
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightIpcCount);
        }
    }

}
