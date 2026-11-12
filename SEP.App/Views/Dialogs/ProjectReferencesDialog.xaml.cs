using System.Windows;
using SEP.App.Models;
using SEP.App.Services;
using SEP.App.ViewModels;
using Wpf.Ui.Controls;

namespace SEP.App.Views.Dialogs;

public partial class ProjectReferencesDialog : FluentWindow
{
    private readonly ProjectReferencesViewModel _viewModel;
    public ProjectReferencesDialog(IProjectCatalog catalog, ProjectDependencyDiscovery discovery, ProjectItem project)
    {
        _viewModel = new(catalog, discovery, project);
        DataContext = _viewModel;
        InitializeComponent();
    }
    private void OnCancel(object sender, RoutedEventArgs e) { DialogResult = false; }
    private void OnSave(object sender, RoutedEventArgs e) { if (_viewModel.Save()) DialogResult = true; }
}
