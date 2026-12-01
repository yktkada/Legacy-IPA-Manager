using System.Collections.ObjectModel;
using System.Windows;
using IdeviceGui.Resources;
using IdeviceGui.ViewModels;

namespace IdeviceGui.Views;

internal sealed partial class GroupManagerWindow : Window
{
    private readonly MainViewModel _vm;

    public ObservableCollection<string> Groups { get; } = new();

    public GroupManagerWindow(MainViewModel vm)
    {
        AppTheme.EnsureForWindow(this);
        InitializeComponent();
        _vm = vm;
        DataContext = this;
        Refresh();
    }

    private void Refresh(string? select = null)
    {
        var current = select ?? GroupsList.SelectedItem as string;
        Groups.Clear();
        foreach (var option in _vm.GroupFilterOptions.Skip(1)) Groups.Add(option.Name);
        if (current is not null) GroupsList.SelectedItem = Groups.FirstOrDefault(
            g => string.Equals(g, current, StringComparison.OrdinalIgnoreCase));
        if (GroupsList.SelectedItem is null && Groups.Count > 0) GroupsList.SelectedIndex = 0;
    }

    private void OnCreateClick(object sender, RoutedEventArgs e)
    {
        var dialog = new GroupNameWindow(Strings.Group_Manager_CreateTitle, "") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var error = _vm.CreateGroup(dialog.GroupName);
        if (error is not null)
        {
            AppDialog.Show(this, error, Strings.Group_Manager_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Refresh(dialog.GroupName);
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (GroupsList.SelectedItem is not string oldName)
        {
            AppDialog.Show(this, Strings.Group_Manager_SelectFirst, Strings.Group_Manager_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new GroupNameWindow(Strings.Group_Manager_RenameTitle, oldName) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var error = _vm.RenameGroup(oldName, dialog.GroupName);
        if (error is not null)
        {
            AppDialog.Show(this, error, Strings.Group_Manager_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Refresh(dialog.GroupName);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (GroupsList.SelectedItem is not string name)
        {
            AppDialog.Show(this, Strings.Group_Manager_SelectFirst, Strings.Group_Manager_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (AppDialog.Show(this,
                Strings.Format(nameof(Strings.Group_Manager_DeleteConfirmFormat), name) + Environment.NewLine + Strings.Group_Manager_DeleteConfirmNote,
                Strings.Group_Manager_Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var error = _vm.DeleteGroup(name);
        if (error is not null)
        {
            AppDialog.Show(this, error, Strings.Group_Manager_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Refresh();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
