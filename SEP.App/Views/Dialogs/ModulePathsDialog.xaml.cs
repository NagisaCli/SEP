using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using SEP.App.Services;
using Wpf.Ui.Controls;

namespace SEP.App.Views.Dialogs;

public partial class ProductPathRow : ObservableObject
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    [ObservableProperty] private string _root = "";
}

public partial class ModulePathsDialog : FluentWindow
{
    private readonly IProjectCatalog _catalog;
    private readonly ModuleCatalog _modules;
    private readonly List<ProductPathRow> _rows;
    public ModulePathsDialog(IProjectCatalog catalog, ModuleCatalog modules)
    {
        _catalog = catalog; _modules = modules;
        _rows = ModuleCatalog.Products.Select(product => new ProductPathRow { Id = product.Id, Label = product.Label, Root = modules.Root(product.Id) }).ToList();
        InitializeComponent(); DataContext = _rows;
    }
    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ProductPathRow row) return;
        string? path = App.Services.GetRequiredService<IDialogService>().PickFolder("Select " + row.Label + " installation", row.Root);
        if (path != null) row.Root = path;
    }
    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            _modules.SaveRoots(_rows.ToDictionary(row => row.Id, row => row.Root.Trim()));
            string root = _modules.Root("e3d");
            _catalog.Paths.InstallDir = root;
            _catalog.Paths.EvarsBat = System.IO.Path.Combine(root, "evars.bat");
            _catalog.Paths.EvarsInit = System.IO.Path.Combine(root, "evars.init");
            _catalog.Save();
            DialogResult = true;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
