using System.Runtime.CompilerServices;

namespace IdeviceGui.Tests;

/// <summary>
/// 核心库抽离后 <c>DeviceInfo</c>、<c>QueueService</c> 等纯 .NET 类型位于 IdeviceGui.Core，不引用 WPF 程序集。
/// 测试进程不经过 GUI App 启动：当用例只触达 Core 类型时 <c>IdeviceGui</c> 程序集尚未加载，其 <c>ModuleInitializer</c>
/// 不会执行，CoreText 会退回英文兜底表，双语断言与 GUI 实际行为不一致。这里在测试程序集加载时显式挂上 GUI 桥
/// （与 GUI 启动注册等价，幂等）。
/// </summary>
internal static class TestsCoreBridgeBootstrap
{
    [ModuleInitializer]
    internal static void Initialize() => IdeviceGui.Services.CoreBridgeBootstrap.Initialize();
}