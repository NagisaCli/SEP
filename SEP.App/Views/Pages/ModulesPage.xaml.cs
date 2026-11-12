using System.Windows;
using System.Windows.Controls;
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
        Loaded += (_, _) => { ViewModel.SignInChanged += SyncPassword; SyncPassword(this, EventArgs.Empty); };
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
    public static void ShowFor(ProjectItem? project = null, IReadOnlyList<ProjectItem>? projects = null)
    {
        App.Services.GetRequiredService<ModulesViewModel>().SetProject(project, projects);
        if (Application.Current.MainWindow is MainWindow main) main.Navigate(typeof(ModulesPage));
    }
}
