using System.Text;
using CyDownloadRefresh.Core.Ssh;
using Xunit;

namespace IdeviceGui.Tests.CyDownloadTests;

public sealed class DpkgStatusParserExtendedTests
{
    [Fact]
    public void Parse_FullFields_ParsesAllControlFieldsAndMultilineDescription()
    {
        const string sample = """
            Package: com.example.demo
            Name: Demo Package
            Status: install ok installed
            Priority: optional
            Section: Tweaks
            Installed-Size: 1024
            Architecture: iphoneos-arm
            Version: 1:1.2.3-4
            Depends: mobilesubstrate (>= 0.9.5000), firmware (>= 1.0) | com.saurik.substrate:any
            Essential: no
            Description: Short summary
             Longer description line one.
             .
             Second paragraph.
            """;

        var parsed = DpkgStatusParser.Parse(sample);
        var st = parsed["com.example.demo"];

        Assert.Equal("com.example.demo", st.PackageId);
        Assert.Equal("Demo Package", st.Name);
        Assert.Equal("install ok installed", st.Status);
        Assert.Equal("1:1.2.3-4", st.Version);
        Assert.True(st.IsInstalled);
        Assert.Equal("Tweaks", st.Section);
        Assert.Equal("optional", st.Priority);
        Assert.False(st.Essential);
        Assert.Equal("mobilesubstrate (>= 0.9.5000), firmware (>= 1.0) | com.saurik.substrate:any", st.Depends);
        Assert.Equal(1024L, st.InstalledSizeKiB);
        Assert.Equal("iphoneos-arm", st.Architecture);
        Assert.Equal("Short summary\nLonger description line one.\n\nSecond paragraph.", st.Description);
    }

    [Fact]
    public void Parse_FieldNamesAreCaseInsensitive_AndSupportsTabContinuation()
    {
        const string sample = "PACKAGE: Case.Test\nname: Mixed Name\nSTATUS: install ok installed\nversion: 3.0\n" +
            "description: Summary\n\tTab continued\n .\n End";

        var st = Assert.Single(DpkgStatusParser.Parse(sample)).Value;

        Assert.Equal("Case.Test", st.PackageId);
        Assert.Equal("Mixed Name", st.Name);
        Assert.True(st.IsInstalled);
        Assert.Equal("3.0", st.Version);
        Assert.Equal("Summary\nTab continued\n\nEnd", st.Description);
        Assert.Equal(string.Empty, st.Section);
        Assert.False(st.Essential);
        Assert.Equal(0L, st.InstalledSizeKiB);
    }

    [Fact]
    public void IsSystemBasePackage_TrueForEssentialOrRequired_FalseForNormalPackages()
    {
        const string sample = """
            Package: base.essential
            Status: install ok installed
            Version: 1.0
            Essential: YES

            Package: base.priority
            Status: install ok installed
            Version: 1.0
            Priority: Required

            Package: optional.pkg
            Status: install ok installed
            Version: 1.0
            Priority: optional
            Essential: no
            """;

        var parsed = DpkgStatusParser.Parse(sample);

        Assert.True(parsed["base.essential"].IsSystemBasePackage);
        Assert.True(parsed["base.essential"].Essential);
        Assert.True(parsed["base.priority"].IsSystemBasePackage);
        Assert.False(parsed["base.priority"].Essential);
        Assert.False(parsed["optional.pkg"].IsSystemBasePackage);
        Assert.False(parsed["optional.pkg"].Essential);
    }

    [Theory]
    [InlineData("install ok installed", InstalledDebState.Installed, false)]
    [InlineData("install ok half-configured", InstalledDebState.PendingConfig, true)]
    [InlineData("install ok unpacked", InstalledDebState.PendingConfig, true)]
    [InlineData("install reinstreq half-installed", InstalledDebState.Broken, true)]
    [InlineData("deinstall ok config-files", InstalledDebState.ConfigFilesOnly, true)]
    [InlineData("purge ok not-installed", InstalledDebState.ConfigFilesOnly, true)]
    [InlineData("", InstalledDebState.Broken, true)]
    public void GetStatusCategory_MapsDpkgStates(string status, InstalledDebState expected, bool expectAbnormal)
    {
        var installed = status.Contains("install ok installed", StringComparison.OrdinalIgnoreCase);
        var st = new InstalledDebStatus("com.example.pkg", status, "1.0", installed);

        Assert.Equal(expected, DpkgStatusParser.GetStatusCategory(st));
        Assert.Equal(expectAbnormal, DpkgStatusParser.IsHalfConfiguredOrBroken(st));
    }

    [Fact]
    public void ParseRawStanzas_AndStripStatusForControl_KeepsMultilineFieldsAndTrailingNewline()
    {
        const string sample = "Package: pkg.one\nStatus: install ok installed\nVersion: 1.0\n" +
            "Description: First line\n second line\n .\n fourth line\n\n\n" +
            "Package: pkg.two\nstatus: deinstall ok config-files\nVersion: 2.0";

        var raw = DpkgStatusParser.ParseRawStanzas(sample);

        Assert.Equal(2, raw.Count);
        Assert.Equal(
            "Package: pkg.one\nStatus: install ok installed\nVersion: 1.0\nDescription: First line\n second line\n .\n fourth line",
            raw["pkg.one"]);
        Assert.Equal("Package: pkg.two\nstatus: deinstall ok config-files\nVersion: 2.0", raw["pkg.two"]);

        var controlOne = DpkgStatusParser.StripStatusForControl(raw["pkg.one"]);
        Assert.Equal(
            "Package: pkg.one\nVersion: 1.0\nDescription: First line\n second line\n .\n fourth line\n",
            controlOne);
        Assert.DoesNotContain("Status:", controlOne, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("\n", controlOne);

        var controlTwo = DpkgStatusParser.StripStatusForControl(raw["pkg.two"]);
        Assert.Equal("Package: pkg.two\nVersion: 2.0\n", controlTwo);
        Assert.EndsWith("\n", controlTwo);

        Assert.Empty(DpkgStatusParser.ParseRawStanzas("   "));
        Assert.Equal(string.Empty, DpkgStatusParser.StripStatusForControl(string.Empty));
    }

    [Fact]
    public void ExtractDependencyPackageIds_HandlesConstraintsAlternativesDuplicatesAndWhitespace()
    {
        const string depends = "mobilesubstrate (>= 0.9.5000), firmware (>= 1.0) | com.saurik.substrate:any, " +
            "firmware,  libfoo1:armhf (>= 1.0) [iphoneos-arm], cy+cpu.arm64 <!nocheck>, mobilesubstrate";

        var ids = DpkgStatusParser.ExtractDependencyPackageIds(depends);

        Assert.Equal(
            new[] { "mobilesubstrate", "firmware", "com.saurik.substrate", "libfoo1", "cy+cpu.arm64" },
            ids);
        Assert.Equal(new[] { "a", "b" }, DpkgStatusParser.ExtractDependencyPackageIds("a (>= 1),\n b"));
        Assert.Empty(DpkgStatusParser.ExtractDependencyPackageIds(string.Empty));
        Assert.Empty(DpkgStatusParser.ExtractDependencyPackageIds("   \n  "));
        Assert.Empty(DpkgStatusParser.ExtractDependencyPackageIds(", , | "));
    }

    [Fact]
    public void Parse_InvalidInstalledSize_FallsBackToZero()
    {
        const string sample = """
            Package: size.negative
            Status: install ok installed
            Version: 1.0
            Installed-Size: -42

            Package: size.text
            Status: install ok installed
            Version: 1.0
            Installed-Size: not-a-number

            Package: size.overflow
            Status: install ok installed
            Version: 1.0
            Installed-Size: 99999999999999999999999999

            Package: size.valid
            Status: install ok installed
            Version: 1.0
            Installed-Size: 512
            """;

        var parsed = DpkgStatusParser.Parse(sample);

        Assert.Equal(0L, parsed["size.negative"].InstalledSizeKiB);
        Assert.Equal(0L, parsed["size.text"].InstalledSizeKiB);
        Assert.Equal(0L, parsed["size.overflow"].InstalledSizeKiB);
        Assert.Equal(512L, parsed["size.valid"].InstalledSizeKiB);
        Assert.Equal(string.Empty, parsed["size.valid"].Name);
        Assert.Equal("size.valid", parsed["size.valid"].PackageId);
    }

    [Fact]
    public void LegacyConstructorAndBuildInstallPlan_RemainCompatible()
    {
        var legacy = new InstalledDebStatus("com.saurik.afc2d", "install ok installed", "1.2", true);
        Assert.True(legacy.IsInstalled);
        Assert.Equal(string.Empty, legacy.Name);
        Assert.False(legacy.IsSystemBasePackage);

        const string sample = """
            Package: com.saurik.afc2d
            Status: install ok installed
            Version: 1.2

            Package: mobilesubstrate
            Status: install ok installed
            Version: 0.9.7114

            Package: com.saurik.substrate.safemode
            Status: deinstall ok config-files
            Version: 0.9.6001

            Package: app.taig.afc2
            Status: install ok installed
            Version: 2.3
            """;

        var parsed = DpkgStatusParser.Parse(sample);
        var plan = DpkgStatusParser.BuildInstallPlan(
            Afc2BootstrapCatalog.DefaultPackages,
            parsed,
            Afc2BootstrapCatalog.KnownConflictPackages);

        Assert.Single(plan.ToInstall);
        Assert.Equal("com.saurik.substrate.safemode", plan.ToInstall[0].PackageId);
        Assert.Equal(2, plan.SkippedAlreadyInstalled.Count);
        Assert.Contains(plan.SkippedAlreadyInstalled, s => s.StartsWith("com.saurik.afc2d", StringComparison.Ordinal));
        Assert.Contains(plan.SkippedAlreadyInstalled, s => s.StartsWith("mobilesubstrate", StringComparison.Ordinal));
        Assert.Single(plan.ConflictingPackages);
        Assert.Contains("app.taig.afc2", plan.ConflictingPackages[0]);
    }

    [Fact]
    public void Parse_PackageLineWithoutBlankSeparator_StartsNewStanza()
    {
        const string sample = "Package: pkg.a\nStatus: install ok installed\nVersion: 1.0\n" +
            "Package: pkg.b\nStatus: install ok installed\nVersion: 2.0";

        var parsed = DpkgStatusParser.Parse(sample);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("1.0", parsed["pkg.a"].Version);
        Assert.Equal("2.0", parsed["pkg.b"].Version);

        var raw = DpkgStatusParser.ParseRawStanzas(sample);
        Assert.Equal(2, raw.Count);
        Assert.Equal("Package: pkg.a\nStatus: install ok installed\nVersion: 1.0", raw["pkg.a"]);
        Assert.Equal("Package: pkg.b\nStatus: install ok installed\nVersion: 2.0", raw["pkg.b"]);
    }

    [Fact]
    public void Parse_LargeMultiPackageInput_WithBlankLinesAndNoTrailingBlankLine_ReturnsAllPackages()
    {
        const int count = 200;
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
                if (i % 3 == 0)
                    sb.Append('\n');
            }
            sb.Append("Package: pkg.").Append(i).Append('\n');
            sb.Append("Status: ").Append(i % 2 == 0 ? "install ok installed" : "deinstall ok config-files").Append('\n');
            sb.Append("Version: 1.").Append(i).Append('\n');
            sb.Append("Installed-Size: ").Append(i * 10).Append('\n');
            sb.Append("Description: Package ").Append(i).Append('\n');
            sb.Append(" Detail line ").Append(i).Append('\n');
        }
        sb.Length--; // 去掉末尾换行：最后一段无末尾换行也要提交

        var text = sb.ToString();
        var parsed = DpkgStatusParser.Parse(text);

        Assert.Equal(count, parsed.Count);
        for (var i = 0; i < count; i++)
        {
            var st = parsed[$"pkg.{i}"];
            Assert.Equal(i % 2 == 0, st.IsInstalled);
            Assert.Equal($"1.{i}", st.Version);
            Assert.Equal(i * 10L, st.InstalledSizeKiB);
            Assert.Equal($"Package {i}\nDetail line {i}", st.Description);
        }

        var raw = DpkgStatusParser.ParseRawStanzas(text);
        Assert.Equal(count, raw.Count);
        Assert.EndsWith($"Detail line {count - 1}", raw[$"pkg.{count - 1}"]);
    }

    [Fact]
    public void Parse_DeinstallOkInstalled_IsNotTreatedAsInstalled()
    {
        const string sample = """
            Package: pkg.deinstall
            Status: deinstall ok installed
            Version: 1.0

            Package: pkg.hold
            Status: hold ok installed
            Version: 1.0
            """;

        var parsed = DpkgStatusParser.Parse(sample);
        Assert.False(parsed["pkg.deinstall"].IsInstalled);
        Assert.True(parsed["pkg.hold"].IsInstalled);
    }
}
