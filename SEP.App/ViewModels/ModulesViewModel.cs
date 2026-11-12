using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SEP.App.Models;
using SEP.App.Services;
using SEP.App.Views.Dialogs;

namespace SEP.App.ViewModels;

public partial class ModulesViewModel : ObservableObject
{
    public sealed record ProjectChoice(ProjectItem Project)
    {
        public string Display => (Project.Code ?? Project.Name) + "  ·  " + Project.LibraryName;
        public string Code => Project.Code ?? Project.Badge;
        public string Title => string.Equals(Project.Title, Code, StringComparison.OrdinalIgnoreCase) ? "" : Project.Title;
        public string Library => Project.LibraryName;
        public bool IsFavorite => Project.IsFavorite;
        public override string ToString() => Display;
        /// <summary>Picker search: what the row shows, not file paths (every share path contains "e3d").</summary>
        public bool Matches(string keyword) => string.IsNullOrWhiteSpace(keyword)
            || new[] { Project.Code, Project.Name, Project.Title, Project.LibraryName, Project.Description }
                .Any(value => value?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true);
    }
    private readonly IProjectCatalog _catalog;
    private readonly ModuleCatalog _modules;
    private readonly ModuleLaunchService _launcher;
    private readonly LaunchProfileStore _profiles;
    private readonly ProjectEnvironmentService _environments;
    private readonly ToastService _toasts;
    private IReadOnlyList<ProjectItem>? _projectSet;
    private CancellationTokenSource? _cancellation;
    private string _password = "";
    private int _selectionVersion;
    public event EventHandler? SignInChanged;
    public string Password => _password;
    public void SetPassword(string value) => _password = value;
    public ObservableCollection<ModuleRoute> Routes { get; } = new();
    public ObservableCollection<ProjectChoice> Projects { get; } = new();
    public ObservableCollection<string> Mdbs { get; } = new();
    [ObservableProperty] private ModuleRoute? _selectedRoute;
    [ObservableProperty] private ProjectChoice? _selectedProject;
    [ObservableProperty] private string _referenceSummary = "Project libraries are included automatically.";
    [ObservableProperty] private string _statusText = "Ready.";
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _mdb = "";
    [ObservableProperty] private bool _automatic;
    [ObservableProperty] private bool _remember;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _signInSummary = "Use AVEVA login";
    [ObservableProperty] private string _projectFilter = "";
    [ObservableProperty] private bool _noProjectMatches;
    [ObservableProperty] private string _projectCountText = "";
    public string LaunchTitle => SelectedRoute is not { } route ? "Choose a module"
        : SelectedProject is not { } project ? "Choose a project for " + route.Module.Label
        : route.Product.Label + " " + route.Module.Label + "  ·  " + project.Code
          + (_projectSet is { Count: > 1 } ? " (+" + (_projectSet.Count - 1) + " in set)" : "");
    public bool CanUseAdmin => SelectedRoute?.Product.Id == "admin";

    public ModulesViewModel(IProjectCatalog catalog, ModuleCatalog modules, ModuleLaunchService launcher, ToastService toasts,
        LaunchProfileStore profiles, ProjectEnvironmentService environments)
    {
        _catalog = catalog; _modules = modules; _launcher = launcher; _toasts = toasts;
        _profiles = profiles; _environments = environments;
        CollectionViewSource.GetDefaultView(Routes).GroupDescriptions.Add(new PropertyGroupDescription("Product.Label"));
        CollectionViewSource.GetDefaultView(Projects).Filter = item => item is ProjectChoice choice && choice.Matches(ProjectFilter.Trim());
        Refresh(); SetProject(catalog.ActiveProject);
    }
    public void Refresh()
    {
        string id = SelectedRoute?.Module.Id ?? "design";
        Routes.Clear();
        foreach (var route in _modules.Routes()) Routes.Add(route);
        SelectedRoute = Routes.FirstOrDefault(route => route.Module.Id == id) ?? Routes.FirstOrDefault();
    }
    public void SetProject(ProjectItem? project, IReadOnlyList<ProjectItem>? projectSet = null)
    {
        if (IsBusy) return;
        _projectSet = projectSet;
        string? previous = project?.BatPath ?? SelectedProject?.Project.BatPath;
        Projects.Clear();
        foreach (var item in (projectSet ?? _catalog.Projects).OrderByDescending(item => item.IsFavorite)
            .ThenBy(item => item.IsSharedLibrary).ThenBy(item => item.Code ?? item.Name)) Projects.Add(new(item));
        ProjectFilter = "";
        SelectedProject = Projects.FirstOrDefault(choice => choice.Project.BatPath == previous) ?? Projects.FirstOrDefault();
        UpdateProjectCount();
        // A project-picker change keeps the selected module. Only an explicit project action applies a saved preference.
        string? preferred = project == null ? null : _profiles.SavedPreferredModule(project.BatPath);
        if (preferred != null) SelectedRoute = Routes.FirstOrDefault(route => route.Module.Id == preferred) ?? SelectedRoute;
        LoadSignIn();
    }
    partial void OnSelectedProjectChanged(ProjectChoice? value) { OnPropertyChanged(nameof(LaunchTitle)); LoadSignIn(); }
    partial void OnSelectedRouteChanged(ModuleRoute? value) { OnPropertyChanged(nameof(CanUseAdmin)); OnPropertyChanged(nameof(LaunchTitle)); LoadSignIn(); }
    partial void OnProjectFilterChanged(string value)
    {
        var view = CollectionViewSource.GetDefaultView(Projects);
        view.Refresh();
        // Keep the highlighted project inside what the search shows, so Enter launches what is visible.
        if (SelectedProject == null || !view.Contains(SelectedProject))
            SelectedProject = view.Cast<ProjectChoice>().FirstOrDefault();
        UpdateProjectCount();
    }
    private void UpdateProjectCount()
    {
        int shown = CollectionViewSource.GetDefaultView(Projects).Cast<object>().Count();
        NoProjectMatches = shown == 0 && Projects.Count > 0;
        ProjectCountText = shown == Projects.Count ? Projects.Count + " projects" : shown + " of " + Projects.Count;
    }
    partial void OnAutomaticChanged(bool value) => UpdateSignInSummary();
    partial void OnUserNameChanged(string value) => UpdateSignInSummary();
    private void UpdateSignInSummary() => SignInSummary = Automatic ? "Direct sign-in" + (string.IsNullOrWhiteSpace(UserName) ? "" : " · " + UserName) : "Use AVEVA login";
    private void LoadSignIn()
    {
        _selectionVersion++;
        Mdbs.Clear();
        if (SelectedProject?.Project is not { } project || SelectedRoute is not { } route) return;
        var saved = _profiles.Get(project.BatPath, route.Module.Id);
        UserName = saved?.User ?? ""; _password = saved?.Password ?? ""; Mdb = saved?.Mdb ?? "";
        Automatic = saved?.Automatic ?? false; Remember = saved != null;
        ReferenceSummary = _projectSet is { Count: > 1 } ? "Project set: " + string.Join(" · ", _projectSet.Select(item => item.Code ?? item.Name))
            : project.HasReferences ? project.ReferenceSummary : "No additional project libraries.";
        StatusText = "Ready.";
        SignInChanged?.Invoke(this, EventArgs.Empty);
    }
    private LaunchSignIn SignIn() => new() { User = UserName.Trim(), Password = _password, Mdb = Mdb.Trim(), Automatic = Automatic };

    [RelayCommand]
    private async Task LaunchAsync()
    {
        if (IsBusy || SelectedProject?.Project is not { } project || SelectedRoute is not { } route) return;
        await RunLaunch(() => _launcher.LaunchAsync(project, route, SignIn(), Remember, _projectSet, _cancellation!.Token),
            "Opening " + route.Module.Label + " for " + (project.Code ?? project.Name) + "...");
    }
    [RelayCommand]
    private void Cancel() => _cancellation?.Cancel();
    [RelayCommand]
    private async Task OpenModuleAsync()
    {
        if (IsBusy || SelectedRoute is not { } route) return;
        await RunLaunch(() => _launcher.OpenModuleAsync(route, _cancellation!.Token), "Opening " + route.Module.Label + "...");
    }
    private async Task RunLaunch(Func<Task<(bool Success, string Message)>> launch, string status)
    {
        IsBusy = true; _cancellation = new();
        try { StatusText = status; var result = await launch(); StatusText = result.Message; _toasts.Result(result.Success, result.Message); }
        finally { IsBusy = false; _cancellation.Dispose(); _cancellation = null; }
    }
    [RelayCommand]
    private async Task RefreshVariablesAsync()
    {
        if (IsBusy || SelectedProject?.Project is not { } project) return;
        int version = _selectionVersion; IsBusy = true;
        try
        {
            StatusText = "Refreshing project variables...";
            var plan = await _environments.ResolveAsync(project, _projectSet, refresh: true);
            if (version == _selectionVersion) { ReferenceSummary = plan.Summary; StatusText = "Project variables refreshed."; }
        }
        catch (Exception ex) { if (version == _selectionVersion) StatusText = ex.Message; }
        finally { IsBusy = false; }
    }
    [RelayCommand]
    private async Task LoadMdbsAsync()
    {
        if (IsBusy || SelectedProject?.Project is not { } project) return;
        int version = _selectionVersion; IsBusy = true;
        try
        {
            StatusText = "Reading MDBs...";
            AdminCredential? credential = CanUseAdmin && !string.IsNullOrWhiteSpace(UserName) && !string.IsNullOrEmpty(_password)
                ? new(UserName.Trim(), _password) : null;
            var mdbs = await Task.Run(() => App.Services.GetRequiredService<IE3dAdminBridge>().GetMdbsAsync(project, credential));
            if (version != _selectionVersion) return;
            Mdbs.Clear(); foreach (string mdb in mdbs) Mdbs.Add(mdb);
            StatusText = $"Found {mdbs.Count} MDBs.";
        }
        catch (Exception ex) { if (version == _selectionVersion) StatusText = _password.Length == 0 ? ex.Message : ex.Message.Replace(_password, "[redacted]"); }
        finally { IsBusy = false; }
    }
    [RelayCommand]
    private void SaveProfile()
    {
        if (IsBusy || SelectedProject?.Project is not { } project || SelectedRoute is not { } route) return;
        try
        {
            ModuleInitialization.ValidateSignIn(route, SignIn());
            _profiles.Save(project.BatPath, route.Module.Id, SignIn(), Remember);
            StatusText = "Saved this project's module and sign-in preference.";
        }
        catch (Exception ex) { StatusText = ex.Message; }
    }
    [RelayCommand]
    private void ForgetProfile()
    {
        if (IsBusy || SelectedProject?.Project is not { } project || SelectedRoute is not { } route) return;
        try { _profiles.Forget(project.BatPath, route.Module.Id); LoadSignIn(); StatusText = "Saved sign-in removed."; }
        catch (Exception ex) { StatusText = ex.Message; }
    }
    [RelayCommand]
    private void UseAdmin()
    {
        if (IsBusy || !CanUseAdmin || SelectedProject?.Project is not { } project) return;
        var saved = App.Services.GetRequiredService<AdminCredentialStore>().Get(project.Code ?? project.Name);
        if (saved == null) { StatusText = "No saved ADMIN credential for this project."; return; }
        UserName = saved.User; _password = saved.Password; Automatic = true; SignInChanged?.Invoke(this, EventArgs.Empty);
    }
    [RelayCommand]
    private void EditPaths()
    {
        if (!IsBusy && new ModulePathsDialog(_catalog, _modules) { Owner = Application.Current.MainWindow }.ShowDialog() == true) Refresh();
    }
}
