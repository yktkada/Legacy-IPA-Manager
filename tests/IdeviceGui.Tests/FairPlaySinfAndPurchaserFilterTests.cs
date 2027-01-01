using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Security;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class FairPlaySinfAndPurchaserFilterTests
{
    private const uint SyntheticUserA = 0x12345678u; // 305419896
    private const uint SyntheticUserB = 0x00ABCDEFu; // 11259375
    private const uint SyntheticUserC = 0xCAFEBABEu; // 3405691582

    // ── SinfMetadataReader ─────────────────────────────────────────────────

    [Fact]
    public void SinfMetadataReader_ParsesValidAtomTree_AndSkipsZeroAndMalformed()
    {
        var sinf = BuildSinfAtom(
            BuildAtom("frma", Encoding.ASCII.GetBytes("mp4a")),
            BuildAtom("schm", [0, 0, 0, 0, (byte)'i', (byte)'t', (byte)'u', (byte)'n']),
            BuildAtom("schi",
                BuildAtom("iviv", new byte[16]),
                BuildUserAtom(SyntheticUserA),
                BuildAtom("righ", new byte[8])));

        Assert.Equal(SyntheticUserA, SinfMetadataReader.TryReadUserId(sinf));

        // Extended 64-bit largesize atom (size32 == 1)
        var largeUser = BuildLargeAtom("user", UInt32BeBytes(SyntheticUserB));
        var largeSinf = BuildLargeAtom("sinf", BuildLargeAtom("schi", largeUser));
        Assert.Equal(SyntheticUserB, SinfMetadataReader.TryReadUserId(largeSinf));

        // size == 0 (extends to end of container)
        var tailUser = BuildZeroSizeAtom("user", UInt32BeBytes(SyntheticUserB));
        var tailSinf = BuildZeroSizeAtom("sinf", BuildZeroSizeAtom("schi", tailUser));
        Assert.Equal(SyntheticUserB, SinfMetadataReader.TryReadUserId(tailSinf));

        // user == 0 skipped; falls through to next valid sinf sibling
        var zeroThenValid = Concat(
            BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0))),
            BuildSinfAtom(BuildAtom("schi", BuildUserAtom(SyntheticUserC))));
        Assert.Equal(SyntheticUserC, SinfMetadataReader.TryReadUserId(zeroThenValid));

        // Only zero -> null
        Assert.Null(SinfMetadataReader.TryReadUserId(BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0)))));

        // Too short / empty / > 64 KB -> null
        Assert.Null(SinfMetadataReader.TryReadUserId(Array.Empty<byte>()));
        Assert.Null(SinfMetadataReader.TryReadUserId([0, 0, 0, 4]));
        Assert.Null(SinfMetadataReader.TryReadUserId(new byte[SinfMetadataReader.MaxSinfBytes + 1]));

        // Truncated user payload (< 4 bytes) -> null
        Assert.Null(SinfMetadataReader.TryReadUserId(BuildSinfAtom(BuildAtom("schi", BuildAtom("user", [1, 2, 3])))));

        // Malformed atom size < 8 (must not infinite loop)
        var badSize = new byte[] { 0, 0, 0, 4, (byte)'s', (byte)'i', (byte)'n', (byte)'f' };
        Assert.Null(SinfMetadataReader.TryReadUserId(badSize));

        // Huge atom size (must not overflow)
        var hugeSize = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, (byte)'s', (byte)'i', (byte)'n', (byte)'f' };
        Assert.Null(SinfMetadataReader.TryReadUserId(hugeSize));

        // Truncated large atom header (size32==1 with <16 bytes remaining)
        var truncLarge = new byte[] { 0, 0, 0, 1, (byte)'s', (byte)'i', (byte)'n', (byte)'f', 0, 0 };
        Assert.Null(SinfMetadataReader.TryReadUserId(truncLarge));
    }

    // ── IpaDeepReader ──────────────────────────────────────────────────────

    [Fact]
    public void IpaDeepReader_PrefersExecutableSinf_SkipsPlugInsAndWatch_AndFallsBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idg-sinf-ipa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Prefer <Executable>.sinf over sibling fallback and ignore PlugIns/Watch
            var ipa1 = Path.Combine(dir, "prefer.ipa");
            WriteMinimalIpa(ipa1, "Demo", new Dictionary<string, byte[]>
            {
                ["Payload/Demo.app/PlugIns/Ext.appex/SC_Info/Ext.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0x11111111u))),
                ["Payload/Demo.app/Watch/W.app/SC_Info/W.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0x22222222u))),
                ["Payload/Demo.app/SC_Info/Other.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(SyntheticUserB))),
                ["Payload/Demo.app/SC_Info/Demo.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(SyntheticUserA))),
            });
            var r1 = IpaDeepReader.Read(ipa1);
            Assert.Null(r1.Error);
            Assert.Equal(SyntheticUserA, r1.SinfUserId);

            // 2. Fallback to first valid *.sinf under main app SC_Info/ when Demo.sinf is absent
            var ipa2 = Path.Combine(dir, "fallback.ipa");
            WriteMinimalIpa(ipa2, "Demo", new Dictionary<string, byte[]>
            {
                ["Payload/Demo.app/PlugIns/Ext.appex/SC_Info/Ext.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0x11111111u))),
                ["Payload/Demo.app/SC_Info/Bad.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0))),
                ["Payload/Demo.app/SC_Info/Fallback.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(SyntheticUserB))),
            });
            var r2 = IpaDeepReader.Read(ipa2);
            Assert.Null(r2.Error);
            Assert.Equal(SyntheticUserB, r2.SinfUserId);

            // 3. Only PlugIns/Watch sinf -> null
            var ipa3 = Path.Combine(dir, "nested-only.ipa");
            WriteMinimalIpa(ipa3, "Demo", new Dictionary<string, byte[]>
            {
                ["Payload/Demo.app/PlugIns/Ext.appex/SC_Info/Ext.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0x11111111u))),
                ["Payload/Demo.app/Watch/W.app/SC_Info/W.sinf"] = BuildSinfAtom(BuildAtom("schi", BuildUserAtom(0x22222222u))),
            });
            var r3 = IpaDeepReader.Read(ipa3);
            Assert.Null(r3.Error);
            Assert.Null(r3.SinfUserId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ── AppleIdVault ───────────────────────────────────────────────────────

    [Fact]
    public void AppleIdVault_LegacyJsonCompat_MyDsids_AutoAssociation_AndAddPackageAccount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idg-vault-sinf-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Legacy JSON without sinfUserId and without myDsids
            var legacyJson = """
                {
                  "version": 1,
                  "myAppleIds": ["me@example.com"],
                  "packageMeta": {
                    "10": { "appleId": "me@example.com", "purchaseDate": "2015-01-01T00:00:00Z" }
                  }
                }
                """;
            var vaultPath = Path.Combine(dir, AppleIdVault.FileName);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(vaultPath, Encoding.UTF8.GetBytes(legacyJson));

            var vault = new AppleIdVault(dir, protect: static b => b, unprotect: static b => b);
            vault.Load();
            Assert.False(vault.DecryptFailed);
            Assert.Equal(["me@example.com"], vault.GetMyAppleIds());
            Assert.Empty(vault.GetMyDsids());
            Assert.Null(vault.GetPackageMeta(10)?.SinfUserId);

            // DSID parsing
            Assert.True(AppleIdVault.TryParseDsid("305419896", out var decParsed));
            Assert.Equal(SyntheticUserA, decParsed);
            Assert.True(AppleIdVault.TryParseDsid("0x12345678", out var hexParsed));
            Assert.Equal(SyntheticUserA, hexParsed);
            Assert.False(AppleIdVault.TryParseDsid("0", out _));
            Assert.False(AppleIdVault.TryParseDsid("0x0", out _));
            Assert.False(AppleIdVault.TryParseDsid("-1", out _));
            Assert.False(AppleIdVault.TryParseDsid("not-a-number", out _));

            // Add package metadata with sinfUserId (independent field)
            vault.SetPackageMeta(1, "me@example.com", null, SyntheticUserA);
            vault.SetPackageMeta(2, null, null, SyntheticUserA); // sinf-only, auto-linked via pkg 1
            vault.SetPackageMeta(3, null, null, SyntheticUserB); // sinf-only, manual candidate
            vault.SetPackageMeta(4, "other@example.com", null, SyntheticUserC);
            vault.SetPackageMeta(5, "buyer@example.com", null, 0x00004242u);
            vault.SetDeviceMeta("00008020000000000000000000000001", "com.example.dev", "me@example.com", null, 0x00009999u);

            // Zero normalized to null
            vault.SetPackageMeta(9, null, null, 0);
            Assert.Null(vault.GetPackageMeta(9));

            // Auto-associated DSIDs derived cleanly from PackageMeta + DeviceMeta without entering manual list
            Assert.Empty(vault.GetMyDsids());
            Assert.Equal([0x00009999u, SyntheticUserA], vault.GetAutoAssociatedDsids());
            Assert.Equal([0x00009999u, SyntheticUserA], vault.GetAllMyEffectiveDsids());

            // AddPackageAccountToMyVault:
            // - pkg 3 (sinf-only) -> adds to manual MyDsids
            Assert.True(vault.AddPackageAccountToMyVault(3, out var k3));
            Assert.Equal(VaultAddAccountKind.AddedDsid, k3);
            Assert.Equal([SyntheticUserB], vault.GetMyDsids());
            Assert.False(vault.AddPackageAccountToMyVault(3, out var k3Again));
            Assert.Equal(VaultAddAccountKind.AlreadyMine, k3Again);

            // - pkg 5 (email + sinf) -> adds email to MyAppleIds, auto-associates sinf (does NOT add to manual MyDsids)
            Assert.True(vault.AddPackageAccountToMyVault(5, out var k5));
            Assert.Equal(VaultAddAccountKind.AddedAppleIdAndAutoDsid, k5);
            Assert.Contains("buyer@example.com", vault.GetMyAppleIds());
            Assert.DoesNotContain(0x00004242u, vault.GetMyDsids());
            Assert.Contains(0x00004242u, vault.GetAutoAssociatedDsids());

            // - pkg 999 (missing) -> None
            Assert.False(vault.AddPackageAccountToMyVault(999, out var kMissing));
            Assert.Equal(VaultAddAccountKind.None, kMissing);

            // Filter snapshot 3-way partition
            var snap = vault.BuildFilterSnapshot();
            Assert.True(snap.HasAnyMyIdentity);
            Assert.Equal(PurchaserAccountState.MyAccount, snap.ClassifyPackage(1));
            Assert.Equal(PurchaserAccountState.MyAccount, snap.ClassifyPackage(2)); // auto-linked sinf
            Assert.Equal(PurchaserAccountState.MyAccount, snap.ClassifyPackage(3)); // manual sinf
            Assert.Equal(PurchaserAccountState.OtherAccount, snap.ClassifyPackage(4));
            Assert.Equal(PurchaserAccountState.MyAccount, snap.ClassifyPackage(5)); // added email
            Assert.Equal(PurchaserAccountState.NoRecord, snap.ClassifyPackage(6));

            // Manual DSID CRUD
            Assert.True(vault.AddMyDsid(0x00001234u));
            Assert.False(vault.AddMyDsid(0x00001234u));
            Assert.True(vault.RemoveMyDsid(SyntheticUserB));
            Assert.Equal([0x00001234u], vault.GetMyDsids());
            Assert.Equal(1, vault.ClearMyDsids());
            Assert.Empty(vault.GetMyDsids());

            // DecryptFailed blocks AddPackageAccountToMyVault and refuses to overwrite disk on SaveIfDirty
            byte[] originalCipher = [1, 2, 3];
            File.WriteAllBytes(vaultPath, originalCipher);
            var broken = new AppleIdVault(dir, protect: static b => b, unprotect: static _ => throw new InvalidOperationException("bad"));
            broken.Load();
            Assert.True(broken.DecryptFailed);
            Assert.False(broken.AddPackageAccountToMyVault(1, out var kBroken));
            Assert.Equal(VaultAddAccountKind.DecryptFailed, kBroken);
            broken.SetMyAppleIds(["me@example.com"]);
            broken.SetMyDsids([0x00001234u]);
            Assert.False(broken.SaveIfDirty());
            Assert.False(broken.SaveIfDirty(force: true));
            Assert.True(broken.DecryptFailed);
            Assert.Equal(originalCipher, File.ReadAllBytes(vaultPath));

            // Snapshot Version remains strictly monotonic when cleared back to empty state
            var monotonic = new AppleIdVault(dir + "-mono", protect: static b => b, unprotect: static b => b);
            Assert.Equal(0, monotonic.BuildFilterSnapshot().Version);
            monotonic.AddMyDsid(0x00005678u);
            var v1 = monotonic.BuildFilterSnapshot().Version;
            Assert.True(v1 > 0);
            Assert.Equal(1, monotonic.ClearMyDsids());
            var v2 = monotonic.BuildFilterSnapshot().Version;
            Assert.True(v2 > v1);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ── SearchScope & AdvancedFilter ───────────────────────────────────────

    [Fact]
    public void SearchScope_PurchaserAccount_DefaultsFalse_AndMatchesEmailAndSinf()
    {
        var defaultScope = new SearchScope();
        Assert.False(defaultScope.IsPurchaserAccount);
        Assert.False(SearchScope.Parse(null).IsPurchaserAccount);
        Assert.False(SearchScope.Parse("name,bundleId,fileName").IsPurchaserAccount);

        var scope = new SearchScope { IsName = false, IsBundleId = false, IsFileName = false, IsPurchaserAccount = true };
        var encoded = scope.Format();
        Assert.Equal("purchaserAccount", encoded);
        var decoded = SearchScope.Parse(encoded);
        Assert.True(decoded.IsPurchaserAccount);
        Assert.False(decoded.IsName);

        var dir = Path.Combine(Path.GetTempPath(), "idg-search-vault-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vault = new AppleIdVault(dir, protect: static b => b, unprotect: static b => b);
            vault.SetMyAppleIds(["me@example.com"]);
            vault.SetPackageMeta(1, "Me@Example.com", null, SyntheticUserA);
            vault.SetPackageMeta(2, null, null, SyntheticUserB);
            vault.SetPackageMeta(3, "other@example.com", null, null);

            var view = new LibraryView
            {
                BundleMode = LibraryBundleDisplayMode.Off,
                VaultSnapshotProvider = () => vault.BuildFilterSnapshot(),
                Scope = scope,
            };
            view.ReplaceAll([
                MakeRow(1, "Alpha"),
                MakeRow(2, "Beta"),
                MakeRow(3, "Gamma"),
                MakeRow(4, "Delta"),
            ]);

            // Empty query does not filter out rows
            view.SearchText = "";
            Assert.Equal(4, view.Build().Count);

            // Email contains / case-insensitive
            view.MatchMode = SearchMatchMode.Contains;
            view.SearchText = "EXAMPLE";
            Assert.Equal([1L, 3L], view.Build().Select(r => r.Id).OrderBy(x => x).ToArray());

            // Email exact
            view.MatchMode = SearchMatchMode.Exact;
            view.SearchText = "me@example.com";
            Assert.Equal([1L], view.Build().Select(r => r.Id).ToArray());

            // sinfUserId decimal exact
            view.MatchMode = SearchMatchMode.Exact;
            view.SearchText = SyntheticUserB.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal([2L], view.Build().Select(r => r.Id).ToArray());

            // sinfUserId hex exact
            view.MatchMode = SearchMatchMode.Exact;
            view.SearchText = "0x12345678";
            Assert.Equal([1L], view.Build().Select(r => r.Id).ToArray());

            // sinfUserId prefix
            view.MatchMode = SearchMatchMode.Prefix;
            view.SearchText = "0x00AB";
            Assert.Equal([2L], view.Build().Select(r => r.Id).ToArray());

            // When PurchaserAccount is NOT checked, email does not match
            view.Scope = new SearchScope { IsName = true, IsBundleId = false, IsFileName = false, IsPurchaserAccount = false };
            view.MatchMode = SearchMatchMode.Contains;
            view.SearchText = "me@example.com";
            Assert.Empty(view.Build());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AdvancedFilter_PurchaserAccountState_ThreeStateAndEnumCompatibility()
    {
        // Enum appended at the end so prior numeric values stay stable
        Assert.Equal(13, (int)AdvancedFilterColumn.ScanRoot);
        Assert.Equal(14, (int)AdvancedFilterColumn.PurchaserAccountState);

        var dir = Path.Combine(Path.GetTempPath(), "idg-filter-vault-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vault = new AppleIdVault(dir, protect: static b => b, unprotect: static b => b);
            vault.SetMyAppleIds(["me@example.com"]);
            vault.SetMyDsids([SyntheticUserB]);
            vault.SetPackageMeta(1, "me@example.com", null, SyntheticUserA);
            vault.SetPackageMeta(2, null, null, SyntheticUserB);
            vault.SetPackageMeta(3, "other@example.com", null, SyntheticUserC);

            var filter = new AdvancedFilterState
            {
                Enabled = true,
                Groups =
                [
                    new AdvancedFilterGroup
                    {
                        Join = FilterJoin.And,
                        Conditions =
                        [
                            new AdvancedFilterCondition
                            {
                                Column = AdvancedFilterColumn.PurchaserAccountState,
                                Enabled = true,
                                Selected = [PurchaserAccountStateCodec.MyAccountKey],
                            }
                        ]
                    }
                ]
            };

            // JSON round-trip
            var json = AdvancedFilterCodec.Serialize(filter);
            var roundTripped = AdvancedFilterCodec.Parse(json);
            Assert.Equal(AdvancedFilterColumn.PurchaserAccountState, roundTripped.Groups[0].Conditions[0].Column);

            var view = new LibraryView
            {
                BundleMode = LibraryBundleDisplayMode.Off,
                VaultSnapshotProvider = () => vault.BuildFilterSnapshot(),
                AdvancedFilter = roundTripped,
            };
            view.ReplaceAll([
                MakeRow(1, "MineEmail"),
                MakeRow(2, "MineDsid"),
                MakeRow(3, "Other"),
                MakeRow(4, "NoRec"),
            ]);

            Assert.Equal([1L, 2L], view.Build().Select(r => r.Id).OrderBy(x => x).ToArray());

            // OtherAccount
            roundTripped.Groups[0].Conditions[0].Selected = [PurchaserAccountStateCodec.OtherAccountKey];
            roundTripped.Touch();
            Assert.Equal([3L], view.Build().Select(r => r.Id).ToArray());

            // NoRecord
            roundTripped.Groups[0].Conditions[0].Selected = [PurchaserAccountStateCodec.NoRecordKey];
            roundTripped.Touch();
            Assert.Equal([4L], view.Build().Select(r => r.Id).ToArray());

            // Multi-select: MyAccount + NoRecord
            roundTripped.Groups[0].Conditions[0].Selected = [PurchaserAccountStateCodec.MyAccountKey, PurchaserAccountStateCodec.NoRecordKey];
            roundTripped.Touch();
            Assert.Equal([1L, 2L, 4L], view.Build().Select(r => r.Id).OrderBy(x => x).ToArray());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static PackageRow MakeRow(long id, string name) => new()
    {
        Id = id,
        ScanRootId = 1,
        FilePath = $@"C:\lib\{name}.ipa",
        FileName = name + ".ipa",
        DisplayName = name,
        BundleId = $"com.example.{name.ToLowerInvariant()}",
        Version = "1.0",
        MinOs = "6.0",
        ParseState = ParseStates.Ok,
        ExistsFlag = true,
        AppSize = 1024,
        FileSize = 512,
    };

    private static byte[] UInt32BeBytes(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    private static byte[] BuildUserAtom(uint userId) => BuildAtom("user", UInt32BeBytes(userId));

    private static byte[] BuildSinfAtom(params byte[][] children) => BuildAtom("sinf", Concat(children));

    private static byte[] BuildAtom(string fourCc, params byte[][] payloads)
    {
        var body = Concat(payloads);
        var result = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)result.Length);
        Encoding.ASCII.GetBytes(fourCc, result.AsSpan(4, 4));
        body.CopyTo(result, 8);
        return result;
    }

    private static byte[] BuildLargeAtom(string fourCc, byte[] body)
    {
        var result = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), 1);
        Encoding.ASCII.GetBytes(fourCc, result.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(8, 8), (ulong)result.Length);
        body.CopyTo(result, 16);
        return result;
    }

    private static byte[] BuildZeroSizeAtom(string fourCc, byte[] body)
    {
        var result = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), 0);
        Encoding.ASCII.GetBytes(fourCc, result.AsSpan(4, 4));
        body.CopyTo(result, 8);
        return result;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var len = parts.Sum(p => p.Length);
        var buf = new byte[len];
        var pos = 0;
        foreach (var p in parts)
        {
            p.CopyTo(buf, pos);
            pos += p.Length;
        }
        return buf;
    }

    private static void WriteMinimalIpa(string path, string executable, IDictionary<string, byte[]> extraEntries)
    {
        var plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
            <key>CFBundleIdentifier</key><string>com.example.sinftest</string>
            <key>CFBundleVersion</key><string>1</string>
            <key>CFBundleShortVersionString</key><string>1.0</string>
            <key>CFBundleDisplayName</key><string>Sinf Test</string>
            <key>CFBundleExecutable</key><string>{executable}</string>
            <key>MinimumOSVersion</key><string>6.0</string>
            </dict></plist>
            """;

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(zip, $"Payload/{executable}.app/Info.plist", Encoding.UTF8.GetBytes(plist));
        foreach (var kv in extraEntries)
            WriteZipEntry(zip, kv.Key, kv.Value);
    }

    [Fact]
    public void AppTheme_ResolveThemeBrush_ReturnsOpaqueGreenForSuccessText_AndOpaqueForAllUsedKeys()
    {
        string[] usedKeys =
        [
            IdeviceGui.Views.AppTheme.TextPrimaryBrushKey,
            IdeviceGui.Views.AppTheme.TextMutedBrushKey,
            IdeviceGui.Views.AppTheme.SurfaceCardBrushKey,
            IdeviceGui.Views.AppTheme.BorderBrushKey,
            IdeviceGui.Views.AppTheme.MissingRowBrushKey,
            IdeviceGui.Views.AppTheme.ArmedRowBrushKey,
            IdeviceGui.Views.AppTheme.ArmedTextBrushKey,
            IdeviceGui.Views.AppTheme.InstalledRowBrushKey,
            IdeviceGui.Views.AppTheme.FailedRowBrushKey,
            IdeviceGui.Views.AppTheme.InstallWaitingRowBrushKey,
            IdeviceGui.Views.AppTheme.InstallActiveRowBrushKey,
            IdeviceGui.Views.AppTheme.PausedRowBrushKey,
            IdeviceGui.Views.AppTheme.ErrorTextBrushKey,
            IdeviceGui.Views.AppTheme.SuccessTextBrushKey,
        ];

        foreach (var key in usedKeys)
        {
            var brush = IdeviceGui.Views.AppTheme.ResolveThemeBrush(key);
            Assert.Equal(255, brush.Color.A);
        }

        var success = IdeviceGui.Views.AppTheme.ResolveThemeBrush(IdeviceGui.Views.AppTheme.SuccessTextBrushKey);
        Assert.True(success.Color.G > success.Color.R && success.Color.G > success.Color.B);
    }

    private static void WriteZipEntry(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }
}
