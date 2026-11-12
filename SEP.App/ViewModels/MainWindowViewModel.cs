using System;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SEP.App.Localization;
using SEP.App.Resources;
using SEP.App.Services;

namespace SEP.App.ViewModels;

/// <summary>Shell state: what E3D is currently set up to load, the launch actions and the sidebar counts.</summary>
public partial class MainWindowViewModel : ObservableObject
{
    private readonly IProjectCatalog _catalog;
    private readonly SessionService _sessions;
    private readonly ToastService _toasts;

    [ObservableProperty]
    private string _activeProjectCode = Strings.Main_NoActiveProject;

    [ObservableProperty]
    private string _activeProjectStatus = Strings.Main_StatusPending;

    /// <summary>"single" / "all" / "library" / "" — drives the icon next to the active label.</summary>
    [ObservableProperty]
    private string _activeMode = string.Empty;

    [ObservableProperty]
    private bool _isE3dRunning;

    /// <summary>Caption under the product name in the navigation pane: the configured E3D version.</summary>
    [ObservableProperty]
    private string _e3dVersionLabel = string.Empty;

    /// <summary>Counts next to the sidebar entries: every project in the workbench, and the starred ones.</summary>
    [ObservableProperty]
    private int _projectCount;

    [ObservableProperty]
    private int _myCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LaunchActiveProjectCommand))]
    [NotifyCanExecuteChangedFor(nameof(LaunchAllMineCommand))]
    [NotifyCanExecuteChangedFor(nameof(LaunchE3dOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(LaunchProjectModuleCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = Strings.Common_Ready;

    public MainWindowViewModel(IProjectCatalog catalog, SessionService sessions, ToastService toasts)
    {
        _catalog = catalog;
        _sessions = sessions;
        _toasts = toasts;

        RefreshActiveProject();
        _catalog.Changed += (_, _) => OnUiThread(RefreshActiveProject);

        // Singleton view-model: re-render the cached status texts when the UI language changes.
        Loc.Instance.LanguageChanged += (_, _) =>
        {
            RefreshActiveProject();
            if (!IsBusy) StatusMessage = Strings.Common_Ready;
        };

        // SessionService already lists the processes every 15 s (off the UI thread); the title-bar badge follows it
        // instead of running a second poll of its own.
        _sessions.E3dRunningChanged += (_, _) => OnUiThread(() => IsE3dRunning = _sessions.IsE3dRunning());
        _ = Task.Run(() => _sessions.IsE3dRunning()).ContinueWith(t => { if (t.IsCompletedSuccessfully) OnUiThread(() => IsE3dRunning = t.Result); });
    }

    private static void OnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void RefreshActiveProject()
    {
        string? version = _catalog.Paths.E3dVersion;
        E3dVersionLabel = string.IsNullOrWhiteSpace(version) ? Strings.Main_E3dVersionUnknown : version.Trim();
        ProjectCount = _catalog.Projects.Count(p => !p.IsSharedLibrary);
        MyCount = _catalog.MyProjects.Count(p => !p.IsSharedLibrary);

        string last = _catalog.Data.Settings.LastLaunched;
        string mode = _catalog.Data.Settings.LastMode ?? string.Empty;
        ActiveMode = mode;
        if (string.IsNullOrEmpty(last))
        {
            ActiveProjectCode = Strings.Main_NoActiveProjectSet;
            ActiveProjectStatus = Strings.Main_StatusPending;
            return;
        }
        ActiveProjectCode = mode == "all" ? Strings.Launch_AllName : last;
        ActiveProjectStatus = mode switch
        {
            "all" => string.Format(Strings.My_CountFormat, _catalog.MyProjects.Count(p => !p.IsSharedLibrary)),
            "library" => Strings.Main_ModeLibrary,
            _ => Strings.Common_Ready,
        };
    }

    private bool NotBusy() => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void LaunchProjectModule()
    {
        try { Views.Pages.ModulesPage.ShowFor(_catalog.ActiveProject); }
        catch (Exception ex) { _toasts.Error(ex.Message); }
    }

    /// <summary>Primary launcher always exposes project and module selection.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task LaunchActiveProjectAsync()
    {
        IsBusy = true;
        try
        {
            LaunchProjectModule();
            await Task.CompletedTask;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task LaunchAllMineAsync()
    {
        IsBusy = true;
        try
        {
            var projects = _catalog.MyProjects.Where(project => !project.IsSharedLibrary).ToList();
            if (projects.Count == 0) { _toasts.Warning(Strings.Launch_NoMyProjects); return; }
            Views.Pages.ModulesPage.ShowFor(projects[0], projects);
            await Task.CompletedTask;
        }
        catch (Exception ex) { _toasts.Error(ex.Message); }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task LaunchE3dOnlyAsync()
    {
        IsBusy = true;
        try
        {
            var modules = (ModuleCatalog)App.Services.GetService(typeof(ModuleCatalog))!;
            var launcher = (ModuleLaunchService)App.Services.GetService(typeof(ModuleLaunchService))!;
            var res = await launcher.OpenModuleAsync(modules.Route("monitor"));
            StatusMessage = res.Message;
            _toasts.Result(res.Success, res.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
