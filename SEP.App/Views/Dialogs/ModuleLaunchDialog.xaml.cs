using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using SEP.App.Models;
using SEP.App.Services;
using Wpf.Ui.Controls;

namespace SEP.App.Views.Dialogs;

public partial class ModuleLaunchDialog : FluentWindow
{
    public sealed record ProjectChoice(ProjectItem Project)
    {
        public string Display => $"{Project.Code ?? Project.Name} - {Project.Title} [{Project.LibraryName}]";
    }
    private readonly IProjectCatalog _catalog;
    private readonly ModuleCatalog _modules;
    private readonly LaunchProfileStore _profiles;
    private readonly ProjectEnvironmentService _environments;
    private readonly IReadOnlyList<ProjectItem>? _projectSet;
    private readonly ModuleRoute? _fixedModule;
    private CancellationTokenSource? _launchCancellation;
    private bool _loading;
    private bool _busy;
    private int _selectionVersion;
    private ProjectItem? Project => (ProjectBox.SelectedItem as ProjectChoice)?.Project;
    private ModuleRoute? Route => ModuleBox.SelectedItem as ModuleRoute;

    public ModuleLaunchDialog(IProjectCatalog catalog, ProjectItem? selected = null, IReadOnlyList<ProjectItem>? projectSet = null,
        ModuleRoute? module = null)
    {
        _catalog = catalog;
        _projectSet = projectSet;
        _fixedModule = module;
        _modules = App.Services.GetRequiredService<ModuleCatalog>();
        _profiles = App.Services.GetRequiredService<LaunchProfileStore>();
        _environments = App.Services.GetRequiredService<ProjectEnvironmentService>();
        _loading = true;
        InitializeComponent();
        Closing += (_, e) => { if (_busy) { _launchCancellation?.Cancel(); e.Cancel = true; } else PasswordInput.Clear(); };
        ProjectBox.ItemsSource = (projectSet ?? catalog.Projects).OrderByDescending(project => project.IsFavorite)
            .ThenBy(project => project.IsSharedLibrary).ThenBy(project => project.Code ?? project.Name)
            .Select(project => new ProjectChoice(project)).ToList();
        ModuleBox.ItemsSource = _modules.Routes();
        ModuleBox.IsEnabled = module == null;
        ProjectBox.SelectedItem = ProjectBox.Items.Cast<ProjectChoice>().FirstOrDefault(choice => choice.Project.BatPath == selected?.BatPath)
            ?? ProjectBox.Items.Cast<ProjectChoice>().FirstOrDefault();
        _loading = false;
        if (projectSet is { Count: > 1 }) IntroText.Text = $"Load {projectSet.Count} selected projects and their libraries. Choose the primary project used for sign-in.";
        LoadProject();
    }

    private void OnProjectChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) LoadProject(); }
    private void LoadProject()
    {
        _selectionVersion++;
        MdbBox.ItemsSource = null;
        VariablesText.Text = "";
        VariablesText.Visibility = Visibility.Collapsed;
        if (Project is not { } project) { LaunchButton.IsEnabled = false; return; }
        SourceText.Text = project.BatPath;
        EnvironmentText.Text = (_projectSet is { Count: > 1 } ? "Project set: " + string.Join(", ", _projectSet.Select(item => item.Code ?? item.Name)) + Environment.NewLine : "") + project.ReferenceSummary;
        _loading = true;
        string preferred = _fixedModule?.Module.Id ?? _profiles.PreferredModule(project.BatPath);
        ModuleBox.SelectedItem = ModuleBox.Items.Cast<ModuleRoute>().FirstOrDefault(route => route.Module.Id == preferred)
            ?? ModuleBox.Items.Cast<ModuleRoute>().First();
        _loading = false;
        LoadSignIn();
    }

    private void OnModuleChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) LoadSignIn(); }
    private void LoadSignIn()
    {
        _selectionVersion++;
        if (Route is not { } route || Project is not { } project) return;
        ModuleDetail.Text = "Project scripts are loaded only when you launch or refresh variables.";
        ModuleDetail.ToolTip = route.Detail;
        MdbHint.Text = route.Module.RequiresMdb ? "Required for direct sign-in. You can type the MDB name or load its list."
            : "Optional for this module. Native database selection may still be required.";
        var saved = _profiles.Get(project.BatPath, route.Module.Id);
        UserBox.Text = saved?.User ?? "";
        PasswordInput.Password = saved?.Password ?? "";
        MdbBox.Text = saved?.Mdb ?? "";
        AutomaticBox.IsChecked = saved?.Automatic ?? false;
        SignInOptions.IsExpanded = saved?.Automatic ?? false;
        RememberBox.IsChecked = saved != null;
        AdminLoginButton.IsEnabled = route.Product.Id == "admin";
        LaunchButton.IsEnabled = route.IsAvailable;
        StatusText.Text = "Ready. No network or database checks run while choosing a project.";
    }

    private LaunchSignIn SignIn() => new() { User = UserBox.Text.Trim(), Password = PasswordInput.Password,
        Mdb = MdbBox.Text.Trim(), Automatic = AutomaticBox.IsChecked == true };

    private async void OnPreview(object sender, RoutedEventArgs e)
        => await PreviewAsync(false);
    private async void OnRefresh(object sender, RoutedEventArgs e)
        => await PreviewAsync(true);
    private async Task PreviewAsync(bool refresh)
    {
        if (Project is not { } project || _busy) return;
        int version = _selectionVersion;
        try
        {
            StatusText.Text = refresh ? "Refreshing selected project scripts (four-second limit)..." : "Reading selected project variables...";
            var plan = await _environments.ResolveAsync(project, _projectSet, refresh: refresh);
            if (version != _selectionVersion) return;
            EnvironmentText.Text = plan.Summary;
            VariablesText.Text = string.Join(Environment.NewLine, plan.Variables.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value));
            VariablesText.Visibility = Visibility.Visible;
            StatusText.Text = plan.ProductOwnedVariables.Count == 0 ? "Project variables loaded. Refresh variables to reread changed scripts."
                : "Product runtime variables remain owned by the selected product: " + string.Join(", ", plan.ProductOwnedVariables);
        }
        catch (Exception ex) { if (version == _selectionVersion) StatusText.Text = ex.Message; }
    }

    private async void OnLoadMdbs(object sender, RoutedEventArgs e)
    {
        if (Project is not { } project || _busy) return;
        int version = _selectionVersion;
        MdbButton.IsEnabled = false;
        try
        {
            StatusText.Text = "Reading MDBs with saved administrator credentials...";
            string text = MdbBox.Text;
            AdminCredential? credential = Route?.Product.Id == "admin" && !string.IsNullOrWhiteSpace(UserBox.Text) && !string.IsNullOrEmpty(PasswordInput.Password)
                ? new AdminCredential(UserBox.Text.Trim(), PasswordInput.Password) : null;
            var mdbs = await Task.Run(() => App.Services.GetRequiredService<IE3dAdminBridge>().GetMdbsAsync(project, credential));
            if (version != _selectionVersion) return;
            MdbBox.ItemsSource = mdbs;
            MdbBox.Text = text;
            StatusText.Text = $"Found {mdbs.Count} MDBs. Select the MDB intended for this product and module.";
        }
        catch (Exception ex) { if (version == _selectionVersion) StatusText.Text = ex.Message; }
        finally { MdbButton.IsEnabled = true; }
    }

    private void OnSaveProfile(object sender, RoutedEventArgs e)
    {
        if (Project is not { } project || Route is not { } route) return;
        try
        {
            var signIn = SignIn();
            ModuleInitialization.ValidateSignIn(route, signIn);
            _profiles.Save(project.BatPath, route.Module.Id, signIn, RememberBox.IsChecked == true);
            StatusText.Text = "Saved this project's default module and sign-in preference.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void OnForget(object sender, RoutedEventArgs e)
    {
        if (Project is not { } project || Route is not { } route) return;
        try { _profiles.Forget(project.BatPath, route.Module.Id); LoadSignIn(); StatusText.Text = "Saved sign-in removed for this project and module."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void OnUseAdmin(object sender, RoutedEventArgs e)
    {
        if (Project is not { } project || Route?.Product.Id != "admin") return;
        var saved = App.Services.GetRequiredService<AdminCredentialStore>().Get(project.Code ?? project.Name);
        if (saved == null) { StatusText.Text = "No saved ADMIN credential is available for this project code."; return; }
        UserBox.Text = saved.User;
        PasswordInput.Password = saved.Password;
        AutomaticBox.IsChecked = true;
        StatusText.Text = "Loaded the saved ADMIN credential for the selected project code. Choose Remember sign-in to bind it to this exact source.";
    }
    private void OnModulePaths(object sender, RoutedEventArgs e)
    {
        string? selected = Route?.Module.Id;
        if (new ModulePathsDialog(_catalog, _modules) { Owner = this }.ShowDialog() != true) return;
        _loading = true;
        ModuleBox.ItemsSource = _modules.Routes();
        ModuleBox.SelectedItem = ModuleBox.Items.Cast<ModuleRoute>().FirstOrDefault(route => route.Module.Id == selected)
            ?? ModuleBox.Items.Cast<ModuleRoute>().First();
        _loading = false;
        LoadSignIn();
    }
    private async void OnLaunch(object sender, RoutedEventArgs e)
    {
        if (_busy || Project is not { } project || Route is not { } route) return;
        _busy = true;
        _launchCancellation = new();
        Form.IsEnabled = LaunchButton.IsEnabled = ModuleOnlyButton.IsEnabled = false;
        CloseButton.Content = "Cancel";
        try
        {
            StatusText.Text = "Loading selected project variables, then opening the module...";
            var result = await App.Services.GetRequiredService<ModuleLaunchService>().LaunchAsync(project, route, SignIn(), RememberBox.IsChecked == true, _projectSet, _launchCancellation.Token);
            StatusText.Text = result.Message;
            if (result.Success) { PasswordInput.Clear(); App.Services.GetRequiredService<ToastService>().Success(result.Message); _busy = false; DialogResult = true; }
        }
        finally { _busy = false; _launchCancellation.Dispose(); _launchCancellation = null; CloseButton.Content = "Close"; Form.IsEnabled = ModuleOnlyButton.IsEnabled = true; LaunchButton.IsEnabled = Route?.IsAvailable == true; }
    }
    private async void OnOpenModule(object sender, RoutedEventArgs e)
    {
        if (_busy || Route is not { } route) return;
        _busy = true; _launchCancellation = new();
        Form.IsEnabled = LaunchButton.IsEnabled = ModuleOnlyButton.IsEnabled = false; CloseButton.Content = "Cancel";
        try
        {
            StatusText.Text = "Opening the module without project scripts or saved sign-in...";
            var result = await App.Services.GetRequiredService<ModuleLaunchService>().OpenModuleAsync(route, _launchCancellation.Token);
            StatusText.Text = result.Message;
            if (result.Success) { _busy = false; DialogResult = true; }
        }
        finally { _busy = false; _launchCancellation.Dispose(); _launchCancellation = null; CloseButton.Content = "Close"; Form.IsEnabled = ModuleOnlyButton.IsEnabled = LaunchButton.IsEnabled = true; }
    }
    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (_busy) { _launchCancellation?.Cancel(); StatusText.Text = "Cancelling..."; }
        else { PasswordInput.Clear(); DialogResult = false; }
    }
}
