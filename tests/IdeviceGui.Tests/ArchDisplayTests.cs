using System.Buffers.Binary;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 架构列显示（2026-11-02 用户定）：32 位去 `arm`（v6/v7/v7s/v7f）、`arm64` 保留，固定顺序 v6 → v7 → v7f → v7s → arm64 → 未知，去重。
/// </summary>
public sealed class ArchDisplayTests
{
    [Theory]
    [InlineData("armv6,armv7", "v6, v7")]
    [InlineData("armv7,armv6", "v6, v7")]                 // 顺序被规范化
    [InlineData("armv7s,armv6", "v6, v7s")]
    [InlineData("armv6,armv7s,arm64", "v6, v7s, arm64")]
    [InlineData("arm64,armv7", "v7, arm64")]
    [InlineData("arm64", "arm64")]
    [InlineData("armv6", "v6")]
    [InlineData("armv7f", "v7f")]
    [InlineData("armv7,armv7", "v7")]                     // 去重
    [InlineData("armv7,arm64,armv7s", "v7, v7s, arm64")]
    [InlineData("x86_64,arm64", "arm64, x86_64")]         // 未知排最后
    [InlineData("", "")]
    public void 架构显示_规范化顺序与去arm前缀(string raw, string expected)
        => Assert.Equal(expected, LibraryRow.FormatArch(raw));

    [Fact]
    public void 架构为空或null_显示空串()
    {
        Assert.Equal("", LibraryRow.FormatArch(null));
        Assert.Equal("", LibraryRow.FormatArch("   "));
    }

    [Fact]
    public void 架构列用ArchText_搜索v7也能命中()
    {
        var view = new LibraryView();
        var row = new LibraryRow { Id = 1, FilePath = @"C:\tmp\x.ipa", FileName = "x.ipa" };
        row.UpdateFrom(new IdeviceGui.Services.Data.PackageRow
        {
            Id = 1,
            FilePath = @"C:\tmp\x.ipa",
            FileName = "x.ipa",
            Arch = "armv7,arm64",
            ParseState = IdeviceGui.Services.Data.ParseStates.Ok,
            ExistsFlag = true,
        });
        view.ReplaceAll(new[] { new IdeviceGui.Services.Data.PackageRow
        {
            Id = 1,
            FilePath = @"C:\tmp\x.ipa",
            FileName = "x.ipa",
            Arch = "armv7,arm64",
            ParseState = IdeviceGui.Services.Data.ParseStates.Ok,
            ExistsFlag = true,
        } });

        Assert.Equal("v7, arm64", row.ArchText);
    }

    // ── F16/F4：MachOCryptInspector.ReadArchSummary ────────────────────────────

    private const uint CpuTypeArm = 12;
    private const uint CpuTypeArm64 = 0x0100000Cu;

    private static byte[] ThinMachOHeader(uint cpuType, uint subType)
    {
        var buf = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xFEEDFACE);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), cpuType);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), subType);
        return buf;
    }

    private static byte[] FatMachOHeader(params (uint CpuType, uint SubType)[] archs)
    {
        const int stride = 20;
        var buf = new byte[8 + archs.Length * stride];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xBEBAFECA); // bytes CA FE BA BE
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), (uint)archs.Length);
        for (var i = 0; i < archs.Length; i++)
        {
            var off = 8 + i * stride;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off, 4), archs[i].CpuType);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 4, 4), archs[i].SubType);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 8, 4), (uint)((i + 1) * 0x1000));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 12, 4), 0x1000);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 16, 4), 12);
        }
        return buf;
    }

    [Theory]
    [InlineData(CpuTypeArm, 9u, "armv7")]
    [InlineData(CpuTypeArm, 10u, "armv7f")]
    [InlineData(CpuTypeArm, 11u, "armv7s")]
    [InlineData(CpuTypeArm, 12u, "armv7k")]
    [InlineData(CpuTypeArm, 13u, "armv8")]
    [InlineData(CpuTypeArm64, 0u, "arm64")]
    [InlineData(CpuTypeArm64, 2u, "arm64e")]
    public void MachO_ReadArchSummary_ThinMapsKnownArmSubTypes(uint cpuType, uint subType, string expected)
        => Assert.Equal(expected, MachOCryptInspector.ReadArchSummary(ThinMachOHeader(cpuType, subType)));

    [Theory]
    [InlineData(CpuTypeArm, 0u)]      // arm0 占位值必须过滤
    [InlineData(CpuTypeArm, 5u)]
    [InlineData(7u, 3u)]              // i386 → cpu7 占位值必须过滤
    [InlineData(0x01000007u, 3u)]     // x86_64 → cpu16777223 占位值必须过滤
    public void MachO_ReadArchSummary_ThinFiltersUnknownPlaceholders(uint cpuType, uint subType)
        => Assert.Equal("", MachOCryptInspector.ReadArchSummary(ThinMachOHeader(cpuType, subType)));

    [Fact]
    public void MachO_ReadArchSummary_TruncatedHeader_ReturnsEmpty()
    {
        Assert.Equal("", MachOCryptInspector.ReadArchSummary(ReadOnlySpan<byte>.Empty));
        Assert.Equal("", MachOCryptInspector.ReadArchSummary(new byte[8]));
        Assert.Equal("", MachOCryptInspector.ReadArchSummary(new byte[11]));
    }

    [Fact]
    public void MachO_ReadArchSummary_FatBinary_DedupsSortsAndFiltersUnknown()
    {
        var head = FatMachOHeader(
            (CpuTypeArm, 11u),     // armv7s
            (CpuTypeArm64, 0u),    // arm64
            (CpuTypeArm64, 2u),    // arm64e
            (CpuTypeArm, 10u),     // armv7f
            (CpuTypeArm, 0u),      // arm0 → 过滤
            (CpuTypeArm, 11u),     // armv7s 重复
            (CpuTypeArm, 6u),      // armv6
            (7u, 3u));             // cpu7 → 过滤

        Assert.Equal("arm64+arm64e+armv6+armv7f+armv7s", MachOCryptInspector.ReadArchSummary(head));
    }

    [Fact]
    public void MachO_ReadArchSummary_FatCountBeyondHead_ReturnsEmpty()
    {
        var head = FatMachOHeader((CpuTypeArm, 9u), (CpuTypeArm64, 2u));
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(4, 4), 3u);   // 声明 3 个架构但头仅够 2 个
        Assert.Equal("", MachOCryptInspector.ReadArchSummary(head));
    }

    [Theory]
    [InlineData(CpuTypeArm, 6u, "armv6")]
    [InlineData(CpuTypeArm, 9u, "armv7")]
    [InlineData(CpuTypeArm, 10u, "armv7f")]
    [InlineData(CpuTypeArm, 11u, "armv7s")]
    [InlineData(CpuTypeArm, 12u, "armv7k")]
    [InlineData(CpuTypeArm, 13u, "armv8")]
    [InlineData(CpuTypeArm, 5u, "arm5")]
    [InlineData(CpuTypeArm, 0x80000009u, "armv7")]
    [InlineData(CpuTypeArm64, 0u, "arm64")]
    [InlineData(CpuTypeArm64, 2u, "arm64e")]
    [InlineData(CpuTypeArm64, 0x80000002u, "arm64e")]
    [InlineData(7u, 3u, "cpu7")]
    public void IpaDeepReader_MachOReadArch_MatchesSharedArchLabel(uint cpuType, uint subType, string expected)
    {
        var head = ThinMachOHeader(cpuType, subType);
        Assert.Equal(expected, MachOCryptInspector.ArchLabel(cpuType, subType));
        Assert.Equal(expected, IdeviceGui.Services.Parsing.MachO.ReadArch(head));
    }
}
