using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using SEP.App.Models;
using SEP.App.ViewModels;

namespace SEP.App.Views.Pages;

public partial class ModulesPage : Page
{
    private bool _syncingPassword;
    public ModulesPage()
    {
        InitializeComponent(); DataContext = App.Services.GetRequiredService<ModulesViewModel>();
        Loaded += (_, _) =>
        {
            ViewModel.SignInChanged += SyncPassword; SyncPassword(this, EventArgs.Empty);
            if (ViewModel.SelectedProject != null) ProjectBox.ScrollIntoView(ViewModel.SelectedProject);
            ProjectSearch.Focus();
        };
        Unloaded += (_, _) => { ViewModel.SignInChanged -= SyncPassword; _syncingPassword = true; PasswordInput.Clear(); _syncingPassword = false; };
    }
    private ModulesViewModel ViewModel => (ModulesViewModel)DataContext;
    private void SyncPassword(object? sender, EventArgs e)
    {
        _syncingPassword = true; PasswordInput.Password = ViewModel.Password; _syncingPassword = false;
    }
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && DataContext is ModulesViewModel vm) vm.SetPassword(PasswordInput.Password);
    }

    private void Launch()
    {
        if (ViewModel.LaunchCommand.CanExecute(null)) ViewModel.LaunchCommand.Execute(null);
    }

    /// <summary>Double-clicking a row (not the scroll bar or a group header) launches the current choice.</summary>
    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node != null && node != sender; node = VisualTreeHelper.GetParent(node))
            if (node is ListBoxItem) { Launch(); e.Handled = true; return; }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Launch(); e.Handled = true; }
    }

    /// <summary>Search field: Enter launches the highlighted project, Up/Down move through the filtered list.</summary>
    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Launch(); e.Handled = true; break;
            case Key.Down or Key.Up when ProjectBox.Items.Count > 0:
                int index = ProjectBox.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
                ProjectBox.SelectedIndex = Math.Clamp(index, 0, ProjectBox.Items.Count - 1);
                ProjectBox.ScrollIntoView(ProjectBox.SelectedItem);
                e.Handled = true; break;
            case Key.Escape when !string.IsNullOrEmpty(ViewModel.ProjectFilter):
                ViewModel.ProjectFilter = ""; e.Handled = true; break;
        }
    }

    public static void ShowFor(ProjectItem? project = null, IReadOnlyList<ProjectItem>? projects = null)
    {
        App.Services.GetRequiredService<ModulesViewModel>().SetProject(project, projects);
        if (Application.Current.MainWindow is MainWindow main) main.Navigate(typeof(ModulesPage));
    }
}
