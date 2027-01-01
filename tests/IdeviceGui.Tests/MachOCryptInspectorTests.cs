using System.Buffers.Binary;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Mach-O cryptid 解析器与设备应用页 inspect-apps 协议解析单元测试（纯内存，零真机/零临时文件）。
/// </summary>
public sealed class MachOCryptInspectorTests
{
    private const uint LcEncryptionInfo = 0x21;
    private const uint LcEncryptionInfo64 = 0x2C;

    private static byte[] BuildThin32(uint cryptId, bool includeEncCmd = true, uint cpuType = 12, uint subType = 9)
    {
        var cmdSize = includeEncCmd ? 20 : 0;
        var buf = new byte[28 + cmdSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xFEEDFACE);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), cpuType);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), subType);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), includeEncCmd ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)cmdSize);
        if (includeEncCmd)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), LcEncryptionInfo);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), cryptId);
        }
        return buf;
    }

    private static byte[] BuildThin64(uint cryptId, bool includeEncCmd = true)
    {
        var cmdSize = includeEncCmd ? 24 : 0;
        var buf = new byte[32 + cmdSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xFEEDFACF);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0x0100000C);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), includeEncCmd ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)cmdSize);
        if (includeEncCmd)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), LcEncryptionInfo64);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), 24);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), cryptId);
        }
        return buf;
    }

    private static byte[] BuildFat32(params (uint CpuType, uint SubType, byte[] Slice)[] slices)
    {
        var headerLen = 8 + slices.Length * 20;
        var offset = ((headerLen + 15) / 16) * 16;
        var total = offset;
        foreach (var s in slices) total += s.Slice.Length;
        var buf = new byte[total];
        // Apple FAT32 BE: bytes CA FE BA BE
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0xCAFEBABE);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), (uint)slices.Length);
        var cur = offset;
        for (var i = 0; i < slices.Length; i++)
        {
            var e = 8 + i * 20;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(e, 4), slices[i].CpuType);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(e + 4, 4), slices[i].SubType);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(e + 8, 4), (uint)cur);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(e + 12, 4), (uint)slices[i].Slice.Length);
            slices[i].Slice.CopyTo(buf, cur);
            cur += slices[i].Slice.Length;
        }
        return buf;
    }

    [Fact]
    public void Inspect_Thin32_DistinguishesDecryptedEncryptedAndUnencrypted()
    {
        Assert.Equal(MachOCryptState.Decrypted, MachOCryptInspector.InspectBytes(BuildThin32(0)).State);
        Assert.Equal(MachOCryptState.Encrypted, MachOCryptInspector.InspectBytes(BuildThin32(1)).State);
        Assert.Equal(MachOCryptState.Unencrypted, MachOCryptInspector.InspectBytes(BuildThin32(0, includeEncCmd: false)).State);
    }

    [Fact]
    public void Inspect_Thin64_DistinguishesDecryptedAndEncrypted()
    {
        var dec = MachOCryptInspector.InspectBytes(BuildThin64(0));
        Assert.Equal(MachOCryptState.Decrypted, dec.State);
        Assert.Equal("cryptid=0", dec.Detail);

        var enc = MachOCryptInspector.InspectBytes(BuildThin64(1));
        Assert.Equal(MachOCryptState.Encrypted, enc.State);
        Assert.Equal("cryptid=1", enc.Detail);
    }

    [Fact]
    public void Inspect_Fat32_HandlesAllDecryptedEncryptedAndMixed()
    {
        var allDec = BuildFat32(
            (12, 9, BuildThin32(0, cpuType: 12, subType: 9)),
            (0x0100000C, 0, BuildThin64(0)));
        Assert.Equal(MachOCryptState.Decrypted, MachOCryptInspector.InspectBytes(allDec).State);

        var allEnc = BuildFat32(
            (12, 9, BuildThin32(1, cpuType: 12, subType: 9)),
            (0x0100000C, 0, BuildThin64(1)));
        Assert.Equal(MachOCryptState.Encrypted, MachOCryptInspector.InspectBytes(allEnc).State);

        var mixed = BuildFat32(
            (12, 9, BuildThin32(0, cpuType: 12, subType: 9)),
            (0x0100000C, 0, BuildThin64(1)));
        var mixedInfo = MachOCryptInspector.InspectBytes(mixed);
        Assert.Equal(MachOCryptState.Mixed, mixedInfo.State);
        Assert.Contains("armv7:0", mixedInfo.Detail);
        Assert.Contains("arm64:1", mixedInfo.Detail);
    }

    [Fact]
    public void Inspect_NonMachOAndTruncated_ReturnsUnknown()
    {
        Assert.Equal(MachOCryptState.Unknown, MachOCryptInspector.InspectBytes("not-a-binary"u8).State);
        Assert.Equal(MachOCryptState.Unknown, MachOCryptInspector.InspectBytes([0xCE, 0xFA, 0xED]).State);
    }

    [Fact]
    public void ToInspectAppsOutcome_ParsesProtocolLinesAndNoAfc2()
    {
        var okRun = new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: 0,
            Stdout:
            [
                "afc2=1",
                "app=com.example.dec\tdecrypted\t0\t0\tcryptid=0",
                "app=com.example.enc\tencrypted\t0\t1\tcryptid=1",
                "app=com.example.raw\tunencrypted\t1\t0\tno_lc_enc",
            ],
            Stderr: "");
        var ok = AfcHelperRunner.ToInspectAppsOutcome(okRun);
        Assert.True(ok.Ok);
        Assert.True(ok.Afc2Available);
        Assert.Equal(3, ok.Apps.Count);
        Assert.Equal(MachOCryptState.Decrypted, ok.Apps[0].CryptState);
        Assert.Equal(MachOCryptState.Encrypted, ok.Apps[1].CryptState);
        Assert.True(ok.Apps[1].HasScInfo);
        Assert.Equal(MachOCryptState.Unencrypted, ok.Apps[2].CryptState);
        Assert.True(ok.Apps[2].HasEmbeddedProvision);

        var noAfc2Run = new AfcHelperRunner.HelperRun(false, 0, ["afc2=0"], "not found");
        var noAfc2 = AfcHelperRunner.ToInspectAppsOutcome(noAfc2Run);
        Assert.True(noAfc2.Ok);
        Assert.False(noAfc2.Afc2Available);
        Assert.Empty(noAfc2.Apps);
    }

    [Fact]
    public void DeviceAppRow_CryptAndInLibraryProperties_UpdateDeterministically()
    {
        var row = new DeviceAppRow
        {
            BundleId = "com.example.app",
            Name = "Example",
            VersionText = "1.0",
        };
        Assert.Equal(System.Windows.Visibility.Collapsed, row.InLibraryTickVisibility);
        Assert.Equal("—", row.CryptStatusText);

        row.InLibraryState = LibraryInstalledState.Yes;
        Assert.Equal(System.Windows.Visibility.Visible, row.InLibraryTickVisibility);

        row.ApplyCryptInspection(MachOCryptState.Encrypted, hasEmbeddedProvision: false, hasScInfo: true, "cryptid=1");
        Assert.True(row.CryptInspected);
        Assert.Equal(MachOCryptState.Encrypted, row.CryptState);
        Assert.Contains("cryptid=1", row.CryptStatusToolTip);
        Assert.Contains("SC_Info/", row.CryptStatusToolTip);
        Assert.Equal(1, row.CryptStatusSortOrder);
    }
}
