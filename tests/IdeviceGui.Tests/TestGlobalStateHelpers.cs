using System.Globalization;
using System.Net;
using System.Net.Sockets;
using IdeviceGui.Services;
using IdeviceIndex;
using SHSHCheckerWin;
using Xunit;

// 消除跨集合共享进程级静态状态（DefaultThreadCurrentUICulture、CoreText/IndexCoreText/ShshCoreText、
// IDEVICEGUI_DATA/IDEVICEINDEX_DATA/CYDOWNLOAD_DATA/IDEVICEUPDATER_DATA、TEMP/TMP/SQLITE_TMPDIR、
// LibraryRow 静态委托、IndexerSettings.DefaultPath、DataBindingSource 等）的并行竞态。
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace IdeviceGui.Tests;

[CollectionDefinition("DeviceInfoFields", DisableParallelization = true)]
public sealed class DeviceInfoFieldsCollectionDefinition;

[CollectionDefinition("ProcessRunnerSerial", DisableParallelization = true)]
public sealed class ProcessRunnerSerialCollectionDefinition;

internal static class TestGlobalStateHelpers
{
    internal static void RestoreAllCoreTextBridges()
    {
        CoreBridgeBootstrap.Initialize();
        IndexCoreTextRegistration.Register();
        ShshCoreTextRegistration.RegisterCoreText();
    }

    internal static IDisposable CaptureLimCliGlobalState()
        => new LimCliGlobalStateScope();

    internal static IDisposable CaptureShshCultureState()
        => new ShshCultureScope();

    internal static (HttpListener Listener, int Port) StartHttpListenerWithRetry(int maxAttempts = 6)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            int port;
            try
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            finally
            {
                probe.Stop();
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return (listener, port);
            }
            catch (HttpListenerException ex) when (attempt < maxAttempts)
            {
                last = ex;
                try { listener.Close(); } catch { }
            }
        }

        throw new InvalidOperationException($"无法在 {maxAttempts} 次重试内绑定本地 HttpListener。", last);
    }

    private sealed class LimCliGlobalStateScope : IDisposable
    {
        private readonly CultureInfo _prevUi = Thread.CurrentThread.CurrentUICulture;
        private readonly CultureInfo? _prevDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        private readonly CultureInfo? _prevLimCulture = LimCli.Resources.Strings.Culture;
        private readonly CultureInfo _prevShshCulture = SHSHCheckerWin.Strings.CurrentCulture;

        public void Dispose()
        {
            LimCli.Resources.Strings.Culture = _prevLimCulture;
            SHSHCheckerWin.Strings.ApplyLanguage(_prevShshCulture.Name);
            RestoreAllCoreTextBridges();
            Thread.CurrentThread.CurrentUICulture = _prevUi;
            CultureInfo.CurrentUICulture = _prevUi;
            CultureInfo.DefaultThreadCurrentUICulture = _prevDefaultUi;
        }
    }

    private sealed class ShshCultureScope : IDisposable
    {
        private readonly CultureInfo _prevUi = Thread.CurrentThread.CurrentUICulture;
        private readonly CultureInfo? _prevDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        private readonly CultureInfo _prevShshCulture = SHSHCheckerWin.Strings.CurrentCulture;

        public void Dispose()
        {
            SHSHCheckerWin.Strings.ApplyLanguage(_prevShshCulture.Name);
            Thread.CurrentThread.CurrentUICulture = _prevUi;
            CultureInfo.CurrentUICulture = _prevUi;
            CultureInfo.DefaultThreadCurrentUICulture = _prevDefaultUi;
        }
    }
}
