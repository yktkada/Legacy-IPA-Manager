using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace IdeviceShared;

/// <summary>
/// Shared multi-select keyboard and pointer modifier helpers used across all 3 WPF apps.
/// </summary>
public static class MultiSelectInputHelper
{
    public static bool IsTextInputFocused(IInputElement? focusedElement)
        => focusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true };

    public static bool IsCtrlClick(ModifierKeys modifiers)
        => modifiers == ModifierKeys.Control;

    public static bool IsShiftClick(ModifierKeys modifiers)
        => (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift && (modifiers & ModifierKeys.Alt) == 0;

    /// <summary>
    /// Handles <c>Ctrl+A</c> (select all) and <c>Esc</c> (exit multi-select when already active)
    /// when focus is not inside a text input control.
    /// </summary>
    public static bool TryHandleSelectionShortcut(
        Key key,
        ModifierKeys modifiers,
        IInputElement? focusedElement,
        bool isMultiSelectMode,
        Action? selectAll,
        Action? exitMultiSelect)
    {
        if (IsTextInputFocused(focusedElement))
            return false;

        if (key == Key.A && modifiers == ModifierKeys.Control && selectAll is not null)
        {
            selectAll();
            return true;
        }

        if (key == Key.Escape && modifiers == ModifierKeys.None && isMultiSelectMode && exitMultiSelect is not null)
        {
            exitMultiSelect();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Applies a contiguous inclusive range selection (without XOR toggle) between
    /// <paramref name="anchor"/> and <paramref name="current"/>.
    /// </summary>
    public static bool SelectRange<T>(
        IReadOnlyList<T> rows,
        T? anchor,
        T current,
        Func<T, bool> skip,
        Action<T, bool>? onChanged = null) where T : class, IMultiSelectRow
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(skip);

        var first = -1;
        var last = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (anchor is not null && ReferenceEquals(rows[i], anchor)) first = i;
            if (ReferenceEquals(rows[i], current)) last = i;
        }

        if (last < 0) return false;
        if (first < 0) first = last;
        if (first > last) (first, last) = (last, first);

        for (var i = first; i <= last; i++)
        {
            var row = rows[i];
            if (skip(row) || row.IsMultiSelected) continue;
            row.IsMultiSelected = true;
            onChanged?.Invoke(row, true);
        }

        return true;
    }
}

/// <summary>
/// Shared drag range multi-selection logic (full and incremental symmetric-diff updates).
/// </summary>
public static class MultiSelectRange
{
    public static bool Apply<T>(
        IReadOnlyList<T> rows,
        T anchor,
        T current,
        IReadOnlySet<T> baseSelection,
        Func<T, bool> skip) where T : class, IMultiSelectRow
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(baseSelection);
        ArgumentNullException.ThrowIfNull(skip);

        var first = -1;
        var last = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], anchor)) first = i;
            if (ReferenceEquals(rows[i], current)) last = i;
        }
        if (first < 0 || last < 0) return false;
        if (first > last) (first, last) = (last, first);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (skip(row)) continue;
            var inRange = i >= first && i <= last;
            row.IsMultiSelected = baseSelection.Contains(row) ^ inRange;
        }
        return true;
    }

    /// <summary>
    /// Updates only the symmetric difference between <c>[prevFirst, prevLast]</c> and
    /// <c>[anchorIndex, currentIndex]</c> to avoid full-list scans during MouseMove.
    /// </summary>
    public static void ApplyIncremental<T>(
        IReadOnlyList<T> rows,
        int anchorIndex,
        int currentIndex,
        ref int prevFirst,
        ref int prevLast,
        IReadOnlySet<T> baseSelection,
        Func<T, bool> skip,
        Action<T, bool>? onChanged = null) where T : class, IMultiSelectRow
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(baseSelection);
        ArgumentNullException.ThrowIfNull(skip);

        var first = Math.Min(anchorIndex, currentIndex);
        var last = Math.Max(anchorIndex, currentIndex);
        if (first < 0 || last >= rows.Count) return;

        if (prevFirst < 0 || prevLast < 0)
        {
            for (var i = first; i <= last; i++)
                SetRow(rows[i], inRange: true);
        }
        else
        {
            var scanStart = Math.Max(0, Math.Min(prevFirst, first));
            var scanEnd = Math.Min(rows.Count - 1, Math.Max(prevLast, last));
            for (var i = scanStart; i <= scanEnd; i++)
            {
                var wasIn = i >= prevFirst && i <= prevLast;
                var isIn = i >= first && i <= last;
                if (wasIn == isIn) continue;
                SetRow(rows[i], isIn);
            }
        }

        prevFirst = first;
        prevLast = last;

        void SetRow(T row, bool inRange)
        {
            if (skip(row)) return;
            var desired = baseSelection.Contains(row) ^ inRange;
            if (row.IsMultiSelected == desired) return;
            row.IsMultiSelected = desired;
            onChanged?.Invoke(row, desired);
        }
    }
}
