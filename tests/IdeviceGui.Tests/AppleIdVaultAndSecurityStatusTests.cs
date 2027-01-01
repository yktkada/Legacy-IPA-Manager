using System.Buffers.Binary;
using System.IO;
using System.Text;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Security;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class AppleIdVaultAndSecurityStatusTests
{
    private static readonly AppSecurityLabels ZhLabels = new(
        Encrypted: "加密",
        PartiallyEncrypted: "部分加密",
        Decrypted: "已解密",
        Unencrypted: "未加密",
        OriginOriginal: "原始",
        OriginResigned: "重签名",
        OriginUnknown: "未知",
        Multiple: "多种",
        PurchaserMatchFormat: "购买者：{0}（✓ 本人账号）",
        PurchaserMismatchFormat: "购买者：{0}（⚠ 非本人账号）",
        PurchaserUnknownFormat: "购买者：{0}",
        PurchaserMissing: "购买者：无 iTunesMetadata.plist 记录",
        PurchaseDateFormat: "购买日期：{0}",
        MetadataReliabilityNote: "基于元数据记录，可能缺失或被修改。");

    [Fact]
    public void ITunesMetadataReader_ParsesXml_TopLevelAndNestedAccountInfo()
    {
        var xml1 = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>appleId</key><string>user@example.com</string>
              <key>purchaseDate</key><date>2014-05-06T12:34:56Z</date>
            </dict></plist>
            """;
        var m1 = ITunesMetadataReader.Parse(Encoding.UTF8.GetBytes(xml1));
        Assert.Equal("user@example.com", m1.AppleId);
        Assert.Equal("2014-05-06T12:34:56Z", m1.PurchaseDate);

        var xml2 = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>com.apple.iTunesStore.downloadInfo</key>
              <dict>
                <key>accountInfo</key>
                <dict>
                  <key>AppleID</key><string>nested@example.org</string>
                </dict>
              </dict>
            </dict></plist>
            """;
        var m2 = ITunesMetadataReader.Parse(Encoding.UTF8.GetBytes(xml2));
        Assert.Equal("nested@example.org", m2.AppleId);
        Assert.Null(m2.PurchaseDate);

        Assert.False(ITunesMetadataReader.Parse(Array.Empty<byte>()).HasAny);
        Assert.False(ITunesMetadataReader.Parse(Encoding.UTF8.GetBytes("<bad")).HasAny);
    }

    [Fact]
    public void ITunesMetadataReader_ParsesXml_AfterSkippedIntegersArraysBooleansAndNestedDicts()
    {
        // Regression for SkipElement off-by-one: iTunes 12.6.5.3 plists put integer/array/data/bool
        // keys before appleId, purchaseDate, and com.apple.iTunesStore.downloadInfo.
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>UIRequiredDeviceCapabilities</key>
              <array>
                <string>armv7</string>
                <dict><key>nested</key><integer>1</integer></dict>
              </array>
              <key>artistId</key>
              <integer>123456</integer>
              <key>apple-id</key>
              <string>itunes126@example.com</string>
              <key>hasOrEverHasHadIAP</key>
              <true/>
              <key>itemId</key>
              <integer>654321</integer>
              <key>com.apple.iTunesStore.downloadInfo</key>
              <dict>
                <key>purchaseDate</key>
                <string>2017-03-14T09:26:53Z</string>
                <key>otherDict</key>
                <dict>
                  <key>accountInfo</key>
                  <dict>
                    <key>AppleID</key>
                    <string>wrong@example.org</string>
                  </dict>
                </dict>
                <key>accountInfo</key>
                <dict>
                  <key>DSPersonID</key>
                  <integer>999999</integer>
                  <key>AppleID</key>
                  <string>nested@example.org</string>
                </dict>
              </dict>
              <key>is-purchased-redownload</key>
              <false/>
              <key>softwareVersionBundleId</key>
              <string>com.example.asphalt8</string>
            </dict>
            </plist>
            """;

        var meta = ITunesMetadataReader.Parse(Encoding.UTF8.GetBytes(xml));
        Assert.Equal("itunes126@example.com", meta.AppleId);
        Assert.Equal("2017-03-14T09:26:53Z", meta.PurchaseDate);

        // When top-level apple-id/appleId is absent, fall back strictly to downloadInfo.accountInfo.AppleID
        // (ignoring any sibling dict that happens to contain accountInfo).
        var xmlNestedOnly = xml.Replace("<key>apple-id</key>", "<key>ignored-id</key>", StringComparison.Ordinal);
        var metaNested = ITunesMetadataReader.Parse(Encoding.UTF8.GetBytes(xmlNestedOnly));
        Assert.Equal("nested@example.org", metaNested.AppleId);
        Assert.Equal("2017-03-14T09:26:53Z", metaNested.PurchaseDate);
    }

    [Fact]
    public void AppSecurityStatusFormatter_FormatsFullAndSimpleModes()
    {
        // Full mode
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "original", false, ZhLabels));
        Assert.Equal("加密 - 重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "resigned", false, ZhLabels));
        Assert.Equal("加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "", false, ZhLabels));
        Assert.Equal("部分加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", false, ZhLabels));
        Assert.Equal("已解密 - 原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "original", false, ZhLabels));
        Assert.Equal("已解密 - 重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "resigned", false, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "", false, ZhLabels));
        Assert.Equal("未加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "", false, ZhLabels));

        // Simple mode: encrypted+original -> 原始, mixed -> 分类标签, unencrypted -> 已解密
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "original", true, ZhLabels));
        Assert.Equal("部分加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "resigned", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "", true, ZhLabels));

        // Legacy rows (CryptState = Unknown)
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "original", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "decrypted", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "resigned", true, ZhLabels));
    }

    [Fact]
    public void AppSecurityStatusFormatter_ToolTip_ReportsMatchMismatchAndMissing()
    {
        var match = AppSecurityStatusFormatter.BuildToolTip(
            "armv7:0,arm64:1", false, false, "me@example.com", "2015-01-02", hasMyAppleIds: true, isMyAppleId: true, ZhLabels);
        Assert.NotNull(match);
        Assert.Contains("armv7:0,arm64:1", match);
        Assert.Contains("✓ 本人账号", match);
        Assert.Contains("2015-01-02", match);

        var mismatch = AppSecurityStatusFormatter.BuildToolTip(
            "cryptid=1", false, true, "other@example.com", null, hasMyAppleIds: true, isMyAppleId: false, ZhLabels);
        Assert.NotNull(mismatch);
        Assert.Contains("⚠ 非本人账号", mismatch);
        Assert.Contains("SC_Info/", mismatch);

        var missing = AppSecurityStatusFormatter.BuildToolTip(
            "cryptid=0", false, false, null, null, hasMyAppleIds: true, isMyAppleId: false, ZhLabels);
        Assert.NotNull(missing);
        Assert.Contains("无 iTunesMetadata.plist 记录", missing);
    }

    [Fact]
    public void InspectSequentialStream_NonSeekableFat32_DetectsMixed()
    {
        var buf = new byte[0x4000];
        // Fat BE 32 magic: CA FE BA BE
        buf[0] = 0xCA; buf[1] = 0xFE; buf[2] = 0xBA; buf[3] = 0xBE;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), 2);
        // armv7 slice @ 0x1000
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), 9);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), 0x1000);
        // arm64 slice @ 0x2000
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(28, 4), 0x0100000C);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(32, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(36, 4), 0x2000);

        WriteThin32(buf.AsSpan(0x1000), cryptId: 0);
        WriteThin64(buf.AsSpan(0x2000), cryptId: 1);

        using var nonSeek = new NonSeekableStream(new MemoryStream(buf));
        var info = MachOCryptInspector.InspectSequentialStream(nonSeek);
        Assert.Equal(MachOCryptState.Mixed, info.State);
        Assert.Equal("armv7:0,arm64:1", info.Detail);
    }

    [Fact]
    public void AppleIdVault_RoundTripsWithDpapi_AndFallsBackGracefullyOnBadCipher()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idg-vault-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var logs = new List<string>();
            var vault = new AppleIdVault(dir, msg => logs.Add(msg));
            vault.SetMyAppleIds(["Me@Example.com", "  second@example.org  ", "me@example.com"]);
            vault.SetPackageMeta(42, "buyer@example.net", "2016-07-08T00:00:00Z");
            vault.SetDeviceMeta("0000802000112233445566778899aabb", "com.test.app", "me@example.com", null);
            Assert.True(vault.SaveIfDirty());

            var rawBytes = File.ReadAllBytes(vault.VaultPath);
            var rawText = Encoding.UTF8.GetString(rawBytes);
            Assert.DoesNotContain("Me@Example.com", rawText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("buyer@example.net", rawText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("0000802000112233445566778899aabb", rawText, StringComparison.OrdinalIgnoreCase);

            var reloaded = new AppleIdVault(dir, msg => logs.Add(msg));
            reloaded.Load();
            Assert.False(reloaded.DecryptFailed);
            Assert.True(reloaded.IsMyAppleId("ME@EXAMPLE.COM"));
            Assert.True(reloaded.IsMyAppleId("second@example.org"));
            Assert.False(reloaded.IsMyAppleId("buyer@example.net"));
            Assert.Equal("buyer@example.net", reloaded.GetPackageMeta(42)?.AppleId);
            Assert.Equal("me@example.com", reloaded.GetDeviceMeta("0000802000112233445566778899aabb", "com.test.app")?.AppleId);

            // Corrupt vault file -> graceful fallback, zero Apple ID leak in log
            File.WriteAllBytes(vault.VaultPath, [1, 2, 3, 4, 5, 6, 7, 8]);
            var broken = new AppleIdVault(dir, msg => logs.Add(msg));
            broken.Load();
            Assert.True(broken.DecryptFailed);
            Assert.False(broken.HasMyAppleIds);
            Assert.All(logs, l => Assert.DoesNotContain("example", l, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SchemaSql_UpgradeV2ToV3_AddsCryptColumns_WithoutBreakingLegacyRows()
    {
        using var conn = new SqliteConnection("Data Source=:memory:;Pooling=false;");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE Packages (Id INTEGER PRIMARY KEY, OriginKind TEXT); INSERT INTO Packages (Id, OriginKind) VALUES (1, 'original'); PRAGMA user_version = 2;";
            cmd.ExecuteNonQuery();
        }

        SchemaSql.UpgradeV2ToV3(conn);

        using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(3L, Convert.ToInt64(verCmd.ExecuteScalar()));
        }
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT OriginKind, CryptState, CryptDetail FROM Packages WHERE Id = 1;";
            using var r = sel.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal("original", r.GetString(0));
            Assert.True(r.IsDBNull(1));
            Assert.True(r.IsDBNull(2));
        }
    }

    private static void WriteThin32(Span<byte> dest, uint cryptId)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest[..4], 0xFEEDFACE);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(16, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(20, 4), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(28, 4), 0x21);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(32, 4), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(44, 4), cryptId);
    }

    private static void WriteThin64(Span<byte> dest, uint cryptId)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest[..4], 0xFEEDFACF);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(16, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(20, 4), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(32, 4), 0x2C);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(36, 4), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(48, 4), cryptId);
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
