using System.Windows.Input;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class MultiSelectInputHelperTests
{
    private sealed class FakeRow(bool isGroup = false) : IMultiSelectRow
    {
        public bool IsGroup { get; } = isGroup;
        public bool IsMultiSelected { get; set; }
    }

    [Fact]
    public void Modifiers_DistinguishCtrlAndShift()
    {
        Assert.True(MultiSelectInputHelper.IsCtrlClick(ModifierKeys.Control));
        Assert.False(MultiSelectInputHelper.IsCtrlClick(ModifierKeys.Control | ModifierKeys.Alt));
        Assert.True(MultiSelectInputHelper.IsShiftClick(ModifierKeys.Shift));
        Assert.True(MultiSelectInputHelper.IsShiftClick(ModifierKeys.Shift | ModifierKeys.Control));
        Assert.False(MultiSelectInputHelper.IsShiftClick(ModifierKeys.Shift | ModifierKeys.Alt));
    }

    [Fact]
    public void TryHandleSelectionShortcut_HandlesCtrlAAndEscOutsideTextInput()
    {
        var selectAllCount = 0;
        var exitCount = 0;

        Assert.True(MultiSelectInputHelper.TryHandleSelectionShortcut(
            Key.A, ModifierKeys.Control, focusedElement: null, isMultiSelectMode: false,
            selectAll: () => selectAllCount++, exitMultiSelect: () => exitCount++));
        Assert.Equal(1, selectAllCount);
        Assert.Equal(0, exitCount);

        Assert.False(MultiSelectInputHelper.TryHandleSelectionShortcut(
            Key.Escape, ModifierKeys.None, focusedElement: null, isMultiSelectMode: false,
            selectAll: () => selectAllCount++, exitMultiSelect: () => exitCount++));
        Assert.Equal(0, exitCount);

        Assert.True(MultiSelectInputHelper.TryHandleSelectionShortcut(
            Key.Escape, ModifierKeys.None, focusedElement: null, isMultiSelectMode: true,
            selectAll: () => selectAllCount++, exitMultiSelect: () => exitCount++));
        Assert.Equal(1, exitCount);
    }

    [Fact]
    public void SelectRange_SelectsInclusively_SkipsGroups_AndIsIdempotent()
    {
        var rows = new[]
        {
            new FakeRow(),
            new FakeRow(isGroup: true),
            new FakeRow(),
            new FakeRow(),
            new FakeRow(),
        };

        var changed = 0;
        Assert.True(MultiSelectInputHelper.SelectRange(
            rows, rows[3], rows[0], static r => r.IsGroup, (_, s) => { if (s) changed++; }));

        Assert.True(rows[0].IsMultiSelected);
        Assert.False(rows[1].IsMultiSelected);
        Assert.True(rows[2].IsMultiSelected);
        Assert.True(rows[3].IsMultiSelected);
        Assert.False(rows[4].IsMultiSelected);
        Assert.Equal(3, changed);

        // Calling again with same range must not toggle off or fire duplicate changes.
        Assert.True(MultiSelectInputHelper.SelectRange(
            rows, rows[0], rows[3], static r => r.IsGroup, (_, s) => { if (s) changed++; }));
        Assert.Equal(3, changed);
    }
}
