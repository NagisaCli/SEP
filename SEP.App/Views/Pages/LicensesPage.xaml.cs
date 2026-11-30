using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SEP.App.ViewModels;

namespace SEP.App.Views.Pages;

public partial class LicensesPage : Page
{
    private readonly LicensesViewModel _viewModel;

    public LicensesPage(LicensesViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        TopologyCanvas.NodeSelected += _viewModel.OnTopologyNodeSelected;
        TopologyCanvas.ZoomChanged += zoom =>
        {
            ZoomPercentButton.Content = $"{(int)Math.Round(zoom * 100)}%";
        };
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.OnPageLoaded();
        TabTopology.IsChecked = _viewModel.IsTopologyView;
        TabUsers.IsChecked = _viewModel.IsUsersView;
        TabModules.IsChecked = _viewModel.IsModulesView;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.OnPageUnloaded();
    }

    private void OnServerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.RefreshCommand.CanExecute(null))
        {
            _viewModel.RefreshCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnViewModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string mode)
            _viewModel.SetViewModeCommand.Execute(mode);
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => TopologyCanvas.ZoomIn();
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => TopologyCanvas.ZoomOut();
    private void OnZoomResetClick(object sender, RoutedEventArgs e) => TopologyCanvas.ResetZoom();
    private void OnZoomFitClick(object sender, RoutedEventArgs e) => TopologyCanvas.FitToView();
}
