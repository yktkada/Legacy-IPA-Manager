using System.Globalization;
using IdeviceGui.Resources;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>「已适配」= 至少支持当前设备屏幕档位；Universal 按设备侧判断。</summary>
public sealed class DeviceAdaptationAtLeastTests
{
    [Fact]
    public void 更高档App_适配低档设备()
    {
        Assert.True(DeviceAdaptation.IsAdapted("4.7\"/5.5\"", ScreenTier.Retina35));
        Assert.True(DeviceAdaptation.IsAdapted("4\"", ScreenTier.Retina35));
        Assert.False(DeviceAdaptation.IsAdapted("3.5\"", ScreenTier.Screen4));
    }

    [Fact]
    public void 只适配一侧时_按设备类型判断()
    {
        Assert.True(DeviceAdaptation.IsAdapted("4\" + iPad Retina", ScreenTier.Screen4));
        Assert.True(DeviceAdaptation.IsAdapted("4\" + iPad Retina", ScreenTier.Ipad));
        Assert.True(DeviceAdaptation.IsAdapted("4\" + iPad Retina", ScreenTier.IpadRetina));
        Assert.False(DeviceAdaptation.IsAdapted("3.5\" + iPad", ScreenTier.Screen4));
        Assert.False(DeviceAdaptation.IsAdapted("unknown", ScreenTier.Retina35));
        Assert.False(DeviceAdaptation.IsAdapted("iPad", ScreenTier.Screen4));
    }
}

/// <summary>兼容性下拉框三种模式（2026-11-05）。</summary>
public sealed class DeviceCompatModeTests
{
    private static LibraryRow Row(string minOs, string familyText, string rawFamily = "iPhone")
    {
        var row = new LibraryRow { Id = 1 };
        row.UpdateFrom(new PackageRow
        {
            Id = 1,
            FilePath = @"C:\a.ipa",
            FileName = "a.ipa",
            DisplayName = "A",
            DeviceFamily = rawFamily,
            MinOs = minOs,
        });
        // UpdateFrom 的显示串来自证据；这里直接覆盖做纯判定
        row.DeviceFamilyText = familyText;
        return row;
    }

    [Fact]
    public void Off_总是放行()
    {
        Assert.True(DeviceCompat.Pass(Row("9.0", "3.5\""), CompatFilterMode.Off, "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 可安装_只看族与MinOs()
    {
        Assert.True(DeviceCompat.Pass(Row("4.0", "3.5\""), CompatFilterMode.Installable, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(DeviceCompat.Pass(Row("9.0", "3.5\""), CompatFilterMode.Installable, "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 已适配_还要求屏幕档位至少支持()
    {
        Assert.True(DeviceCompat.Pass(Row("4.0", "4.7\"/5.5\""), CompatFilterMode.Adapted, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(DeviceCompat.Pass(Row("4.0", "3.5\""), CompatFilterMode.Adapted, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.True(DeviceCompat.Pass(Row("4.0", "4\" + iPad Retina", "Universal"), CompatFilterMode.Adapted, "iPad3,1", "6.1.3", null));
    }

    [Fact]
    public void 缺MinOs或设备信息放行()
    {
        Assert.True(DeviceCompat.Pass(Row("", "4.7\"/5.5\""), CompatFilterMode.Adapted, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.True(DeviceCompat.Pass(Row("4.0", "3.5\""), CompatFilterMode.Adapted, null, null, null));
    }
}

/// <summary>高级筛选核心逻辑（2026-11-05）：组内 AND/OR、组间 AND、文本/版本/MB/多选。</summary>
public sealed class AdvancedFilterTests
{
    private static LibraryRow Row(string name = "Game", string bundle = "com.test.game", string version = "1.2.3",
        string minOs = "4.0", long appSize = 100L * 1024 * 1024, string family = "iPhone", string arch = "v7")
    {
        var row = new LibraryRow { Id = 1 };
        row.UpdateFrom(new PackageRow
        {
            Id = 1,
            FilePath = $@"C:\{bundle}.ipa",
            FileName = bundle + ".ipa",
            DisplayName = name,
            BundleId = bundle,
            Version = version,
            MinOs = minOs,
            Arch = arch,
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
            AppSize = appSize,
        });
        row.DeviceFamilyText = family;
        return row;
    }

    [Fact]
    public void 组内AND_组间AND()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Name, Text = "Game", TextMode = TextFilterMode.Contains },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Version, Min = "1.0", Max = "2.0" },
                    },
                },
            },
        };
        Assert.True(state.Matches(Row(), "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(state.Matches(Row(name: "Other"), "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 组内OR_组间AND()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.Or,
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Name, Text = "Game", TextMode = TextFilterMode.Contains },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.BundleId, Text = "com.test", TextMode = TextFilterMode.Contains },
                    },
                },
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions = { new AdvancedFilterCondition { Column = AdvancedFilterColumn.AppSizeMb, Min = "50", Max = "200" } },
                },
            },
        };
        Assert.True(state.Matches(Row(name: "Other", bundle: "com.test.app"), "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(state.Matches(Row(appSize: 10L * 1024 * 1024), "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 设备族两侧拼接_UniversalRetina等价()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Conditions =
                    {
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.DeviceFamily,
                            PhoneSide = "4.7\"/5.5\"",
                            PadSide = "iPad Retina",
                        },
                    },
                },
            },
        };
        Assert.True(state.Matches(Row(family: "Universal Retina"), "iPhone5,2", "8.1.2", "N42AP"));
        Assert.True(state.Matches(Row(family: "4.7\"/5.5\" + iPad Retina"), "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 多选值与精确包含()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Arch, Selected = { "v7", "arm64" } },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Name, Text = "Game", TextMode = TextFilterMode.Exact },
                    },
                },
            },
        };
        Assert.True(state.Matches(Row(), "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(state.Matches(Row(name: "Game2"), "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void JSON往返()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.Or,
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Version, Min = "1.0", Max = "2.0" },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Arch, Selected = { "v7" } },
                    },
                },
            },
        };
        var copy = AdvancedFilterCodec.Parse(AdvancedFilterCodec.Serialize(state));
        Assert.True(copy.Enabled);
        Assert.Single(copy.Groups);
        Assert.Equal(FilterJoin.Or, copy.Groups[0].Join);
        Assert.Equal(2, copy.Groups[0].Conditions.Count);
    }
    [Fact]
    public void R文案下_设备族条件与适配判定一致()
    {
        // R 形态与 Retina 形态必须语义等价（审查报告 P1）
        Assert.True(DeviceAdaptation.IsAdapted("iPad R", ScreenTier.IpadRetina));
        Assert.True(DeviceAdaptation.IsAdapted("Universal R", ScreenTier.Screen47));
        Assert.True(DeviceAdaptation.IsAdapted("Universal R", ScreenTier.IpadRetina));
        Assert.True(DeviceAdaptation.IsAdapted("4\" + iPad R", ScreenTier.Screen4));
        Assert.True(DeviceAdaptation.IsAdapted("4\" + iPad R", ScreenTier.IpadRetina));
        Assert.Equal("iPad Retina", DeviceAdaptation.NormalizeDisplay("iPad R"));

        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Conditions =
                    {
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.DeviceFamily,
                            PadSide = "iPad Retina",
                        },
                    },
                },
            },
        };
        Assert.True(state.Matches(Row(family: "iPad R"), "iPhone5,2", "8.1.2", "N42AP"));

        var universalState = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Conditions =
                    {
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.DeviceFamily,
                            PhoneSide = "4.7\"/5.5\"",
                            PadSide = "iPad Retina",
                        },
                    },
                },
            },
        };
        Assert.True(universalState.Matches(Row(family: "Universal R"), "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 来源条件_按显示标签匹配()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Conditions =
                    {
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.Origin,
                            Selected = { "已重签名" },
                        },
                    },
                },
            },
        };
        var resigned = Row();
        resigned.OriginKind = "resigned";
        var decrypted = Row();
        decrypted.OriginKind = "decrypted";
        Assert.True(state.Matches(resigned, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(state.Matches(decrypted, "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 英文模式下_来源架构状态筛选仍按规范键一致匹配()
    {
        using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("en"));

        var resignedNormal = Row(arch: "armv7");
        resignedNormal.OriginKind = PackageOrigin.Resigned;
        Assert.Equal("Re-signed", resignedNormal.OriginText);
        Assert.Equal("已重签名", resignedNormal.OriginFilterKey);
        Assert.Equal("v7", resignedNormal.ArchFilterKey);
        Assert.Equal("Normal", resignedNormal.StateText);
        Assert.Equal("正常", resignedNormal.StateFilterKey);

        var missingRow = Row(arch: "arm64");
        missingRow.OriginKind = PackageOrigin.Decrypted;
        missingRow.ExistsFlag = false;
        Assert.Equal("Missing File", missingRow.StateText);
        Assert.Equal("文件缺失", missingRow.StateFilterKey);

        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Origin, Selected = { "已重签名" } },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Arch, Selected = { "v7" } },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.State, Selected = { "正常" } },
                    },
                },
            },
        };

        Assert.True(state.Matches(resignedNormal, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(state.Matches(missingRow, "iPhone5,2", "8.1.2", "N42AP"));

        var missingFilter = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.State, Selected = { "文件缺失" } },
                    },
                },
            },
        };

        Assert.True(missingFilter.Matches(missingRow, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(missingFilter.Matches(resignedNormal, "iPhone5,2", "8.1.2", "N42AP"));
    }

    [Fact]
    public void 筛选拆分为来源凭证与加密状态两个正交维度_且兼容旧键与英文模式()
    {
        using var _zhScope = Strings.UseCultureScope(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"));
        var originOpts = IdeviceGui.Views.AdvancedFilterWindow.GetOriginOptions();
        Assert.Equal(3, originOpts.Length);
        Assert.Equal("原始", originOpts.Single(o => o.Value == "原始 App Store").Label);
        Assert.Equal("重签名", originOpts.Single(o => o.Value == "已重签名").Label);
        Assert.Equal("无凭证", originOpts.Single(o => o.Value == "已解密").Label);

        var cryptOpts = IdeviceGui.Views.AdvancedFilterWindow.GetCryptStatusOptions();
        Assert.Equal(6, cryptOpts.Length);
        Assert.Equal("加密", cryptOpts.Single(o => o.Value == "加密").Label);
        Assert.Equal("仅32位解密", cryptOpts.Single(o => o.Value == "仅32位解密").Label);
        Assert.Equal("仅64位解密", cryptOpts.Single(o => o.Value == "仅64位解密").Label);
        Assert.Equal("部分加密", cryptOpts.Single(o => o.Value == "部分加密").Label);
        Assert.Equal("已解密", cryptOpts.Single(o => o.Value == "已解密").Label);
        Assert.Equal("未加密", cryptOpts.Single(o => o.Value == "未加密").Label);

        // 同步文案校验：解压占用 & 同 ID 子菜单去重
        Assert.Equal("解压占用", Strings.Main_Column_AppSize);
        Assert.Equal("解压占用", Strings.Settings_Queue_ColInstalledSize);
        Assert.Equal("折叠", Strings.Main_Library_BundleModeCollapsed);
        Assert.Equal("相邻", Strings.Main_Library_BundleModeAdjacent);
        Assert.Equal("关", Strings.Main_Library_BundleModeOff);

        var rowEncryptedOriginal = Row();
        rowEncryptedOriginal.OriginKind = PackageOrigin.Original;
        rowEncryptedOriginal.CryptState = new IdeviceShared.MachOCryptInfo(IdeviceShared.MachOCryptState.Encrypted, "armv7:1").ToProtocolToken();
        rowEncryptedOriginal.CryptDetail = "armv7:1";

        var rowDecrypted32 = Row();
        rowDecrypted32.OriginKind = PackageOrigin.Resigned;
        rowDecrypted32.CryptState = new IdeviceShared.MachOCryptInfo(IdeviceShared.MachOCryptState.Mixed, "armv7:0,arm64:1").ToProtocolToken();
        rowDecrypted32.CryptDetail = "armv7:0,arm64:1";

        var rowDecrypted64 = Row();
        rowDecrypted64.OriginKind = PackageOrigin.Decrypted;
        rowDecrypted64.CryptState = new IdeviceShared.MachOCryptInfo(IdeviceShared.MachOCryptState.Mixed, "armv7:1,arm64:0").ToProtocolToken();
        rowDecrypted64.CryptDetail = "armv7:1,arm64:0";

        var rowUnencrypted = Row();
        rowUnencrypted.OriginKind = PackageOrigin.Decrypted;
        rowUnencrypted.CryptState = new IdeviceShared.MachOCryptInfo(IdeviceShared.MachOCryptState.Unencrypted, "armv7:none").ToProtocolToken();
        rowUnencrypted.CryptDetail = "armv7:none";

        var rowDecryptedOnly = Row();
        rowDecryptedOnly.OriginKind = PackageOrigin.Decrypted;
        rowDecryptedOnly.CryptState = new IdeviceShared.MachOCryptInfo(IdeviceShared.MachOCryptState.Decrypted, "armv7:0").ToProtocolToken();
        rowDecryptedOnly.CryptDetail = "armv7:0";

        // 维度 1（来源凭证）内部互斥，不混入加密状态
        Assert.True(rowEncryptedOriginal.MatchesOriginFilter(["原始 App Store"]));
        Assert.False(rowEncryptedOriginal.MatchesOriginFilter(["已重签名"]));
        Assert.False(rowEncryptedOriginal.MatchesOriginFilter(["加密"]));

        Assert.True(rowDecrypted32.MatchesOriginFilter(["已重签名"]));
        Assert.False(rowDecrypted32.MatchesOriginFilter(["原始 App Store"]));

        Assert.True(rowDecrypted64.MatchesOriginFilter(["已解密"])); // 无凭证
        Assert.True(rowUnencrypted.MatchesOriginFilter(["已解密"])); // 无凭证
        Assert.True(rowDecryptedOnly.MatchesOriginFilter(["已解密"]));

        // 维度 2（加密状态）内部互斥，可与凭证正交组合
        Assert.True(rowEncryptedOriginal.MatchesCryptStatusFilter(["加密"]));
        Assert.False(rowEncryptedOriginal.MatchesCryptStatusFilter(["已解密"]));

        Assert.True(rowDecrypted32.MatchesCryptStatusFilter(["仅32位解密"]));
        Assert.False(rowDecrypted32.MatchesCryptStatusFilter(["仅64位解密"]));

        Assert.True(rowDecrypted64.MatchesCryptStatusFilter(["仅64位解密"]));
        Assert.False(rowDecrypted64.MatchesCryptStatusFilter(["已解密"]));

        Assert.True(rowUnencrypted.MatchesCryptStatusFilter(["未加密"]));
        Assert.False(rowUnencrypted.MatchesCryptStatusFilter(["已解密"]));

        Assert.True(rowDecryptedOnly.MatchesCryptStatusFilter(["已解密"]));

        // 组合筛选：重签名 + 仅32位解密
        // 主开关独立于快捷条件编辑，必须显式开启才参与匹配。
        var combo = new AdvancedFilterState { Enabled = true };
        Assert.True(combo.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已重签名", true));
        Assert.True(combo.ToggleQuickSelected(AdvancedFilterColumn.CryptStatus, "仅32位解密", true));
        Assert.True(combo.Matches(rowDecrypted32, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(combo.Matches(rowEncryptedOriginal, "iPhone5,2", "8.1.2", "N42AP"));
        Assert.False(combo.Matches(rowDecrypted64, "iPhone5,2", "8.1.2", "N42AP"));

        using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("en"));
        Assert.Equal("Unpacked Size", Strings.Main_Column_AppSize);
        Assert.Equal("Unpacked Size", Strings.Settings_Queue_ColInstalledSize);
        Assert.Equal("Collapsed", Strings.Main_Library_BundleModeCollapsed);
        Assert.Equal("Adjacent", Strings.Main_Library_BundleModeAdjacent);
        Assert.Equal("Off", Strings.Main_Library_BundleModeOff);
        Assert.Equal("No Credential", IdeviceGui.Views.AdvancedFilterWindow.GetOriginOptions().Single(o => o.Value == "已解密").Label);
        Assert.True(rowDecrypted32.MatchesCryptStatusFilter(["仅32位解密"]));
        Assert.True(rowDecrypted64.MatchesCryptStatusFilter(["仅64位解密"]));
        Assert.True(rowUnencrypted.MatchesCryptStatusFilter(["未加密"]));
    }

}
