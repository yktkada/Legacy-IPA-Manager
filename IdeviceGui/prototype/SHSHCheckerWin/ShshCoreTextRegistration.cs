using System.Runtime.CompilerServices;
using SHSHCheckerWin.Core;

namespace SHSHCheckerWin;

/// <summary>在 WinForms 宿主程序集加载时把 SHSHChecker.Core 的文案桥接到界面双语资源。</summary>
internal static class ShshCoreTextRegistration
{
    [ModuleInitializer]
    internal static void RegisterCoreText()
        => ShshCoreText.Register(Strings.Get, () => Strings.CurrentCulture);
}
