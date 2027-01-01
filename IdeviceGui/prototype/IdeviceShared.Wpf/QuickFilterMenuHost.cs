using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace IdeviceShared;

/// <summary>快捷筛选单选菜单项描述。</summary>
public sealed record QuickFilterOption<TValue>(TValue Value, string Label);

/// <summary>快捷筛选大小区间预设描述。</summary>
public sealed record QuickFilterSizePreset(string Label, string Min, string Max, bool MaxExclusive);

/// <summary>
/// 全仓三端（主程序 / IdeviceIndex / CyDownloadRefresh）共用的快捷筛选菜单与公共右键菜单片段构建器。
/// 保证菜单结构、助记键、跨组锁定置灰、大小自定义回车提交及激活态提示完全一致。
/// </summary>
public static class QuickFilterMenuHost
{
    public static void OpenAt(Button target, ContextMenu menu, Action? onClosed = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(menu);
        if (onClosed is not null)
            menu.Closed += (_, _) => onClosed();
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    public static void FinalizeMenu(ContextMenu menu, Action<ContextMenu>? applyIcons = null, bool attachShortcuts = true)
    {
        ArgumentNullException.ThrowIfNull(menu);
        if (attachShortcuts)
        {
            ContextMenuShortcutHelper.Attach(menu);
            ContextMenuShortcutHelper.NormalizeSeparators(menu);
            applyIcons?.Invoke(menu);
        }
        else
        {
            // 仅用于纯菜单（如设备页签右键菜单）时不挂 A–Z 助记键、不套图标，只规整分隔线
            ContextMenuShortcutHelper.NormalizeSeparators(menu);
        }
    }

    public static MenuItem AddSingleChoiceSubmenu<TValue>(
        ItemsControl parent,
        string header,
        string? toolTip,
        string? tag,
        IReadOnlyList<QuickFilterOption<TValue>> options,
        TValue currentValue,
        Action<TValue> onSelected,
        bool isActive = false)
    {
        var submenu = new MenuItem
        {
            Header = isActive ? $"{header} ●" : header,
            ToolTip = toolTip,
            Tag = tag,
        };
        var comparer = EqualityComparer<TValue>.Default;
        foreach (var opt in options)
        {
            var captured = opt.Value;
            var item = new MenuItem
            {
                Header = opt.Label,
                IsCheckable = true,
                IsChecked = comparer.Equals(currentValue, captured),
            };
            item.Click += (_, _) => onSelected(captured);
            submenu.Items.Add(item);
        }
        parent.Items.Add(submenu);
        return submenu;
    }

    public static MenuItem AddMultiChoiceSubmenu(
        ItemsControl parent,
        string header,
        string? tag,
        IReadOnlyList<(string Value, string Label)> options,
        IReadOnlyCollection<string> selected,
        bool lockedInOtherGroup,
        string lockedSuffix,
        Func<string, bool, int?> onToggle,
        StringComparer? comparer = null)
    {
        if (lockedInOtherGroup)
        {
            var locked = new MenuItem
            {
                Header = $"{header} ({lockedSuffix})",
                IsEnabled = false,
                Tag = tag,
            };
            parent.Items.Add(locked);
            return locked;
        }

        var cmp = comparer ?? StringComparer.OrdinalIgnoreCase;
        var selectedSet = new HashSet<string>(selected, cmp);
        var submenu = new MenuItem
        {
            Header = selectedSet.Count > 0 ? $"{header} ({selectedSet.Count})" : header,
            Tag = tag,
        };

        foreach (var (value, label) in options)
        {
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = selectedSet.Contains(value),
                StaysOpenOnClick = true,
            };
            item.Click += (_, _) =>
            {
                var updatedCount = onToggle(value, item.IsChecked);
                if (!updatedCount.HasValue)
                {
                    item.IsChecked = !item.IsChecked;
                    return;
                }
                submenu.Header = updatedCount.Value > 0 ? $"{header} ({updatedCount.Value})" : header;
            };
            submenu.Items.Add(item);
        }

        parent.Items.Add(submenu);
        return submenu;
    }

    public static MenuItem AddSizeRangeSubmenu(
        ContextMenu rootMenu,
        string header,
        string? tag,
        IReadOnlyList<QuickFilterSizePreset> presets,
        string currentMin,
        string currentMax,
        bool currentMaxExclusive,
        bool lockedInOtherGroup,
        string lockedSuffix,
        string minHint,
        string maxHint,
        string applyText,
        Func<string, string, bool, bool> onApply)
    {
        if (lockedInOtherGroup)
        {
            var locked = new MenuItem
            {
                Header = $"{header} ({lockedSuffix})",
                IsEnabled = false,
                Tag = tag,
            };
            rootMenu.Items.Add(locked);
            return locked;
        }

        var active = !string.IsNullOrEmpty(currentMin) || !string.IsNullOrEmpty(currentMax);
        var submenu = new MenuItem
        {
            Header = active ? $"{header} ●" : header,
            Tag = tag,
        };

        foreach (var preset in presets)
        {
            var captured = preset;
            var item = new MenuItem
            {
                Header = captured.Label,
                IsCheckable = true,
                IsChecked = string.Equals(currentMin, captured.Min, StringComparison.Ordinal) &&
                            string.Equals(currentMax, captured.Max, StringComparison.Ordinal) &&
                            currentMaxExclusive == captured.MaxExclusive,
            };
            item.Click += (_, _) => onApply(captured.Min, captured.Max, captured.MaxExclusive);
            submenu.Items.Add(item);
        }

        submenu.Items.Add(new Separator());

        var minBox = new TextBox
        {
            Width = 54,
            Height = 22,
            VerticalContentAlignment = VerticalAlignment.Center,
            Text = currentMin,
            ToolTip = minHint,
        };
        var maxBox = new TextBox
        {
            Width = 54,
            Height = 22,
            VerticalContentAlignment = VerticalAlignment.Center,
            Text = currentMax,
            ToolTip = maxHint,
        };
        var applyBtn = new Button
        {
            Content = applyText,
            Height = 22,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(6, 0, 0, 0),
        };

        void CommitCustom()
        {
            if (onApply(minBox.Text, maxBox.Text, false))
                rootMenu.IsOpen = false;
        }

        applyBtn.Click += (_, _) => CommitCustom();
        void OnBoxKeyDown(object _, KeyEventArgs ke)
        {
            if (ke.Key == Key.Enter)
            {
                ke.Handled = true;
                CommitCustom();
            }
            else if (ke.Key == Key.Escape)
            {
                ke.Handled = true;
                rootMenu.IsOpen = false;
            }
        }
        minBox.PreviewKeyDown += OnBoxKeyDown;
        maxBox.PreviewKeyDown += OnBoxKeyDown;

        var customRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 2),
        };
        customRow.Children.Add(minBox);
        customRow.Children.Add(new TextBlock
        {
            Text = " – ",
            VerticalAlignment = VerticalAlignment.Center,
        });
        customRow.Children.Add(maxBox);
        customRow.Children.Add(applyBtn);

        submenu.Items.Add(new MenuItem
        {
            Header = customRow,
            StaysOpenOnClick = true,
        });

        rootMenu.Items.Add(submenu);
        return submenu;
    }

    public static void AddMasterSwitchOffNotice(ContextMenu menu, string text)
    {
        menu.Items.Add(new MenuItem
        {
            Header = text,
            IsEnabled = false,
        });
        menu.Items.Add(new Separator());
    }

    public static void AddClearAndAdvancedFooter(
        ContextMenu menu,
        string clearLabel,
        bool canClear,
        Action onClear,
        string advancedLabel,
        Action onOpenAdvanced)
    {
        var clearItem = new MenuItem
        {
            Header = clearLabel,
            Tag = ContextMenuTags.Copy,
            IsEnabled = canClear,
        };
        clearItem.Click += (_, _) => onClear();
        menu.Items.Add(clearItem);

        var openDialogItem = new MenuItem
        {
            Header = advancedLabel,
            Tag = ContextMenuTags.Refresh,
        };
        openDialogItem.Click += (_, _) => onOpenAdvanced();
        menu.Items.Add(openDialogItem);
    }

    public static void UpdateFilterButtonIndicator(
        Button button,
        string baseLabel,
        bool hasActiveFilter,
        string? activeTag = null)
    {
        ArgumentNullException.ThrowIfNull(button);
        if (!hasActiveFilter)
        {
            button.Content = baseLabel;
        }
        else
        {
            // 只替换最后一个下拉箭头，避免 baseLabel 含多个 '▾' 时全量替换出双圆点
            var arrowIndex = baseLabel.LastIndexOf('▾');
            if (arrowIndex < 0)
            {
                var trimmed = baseLabel.AsSpan().TrimEnd();
                button.Content = trimmed.Length > 0 && trimmed[^1] == '●'
                    ? baseLabel
                    : $"{baseLabel} ●";
            }
            else
            {
                var head = baseLabel.AsSpan(0, arrowIndex).TrimEnd();
                button.Content = head.Length > 0 && head[^1] == '●'
                    ? baseLabel
                    : string.Concat(baseLabel.AsSpan(0, arrowIndex), "● ▾", baseLabel.AsSpan(arrowIndex + 1));
            }
        }

        if (activeTag is null)
        {
            // 默认不再灰底高亮：清掉历史遗留的 Active 标记
            if (button.Tag is string currentTag && string.Equals(currentTag, "Active", StringComparison.Ordinal))
                button.Tag = null;
        }
        else
        {
            button.Tag = hasActiveFilter ? activeTag : null;
        }
    }

    /// <summary>向右键菜单添加统一助记键的「复制」子菜单。</summary>
    public static MenuItem AddCopySubmenu(
        ItemsControl parent,
        string header,
        IReadOnlyList<(string Label, string Tag, string? Value)> items,
        Action<string>? onCopied = null)
    {
        var copyMenu = new MenuItem { Header = header, Tag = ContextMenuTags.Copy };
        foreach (var (label, tag, value) in items)
        {
            if (label == "-")
            {
                copyMenu.Items.Add(new Separator());
                continue;
            }
            var captured = value ?? "";
            var item = new MenuItem
            {
                Header = label,
                Tag = tag,
                IsEnabled = !string.IsNullOrEmpty(captured),
            };
            item.Click += (_, _) =>
            {
                if (SafeClipboard.TrySetText(captured))
                    onCopied?.Invoke(captured);
            };
            copyMenu.Items.Add(item);
        }
        parent.Items.Add(copyMenu);
        return copyMenu;
    }

    /// <summary>向右键菜单添加统一的行高预设子菜单。</summary>
    public static MenuItem AddRowHeightSubmenu(
        ItemsControl parent,
        string header,
        string tag,
        double currentHeight,
        IReadOnlyList<(string Label, string Tag, double Height)> presets,
        Action<double> onSelect)
    {
        var submenu = new MenuItem { Header = header, Tag = tag };
        foreach (var (label, itemTag, height) in presets)
        {
            var captured = height;
            var item = new MenuItem
            {
                Header = label,
                Tag = itemTag,
                IsCheckable = true,
                IsChecked = Math.Abs(currentHeight - captured) < 0.5,
            };
            item.Click += (_, _) => onSelect(captured);
            submenu.Items.Add(item);
        }
        parent.Items.Add(submenu);
        return submenu;
    }

    /// <summary>向快捷菜单添加单行文本输入子菜单（如最低 iOS 版本过滤）。</summary>
    public static MenuItem AddTextInputSubmenu(
        ContextMenu rootMenu,
        string header,
        string? tag,
        string currentValue,
        string placeholderToolTip,
        string applyText,
        string clearText,
        IReadOnlyList<(string Label, string Value)>? quickPresets,
        Action<string> onApply,
        FrameworkElement? leadingControl = null)
    {
        var active = !string.IsNullOrWhiteSpace(currentValue);
        var submenu = new MenuItem
        {
            Header = active ? $"{header} ●" : header,
            Tag = tag,
        };

        var inputBox = new TextBox
        {
            Width = 68,
            Height = 22,
            VerticalContentAlignment = VerticalAlignment.Center,
            Text = currentValue,
            ToolTip = placeholderToolTip,
        };
        var applyBtn = new Button
        {
            Content = applyText,
            Height = 22,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(6, 0, 0, 0),
        };

        void Commit()
        {
            onApply(inputBox.Text.Trim());
            rootMenu.IsOpen = false;
        }

        applyBtn.Click += (_, _) => Commit();
        inputBox.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                ke.Handled = true;
                Commit();
            }
            else if (ke.Key == Key.Escape)
            {
                ke.Handled = true;
                rootMenu.IsOpen = false;
            }
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 2),
        };
        if (leadingControl is not null)
        {
            leadingControl.Margin = new Thickness(0, 0, 4, 0);
            row.Children.Add(leadingControl);
        }
        row.Children.Add(inputBox);
        row.Children.Add(applyBtn);

        submenu.Items.Add(new MenuItem
        {
            Header = row,
            StaysOpenOnClick = true,
        });

        if (quickPresets is { Count: > 0 })
        {
            submenu.Items.Add(new Separator());
            foreach (var (label, value) in quickPresets)
            {
                var captured = value;
                var presetItem = new MenuItem
                {
                    Header = label,
                    IsCheckable = true,
                    IsChecked = string.Equals(currentValue.Trim(), captured, StringComparison.OrdinalIgnoreCase),
                };
                presetItem.Click += (_, _) => onApply(captured);
                submenu.Items.Add(presetItem);
            }
        }

        if (active)
        {
            submenu.Items.Add(new Separator());
            var clearItem = new MenuItem { Header = clearText };
            clearItem.Click += (_, _) => onApply("");
            submenu.Items.Add(clearItem);
        }

        rootMenu.Items.Add(submenu);
        return submenu;
    }

    /// <summary>
    /// 向快捷菜单添加版本区间子菜单：左右两个可编辑下拉框（可从预设点选，也可手填）。
    /// 回车/应用按钮提交 <c>onApply(min, max)</c>（返回 true 关闭菜单），Escape 关闭菜单；
    /// 已有当前值时底部追加分隔线 + 清空项（<c>onApply("", "")</c>）；有任一值生效时标题追加 " ●"。
    /// </summary>
    public static MenuItem AddVersionRangeSubmenu(
        ContextMenu rootMenu,
        string header,
        string? tag,
        string currentMin,
        string currentMax,
        string minHint,
        string maxHint,
        string applyText,
        string clearText,
        IReadOnlyList<(string Label, string Value)>? quickPresets,
        Func<string, string, bool> onApply)
    {
        ArgumentNullException.ThrowIfNull(rootMenu);
        ArgumentNullException.ThrowIfNull(onApply);

        var minText = currentMin ?? string.Empty;
        var maxText = currentMax ?? string.Empty;
        var active = !string.IsNullOrWhiteSpace(minText) || !string.IsNullOrWhiteSpace(maxText);
        var submenu = new MenuItem
        {
            Header = active ? $"{header} ●" : header,
            Tag = tag,
        };

        var minBox = CreateVersionCombo(minText, minHint, quickPresets);
        var maxBox = CreateVersionCombo(maxText, maxHint, quickPresets);
        var applyBtn = new Button
        {
            Content = applyText,
            Height = 22,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(6, 0, 0, 0),
        };

        void Commit()
        {
            if (onApply(minBox.Text.Trim(), maxBox.Text.Trim()))
                rootMenu.IsOpen = false;
        }

        applyBtn.Click += (_, _) => Commit();
        void OnBoxPreviewKeyDown(object _, KeyEventArgs ke)
        {
            if (ke.Key == Key.Enter)
            {
                ke.Handled = true;
                Commit();
            }
            else if (ke.Key == Key.Escape)
            {
                ke.Handled = true;
                rootMenu.IsOpen = false;
            }
        }
        minBox.PreviewKeyDown += OnBoxPreviewKeyDown;
        maxBox.PreviewKeyDown += OnBoxPreviewKeyDown;

        var customRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 2),
        };
        customRow.Children.Add(minBox);
        customRow.Children.Add(new TextBlock
        {
            Text = " – ",
            VerticalAlignment = VerticalAlignment.Center,
        });
        customRow.Children.Add(maxBox);
        customRow.Children.Add(applyBtn);

        submenu.Items.Add(new MenuItem
        {
            Header = customRow,
            StaysOpenOnClick = true,
        });

        if (active)
        {
            submenu.Items.Add(new Separator());
            var clearItem = new MenuItem { Header = clearText, StaysOpenOnClick = true };
            clearItem.Click += (_, _) =>
            {
                if (onApply(string.Empty, string.Empty))
                    rootMenu.IsOpen = false;
            };
            submenu.Items.Add(clearItem);
        }

        rootMenu.Items.Add(submenu);
        return submenu;
    }

    private static ComboBox CreateVersionCombo(
        string currentText,
        string toolTip,
        IReadOnlyList<(string Label, string Value)>? quickPresets)
    {
        var combo = new ComboBox
        {
            IsEditable = true,
            IsTextSearchEnabled = false,
            Width = 74,
            Height = 22,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = toolTip,
        };

        if (quickPresets is { Count: > 0 })
        {
            foreach (var (label, value) in quickPresets)
            {
                combo.Items.Add(new ComboBoxItem
                {
                    Content = string.IsNullOrEmpty(label) ? value : label,
                    Tag = value,
                });
            }
        }

        // 点选预设时把 Value 填进输入框（下拉显示 Label，提交用 Value）；手填不受影响
        combo.SelectionChanged += (sender, args) =>
        {
            if (sender is ComboBox box &&
                args.AddedItems.Count > 0 &&
                args.AddedItems[0] is ComboBoxItem { Tag: string value })
            {
                box.Text = value;
            }
        };

        combo.Text = currentText;
        return combo;
    }
}
