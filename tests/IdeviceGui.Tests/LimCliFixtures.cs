using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>LimCli 测试公共夹具：假设备、合成 IPA、包行种子与 JSON 信封解析。</summary>
internal static class LimCliFixtures
{
    public const string DefaultUdid = "00008110-000A1B2C3D4E5F60";

    public static DeviceProbe Probe(
        string name = "Test iPhone",
        string productType = "iPhone3,1",
        string version = "7.1.2",
        string build = "11D257",
        string cpuArch = "armv7",
        string color = "black",
        string ecid = "1234ABCD",
        string serial = "SERIAL01",
        string modelNumber = "MD123LL/A",
        string hardwareModel = "n90ap")
        => new(true, name, productType, version, cpuArch, build, color, ecid, serial, modelNumber, hardwareModel);

    /// <summary>登记一台在线设备（OnlineUdids + Probes）。</summary>
    public static void AddDevice(LimCliHarness h, string udid = DefaultUdid, DeviceProbe? probe = null)
    {
        if (!h.Cli.OnlineUdids.Contains(udid)) h.Cli.OnlineUdids.Add(udid);
        h.Cli.Probes[udid] = probe ?? Probe();
    }

    /// <summary>写入一条 Devices 身份基线（供 Fail-Closed 身份比对）。</summary>
    public static void SeedDeviceBaseline(LimCliHarness h, string udid, string productType, string iosVersion)
    {
        using var db = h.OpenDb();
        DeviceStore.Upsert(db, new DeviceRow
        {
            Udid = udid,
            Name = "Baseline",
            ProductType = productType,
            IosVersion = iosVersion,
            CpuArch = "armv7",
            LastSeenUtc = UtcText.Now(),
        });
    }

    /// <summary>造一个最小合法 IPA（Info.plist + armv7 Mach-O 头），可定制 UIDeviceFamily / 最低 iOS。</summary>
    public static string WriteIpa(
        string path,
        string bundleId = "com.example.demo",
        string displayName = "Demo App",
        string version = "1.2.3",
        string build = "45",
        string minOs = "6.0",
        string deviceFamily = "1,2")
    {
        var families = string.Join("\n", deviceFamily.Split(',').Select(f => $"        <integer>{f.Trim()}</integer>"));
        var plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>CFBundleIdentifier</key>
                <string>{bundleId}</string>
                <key>CFBundleDisplayName</key>
                <string>{displayName}</string>
                <key>CFBundleName</key>
                <string>{displayName}</string>
                <key>CFBundleExecutable</key>
                <string>SampleBin</string>
                <key>CFBundleShortVersionString</key>
                <string>{version}</string>
                <key>CFBundleVersion</key>
                <string>{build}</string>
                <key>MinimumOSVersion</key>
                <string>{minOs}</string>
                <key>UIDeviceFamily</key>
                <array>
            {families}
                </array>
            </dict>
            </plist>
            """;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var plistEntry = zip.CreateEntry("Payload/SampleApp.app/Info.plist", CompressionLevel.NoCompression);
        using (var writer = new StreamWriter(plistEntry.Open(), new UTF8Encoding(false)))
            writer.Write(plist);

        var execEntry = zip.CreateEntry("Payload/SampleApp.app/SampleBin", CompressionLevel.NoCompression);
        using (var binStream = execEntry.Open())
        {
            // Minimal Mach-O MH_MAGIC (0xFEEDFACE) + CPU_TYPE_ARM (12) + CPU_SUBTYPE_ARM_V7 (9)。
            var header = new byte[32];
            BitConverter.GetBytes(0xFEEDFACEu).CopyTo(header, 0);
            BitConverter.GetBytes(12).CopyTo(header, 4);
            BitConverter.GetBytes(9).CopyTo(header, 8);
            binStream.Write(header, 0, header.Length);
        }

        return path;
    }

    /// <summary>向资料库数据库写入一个扫描根与一批包行（供 lib list 测试）。</summary>
    public static long SeedPackages(LimCliHarness h, string rootDir, params PackageRow[] rows)
    {
        Directory.CreateDirectory(rootDir);
        using var db = h.OpenDb();
        var (root, error) = ScanRootStore.Add(db, rootDir);
        Assert.Null(error);
        Assert.NotNull(root);
        var list = new List<PackageRow>(rows.Length);
        var index = 0;
        foreach (var row in rows)
        {
            index++;
            row.ScanRootId = root!.Id;
            if (string.IsNullOrEmpty(row.FilePath))
            {
                row.FilePath = Path.Combine(rootDir, $"seed{index}.ipa");
                row.FileName = $"seed{index}.ipa";
            }

            if (string.IsNullOrEmpty(row.NormalizedPath))
                row.NormalizedPath = row.FilePath!.ToLowerInvariant();
            row.IdentityKind = IdentityKind.FileId;
            row.VolumeSerial ??= 11;
            row.FileIdHigh ??= 22;
            row.FileIdLow ??= (ulong)(100 + index);
            if (string.IsNullOrEmpty(row.FileMtimeUtc)) row.FileMtimeUtc = "2026-12-01T00:00:00Z";
            if (row.FileSize <= 0) row.FileSize = 1024;
            if (string.IsNullOrEmpty(row.ParseState)) row.ParseState = ParseStates.Ok;
            row.ParseVersion = 3;
            row.ExistsFlag = true;
            list.Add(row);
        }

        PackageStore.Save(db, list);
        return root!.Id;
    }

    public static PackageRow Row(
        string bundleId,
        string name = "Demo",
        string version = "1.0",
        string minOs = "6.0",
        string deviceFamily = "Universal",
        string arch = "armv7",
        string originKind = "original",
        string fileName = "")
        => new()
        {
            BundleId = bundleId,
            DisplayName = name,
            Version = version,
            Build = "1",
            MinOs = minOs,
            DeviceFamily = deviceFamily,
            Arch = arch,
            AppDirName = "Demo.app",
            Sdk = "iphoneos7.1",
            LaunchImageJson = "",
            OriginKind = originKind,
            FileName = fileName,
            FileSize = 2048,
            AppSize = 4096,
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        };

    public static JsonDocument ParseEnvelope(CliRun run)
    {
        try
        {
            return JsonDocument.Parse(run.StdOut);
        }
        catch (JsonException ex)
        {
            throw new Xunit.Sdk.XunitException($"stdout 不是单个合法 JSON 对象：{ex.Message}\n--- stdout ---\n{run.StdOut}\n--- stderr ---\n{run.StdErr}");
        }
    }

    public static void AssertFailureEnvelope(JsonDocument doc, int code, string type, string? command = null)
    {
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.False(root.GetProperty("ok").GetBoolean());
        if (command is not null) Assert.Equal(command, root.GetProperty("command").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
        var error = root.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetInt32());
        Assert.Equal(type, error.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
    }

    /// <summary>把 JSON 文档展开成 "a.b[].c" 形式的属性路径集合（忽略数组下标，校验键名稳定）。</summary>
    public static SortedSet<string> PropertyPaths(JsonElement element, string prefix = "")
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        Collect(element, prefix, paths);
        return paths;

        static void Collect(JsonElement e, string prefix, SortedSet<string> paths)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var prop in e.EnumerateObject())
                    {
                        var path = prefix.Length == 0 ? prop.Name : prefix + "." + prop.Name;
                        paths.Add(path);
                        Collect(prop.Value, path, paths);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in e.EnumerateArray())
                        Collect(item, prefix + "[]", paths);
                    break;
            }
        }
    }
}