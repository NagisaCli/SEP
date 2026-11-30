using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SEP.App.Models;
using SEP.App.Services;

namespace SEP.App.ViewModels;

/// <summary>
/// Live dashboard state for AVEVA Licensing System (ALS) / Sentinel RMS:
/// real-time active disciplines/boards, live users (who is using which module right now),
/// certificate validity, and local licensing environment bindings.
/// </summary>
public partial class LicensesViewModel : ObservableObject, IDisposable
{
    private readonly LicenseService _licenseService;
    private readonly ToastService _toasts;
    private readonly DispatcherTimer _autoTimer;
    private CancellationTokenSource? _queryCts;
    private LicenseSnapshot? _lastSnapshot;
    private List<LicenseFeatureItem> _allFeatures = new();
    private List<LicenseActiveUserItem> _allUsers = new();
    private bool _isPageVisible;

    [ObservableProperty] private string _server = "192.168.2.250";
    [ObservableProperty] private string _portText = "4545";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedFilter = "All";
    [ObservableProperty] private string _autoRefreshMode = "10s";

    /// <summary>"topology" (live 4-column graph), "users" (who is using what), or "modules" (all modules &amp; certs).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTopologyView))]
    [NotifyPropertyChangedFor(nameof(IsUsersView))]
    [NotifyPropertyChangedFor(nameof(IsModulesView))]
    [NotifyPropertyChangedFor(nameof(IsListSplitView))]
    [NotifyPropertyChangedFor(nameof(InspectorTitle))]
    [NotifyPropertyChangedFor(nameof(InspectorSubtitle))]
    [NotifyPropertyChangedFor(nameof(DisplayedClients))]
    [NotifyPropertyChangedFor(nameof(HasDisplayedClients))]
    [NotifyPropertyChangedFor(nameof(HasSelectedFeature))]
    [NotifyPropertyChangedFor(nameof(HasNoFilteredUsers))]
    [NotifyPropertyChangedFor(nameof(HasNoFilteredFeatures))]
    private string _viewMode = "topology";

    [ObservableProperty] private bool _showIdleInTopology;
    [ObservableProperty] private LicenseTopologyGraph? _topologyGraph;
    [ObservableProperty] private string _topologyHint = "Click any node to trace its full license chain (Workstation → Server → Suite → Module → User).";
    [ObservableProperty] private string _diagnosticVerdict = "Waiting for live probe...";
    [ObservableProperty] private string _diagnosticTone = "Idle";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isBusy;

    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _statusSummary = "Ready";
    [ObservableProperty] private string _lastUpdatedText = "Not queried yet";

    // KPI summaries
    [ObservableProperty] private string _serverHeadline = "Not connected";
    [ObservableProperty] private string _serverSubline = "Waiting for first query";
    [ObservableProperty] private string _featuresHeadline = "0";
    [ObservableProperty] private string _featuresSubline = "No features loaded";
    [ObservableProperty] private string _primarySeatsHeadline = "0 / 0";
    [ObservableProperty] private string _primarySeatsSubline = "Primary E3D pool";
    [ObservableProperty] private string _sessionsHeadline = "0";
    [ObservableProperty] private string _sessionsSubline = "0 active users";

    // numbers behind the KPI words, for the gauges and live dots of the page
    [ObservableProperty] private int _activeBoardCount;
    [ObservableProperty] private int _boardCount;
    [ObservableProperty] private double _primarySeatsPercent;
    [ObservableProperty] private string _primarySeatsLevel = "Idle";
    [ObservableProperty] private int _activeUserCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFeature))]
    [NotifyPropertyChangedFor(nameof(InspectorTitle))]
    [NotifyPropertyChangedFor(nameof(InspectorSubtitle))]
    [NotifyPropertyChangedFor(nameof(DisplayedClients))]
    [NotifyPropertyChangedFor(nameof(HasDisplayedClients))]
    private LicenseFeatureItem? _selectedFeature;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InspectorTitle))]
    [NotifyPropertyChangedFor(nameof(InspectorSubtitle))]
    [NotifyPropertyChangedFor(nameof(DisplayedClients))]
    [NotifyPropertyChangedFor(nameof(HasDisplayedClients))]
    private LicenseActiveUserItem? _selectedUser;

    public ObservableCollection<LicenseDiagnosticStep> DiagnosticSteps { get; } = new();
    public ObservableCollection<LicenseBoardSummary> BoardSummaries { get; } = new();
    public ObservableCollection<LicenseActiveUserItem> FilteredUsers { get; } = new();
    public ObservableCollection<LicenseFeatureItem> FilteredFeatures { get; } = new();
    public ObservableCollection<LicenseClientItem> AllActiveClients { get; } = new();
    public ObservableCollection<LicenseEnvItem> LocalEnvItems { get; } = new();

    public string[] FilterOptions { get; } =
    {
        "All",
        "In Use",
        "E3D & Design",
        "Schematics & Engineering",
        "Electrical",
        "Instrumentation",
        "AVEVA Core",
    };

    public string[] AutoRefreshOptions { get; } = { "Off", "10s", "30s", "60s" };

    public bool IsTopologyView => ViewMode == "topology";
    public bool IsUsersView => ViewMode == "users";
    public bool IsModulesView => ViewMode == "modules";
    public bool IsListSplitView => !IsTopologyView;
    public bool HasSelectedFeature => IsModulesView && SelectedFeature != null;
    public bool HasNoFilteredFeatures => IsModulesView && FilteredFeatures.Count == 0 && !IsBusy;
    public bool HasNoFilteredUsers => IsUsersView && FilteredUsers.Count == 0 && !IsBusy;

    public string TopologyTabLabel => "Topology";
    public string UsersTabLabel => $"Live Users ({FilteredUsers.Count})";
    public string ModulesTabLabel => $"Modules & Certificates ({FilteredFeatures.Count})";

    public string InspectorTitle
    {
        get
        {
            if (IsUsersView && SelectedUser != null) return SelectedUser.Principal;
            if (IsModulesView && SelectedFeature != null) return SelectedFeature.DisplayName;
            return "All Active Checkouts";
        }
    }

    public string InspectorSubtitle
    {
        get
        {
            if (IsUsersView && SelectedUser != null)
                return $"{SelectedUser.BoardsSummary} · {SelectedUser.SessionMeta}";
            if (IsModulesView && SelectedFeature != null)
                return $"{SelectedFeature.Feature} v{SelectedFeature.Version} · {SelectedFeature.SeatSummary}";
            return $"{AllActiveClients.Count} checked-out seat(s) across {_allUsers.Count} active user(s)";
        }
    }

    public IReadOnlyList<LicenseClientItem> DisplayedClients
    {
        get
        {
            if (IsUsersView && SelectedUser != null) return SelectedUser.Sessions;
            if (IsModulesView && SelectedFeature != null) return SelectedFeature.Clients;
            return AllActiveClients;
        }
    }

    public bool HasDisplayedClients => DisplayedClients.Count > 0;

    public LicensesViewModel(LicenseService licenseService, ToastService toasts)
    {
        _licenseService = licenseService;
        _toasts = toasts;

        var (defaultServer, defaultPort) = _licenseService.GetDefaultServer();
        _server = defaultServer;
        _portText = defaultPort.ToString();

        ReloadLocalEnvironment();

        _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _autoTimer.Tick += async (_, _) =>
        {
            if (_isPageVisible && !IsBusy)
                await RefreshInternalAsync(silent: true);
        };
    }

    partial void OnSearchQueryChanged(string value)
    {
        ApplyFilters();
        RebuildTopology();
    }

    partial void OnSelectedFilterChanged(string value)
    {
        UpdateBoardSelectionStates();
        ApplyFilters();
        RebuildTopology();
    }

    partial void OnShowIdleInTopologyChanged(bool value) => RebuildTopology();

    partial void OnAutoRefreshModeChanged(string value) => ConfigureTimer();

    public void OnPageLoaded()
    {
        _isPageVisible = true;
        ReloadLocalEnvironment();
        ConfigureTimer();
        if (_lastSnapshot == null && !IsBusy)
            _ = RefreshInternalAsync(silent: true);
    }

    public void OnPageUnloaded()
    {
        _isPageVisible = false;
        _autoTimer.Stop();
    }

    private void ConfigureTimer()
    {
        _autoTimer.Stop();
        if (!_isPageVisible) return;

        int seconds = AutoRefreshMode switch
        {
            "10s" => 10,
            "30s" => 30,
            "60s" => 60,
            _ => 0,
        };
        if (seconds > 0)
        {
            _autoTimer.Interval = TimeSpan.FromSeconds(seconds);
            _autoTimer.Start();
        }
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => RefreshInternalAsync(silent: false);

    [RelayCommand]
    private void SetViewMode(string mode)
    {
        ViewMode = mode switch
        {
            "topology" => "topology",
            "modules" => "modules",
            _ => "users",
        };
    }

    public void OnTopologyNodeSelected(LicenseTopologyNode? node)
    {
        if (node == null)
        {
            TopologyHint = "Wheel to zoom · Drag canvas to pan · Click any node to trace its full license chain.";
            return;
        }
        TopologyHint = string.IsNullOrWhiteSpace(node.DetailSummary)
            ? $"Tracing: {node.Title} ({node.Subtitle}) · Click canvas to reset."
            : $"{node.Title} — {node.DetailSummary}";
    }

    [RelayCommand]
    private void SelectBoard(string boardName)
    {
        SelectedFilter = string.Equals(SelectedFilter, boardName, StringComparison.OrdinalIgnoreCase)
            ? "All"
            : boardName;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        SelectedFeature = null;
        SelectedUser = null;
    }

    [RelayCommand]
    private void CopyJson()
    {
        if (_lastSnapshot == null)
        {
            _toasts.Warning("No license snapshot to copy yet.");
            return;
        }
        try
        {
            string json = JsonSerializer.Serialize(_lastSnapshot, new JsonSerializerOptions { WriteIndented = true });
            Clipboard.SetText(json);
            _toasts.Success("License snapshot JSON copied to clipboard.");
        }
        catch (Exception ex)
        {
            _toasts.Error($"Clipboard error: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ResetServerToEnv()
    {
        var (defaultServer, defaultPort) = _licenseService.GetDefaultServer();
        Server = defaultServer;
        PortText = defaultPort.ToString();
        _ = RefreshInternalAsync(silent: false);
    }

    private void ReloadLocalEnvironment()
    {
        LocalEnvItems.Clear();
        foreach (var item in _licenseService.ReadLocalEnvironment())
            LocalEnvItems.Add(item);
    }

    private async Task RefreshInternalAsync(bool silent)
    {
        string targetServer = Server.Trim();
        if (string.IsNullOrWhiteSpace(targetServer))
        {
            HasError = true;
            ErrorMessage = "Enter a license server hostname or IP address.";
            return;
        }
        if (!int.TryParse(PortText.Trim(), out int port) || port <= 0 || port > 65535)
        {
            HasError = true;
            ErrorMessage = "Port must be a valid TCP/UDP port number (1-65535).";
            return;
        }

        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = new CancellationTokenSource();
        var ct = _queryCts.Token;

        IsBusy = true;
        HasError = false;
        ErrorMessage = string.Empty;
        StatusSummary = $"Querying {targetServer}:{port}...";

        try
        {
            ReloadLocalEnvironment();
            var snapshot = await _licenseService.QueryAsync(targetServer, port, timeoutSeconds: 5, includeClients: true, ct);
            if (ct.IsCancellationRequested) return;

            _lastSnapshot = snapshot;
            LastUpdatedText = $"Updated {DateTime.Now:HH:mm:ss}";

            if (!snapshot.Ok)
            {
                IsConnected = false;
                HasError = true;
                ErrorMessage = string.IsNullOrWhiteSpace(snapshot.Error)
                    ? $"Unable to query {targetServer}:{port} (error {snapshot.ErrorCode})."
                    : snapshot.Error;
                ServerHeadline = "Offline";
                ServerSubline = $"{targetServer}:{port} · RULES :{snapshot.RulesPort} {(snapshot.RulesPortOpen ? "Open" : "Closed")}";
                StatusSummary = ErrorMessage;
                BuildDiagnostics(snapshot);
                RebuildTopology();
                if (!silent) _toasts.Error(ErrorMessage);
                return;
            }

            IsConnected = true;
            HasError = false;
            ErrorMessage = string.Empty;
            _allFeatures = snapshot.Features;

            string? prevFeatureName = SelectedFeature?.Feature;
            string? prevUserPrincipal = SelectedUser?.Principal;

            AllActiveClients.Clear();
            foreach (var f in _allFeatures)
            {
                foreach (var c in f.Clients)
                {
                    c.FeatureName = f.Feature;
                    c.ModuleDisplayName = f.DisplayName;
                    c.BoardName = f.Category;
                    AllActiveClients.Add(c);
                }
            }

            BuildActiveUsers();
            BuildBoardSummaries();
            UpdateKpis(snapshot);
            ApplyFilters();
            BuildDiagnostics(snapshot);
            RebuildTopology();

            if (!string.IsNullOrEmpty(prevFeatureName))
            {
                SelectedFeature = FilteredFeatures.FirstOrDefault(f => f.Feature == prevFeatureName)
                    ?? _allFeatures.FirstOrDefault(f => f.Feature == prevFeatureName);
            }
            if (!string.IsNullOrEmpty(prevUserPrincipal))
            {
                SelectedUser = FilteredUsers.FirstOrDefault(u => u.Principal.Equals(prevUserPrincipal, StringComparison.OrdinalIgnoreCase))
                    ?? _allUsers.FirstOrDefault(u => u.Principal.Equals(prevUserPrincipal, StringComparison.OrdinalIgnoreCase));
            }

            OnPropertyChanged(nameof(InspectorTitle));
            OnPropertyChanged(nameof(InspectorSubtitle));
            OnPropertyChanged(nameof(DisplayedClients));
            OnPropertyChanged(nameof(HasDisplayedClients));

            StatusSummary = $"Connected to {snapshot.Server}:{snapshot.Port} (RMS {snapshot.RmsVersion}) · {_allUsers.Count} active users";
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer refresh
        }
        catch (Exception ex)
        {
            IsConnected = false;
            HasError = true;
            ErrorMessage = ex.Message;
            ServerHeadline = "Error";
            ServerSubline = $"{targetServer}:{port}";
            StatusSummary = ex.Message;
            App.Log($"LicensesViewModel.Refresh: {ex}");
            if (!silent) _toasts.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasNoFilteredFeatures));
            OnPropertyChanged(nameof(HasNoFilteredUsers));
        }
    }

    private void BuildActiveUsers()
    {
        var grouped = AllActiveClients
            .GroupBy(c => c.Principal, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var sessions = g.OrderBy(s => s.BoardName).ThenBy(s => s.FeatureName).ToList();
                var boards = sessions.Select(s => s.BoardName).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var modules = sessions.Select(s => s.ModuleDisplayName).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                var earliest = sessions
                    .Select(s => s.StartTime)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .OrderBy(t => t, StringComparer.Ordinal)
                    .FirstOrDefault() ?? string.Empty;

                string duration = string.Empty;
                if (DateTime.TryParseExact(earliest, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
                {
                    var span = DateTime.Now - dt;
                    if (span.TotalMinutes < 1) duration = "just now";
                    else if (span.TotalHours < 1) duration = $"{(int)span.TotalMinutes}m";
                    else if (span.TotalDays < 1) duration = $"{(int)span.TotalHours}h {span.Minutes}m";
                    else duration = $"{(int)span.TotalDays}d {span.Hours}h";
                }

                return new LicenseActiveUserItem
                {
                    User = first.User,
                    Host = first.Host,
                    Group = first.Group,
                    CheckoutCount = sessions.Count,
                    EarliestStart = earliest,
                    DurationText = duration,
                    Boards = boards,
                    Modules = modules,
                    Sessions = sessions,
                };
            })
            .OrderByDescending(u => u.CheckoutCount)
            .ThenBy(u => u.User, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _allUsers = grouped;
    }

    private void BuildBoardSummaries()
    {
        string[] orderedBoards =
        {
            "E3D & Design",
            "Schematics & Engineering",
            "Electrical",
            "Instrumentation",
            "AVEVA Core",
        };

        BoardSummaries.Clear();
        foreach (string board in orderedBoards)
        {
            var feats = _allFeatures.Where(f => string.Equals(f.Category, board, StringComparison.OrdinalIgnoreCase)).ToList();
            if (feats.Count == 0) continue;

            var users = feats
                .SelectMany(f => f.Clients)
                .Select(c => c.User)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var primary = feats
                .Where(f => !f.IsUnlimited)
                .OrderByDescending(f => f.InUse)
                .ThenByDescending(f => f.Total)
                .FirstOrDefault()
                ?? feats.OrderByDescending(f => f.InUse).First();

            string usersLine = users.Count == 0
                ? "No active users"
                : users.Count <= 3
                    ? string.Join(", ", users)
                    : $"{string.Join(", ", users.Take(3))} +{users.Count - 3}";

            BoardSummaries.Add(new LicenseBoardSummary
            {
                Name = board,
                FeatureCount = feats.Count,
                ActiveFeatureCount = feats.Count(f => f.InUse > 0),
                ActiveUsersCount = users.Count,
                SeatSummary = primary.SeatSummary,
                UsagePercent = primary.UsagePercent,
                UsageLevel = primary.UsageLevel,
                ActiveUsersLine = usersLine,
                IsSelected = string.Equals(SelectedFilter, board, StringComparison.OrdinalIgnoreCase),
            });
        }
    }

    private void UpdateBoardSelectionStates()
    {
        if (BoardSummaries.Count == 0) return;
        var updated = BoardSummaries.Select(b => new LicenseBoardSummary
        {
            Name = b.Name,
            FeatureCount = b.FeatureCount,
            ActiveFeatureCount = b.ActiveFeatureCount,
            ActiveUsersCount = b.ActiveUsersCount,
            SeatSummary = b.SeatSummary,
            UsagePercent = b.UsagePercent,
            UsageLevel = b.UsageLevel,
            ActiveUsersLine = b.ActiveUsersLine,
            IsSelected = string.Equals(SelectedFilter, b.Name, StringComparison.OrdinalIgnoreCase),
        }).ToList();

        BoardSummaries.Clear();
        foreach (var b in updated) BoardSummaries.Add(b);
    }

    private void UpdateKpis(LicenseSnapshot snapshot)
    {
        ServerHeadline = $"RMS {snapshot.RmsVersion}";
        ServerSubline = $"{snapshot.Server}:{snapshot.Port} · RULES :{snapshot.RulesPort} {(snapshot.RulesPortOpen ? "Open" : "Closed")}";

        int activeBoards = BoardSummaries.Count(b => b.IsActive);
        int permCount = _allFeatures.Count(f => f.IsPermanent);
        FeaturesHeadline = $"{activeBoards} / {BoardSummaries.Count}";
        ActiveBoardCount = activeBoards;
        BoardCount = BoardSummaries.Count;
        FeaturesSubline = permCount == _allFeatures.Count
            ? $"Active boards · {_allFeatures.Count} permanent certs"
            : $"Active boards · {_allFeatures.Count} features";

        var primary = _allFeatures.FirstOrDefault(f => f.Feature.Equals("AVEVA201", StringComparison.OrdinalIgnoreCase))
            ?? _allFeatures.FirstOrDefault(f => f.Feature.Equals("SPG_E3D_MIGRATION", StringComparison.OrdinalIgnoreCase))
            ?? _allFeatures.Where(f => !f.IsUnlimited).OrderByDescending(f => f.InUse).ThenByDescending(f => f.Total).FirstOrDefault();

        if (primary != null)
        {
            PrimarySeatsHeadline = primary.SeatSummary;
            PrimarySeatsSubline = $"{primary.DisplayName} · {primary.AvailableText} free";
            PrimarySeatsPercent = primary.UsagePercent;
            PrimarySeatsLevel = primary.UsageLevel;
        }
        else
        {
            PrimarySeatsHeadline = "0 / 0";
            PrimarySeatsSubline = "No finite pool found";
            PrimarySeatsPercent = 0;
            PrimarySeatsLevel = "Idle";
        }

        int uniqueHosts = _allUsers
            .Select(u => u.Host)
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        SessionsHeadline = _allUsers.Count.ToString();
        ActiveUserCount = _allUsers.Count;
        SessionsSubline = $"{uniqueHosts} host(s) · {AllActiveClients.Count} checkout(s)";
    }

    private void ApplyFilters()
    {
        string q = SearchQuery.Trim();

        // Filter features
        IEnumerable<LicenseFeatureItem> featQuery = _allFeatures;
        if (SelectedFilter == "In Use")
            featQuery = featQuery.Where(f => f.InUse > 0);
        else if (SelectedFilter != "All")
            featQuery = featQuery.Where(f => string.Equals(f.Category, SelectedFilter, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(q))
        {
            featQuery = featQuery.Where(f =>
                f.Feature.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.ParentFeature.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.VendorInfo.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.Clients.Any(c =>
                    c.User.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.Host.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        var orderedFeats = featQuery
            .OrderByDescending(f => f.InUse > 0)
            .ThenByDescending(f => f.InUse)
            .ThenBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        FilteredFeatures.Clear();
        foreach (var item in orderedFeats)
            FilteredFeatures.Add(item);

        // Filter live users
        IEnumerable<LicenseActiveUserItem> userQuery = _allUsers;
        if (SelectedFilter != "All" && SelectedFilter != "In Use")
        {
            userQuery = userQuery.Where(u => u.Boards.Any(b => string.Equals(b, SelectedFilter, StringComparison.OrdinalIgnoreCase)));
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            userQuery = userQuery.Where(u =>
                u.User.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                u.Host.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                u.Boards.Any(b => b.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                u.Modules.Any(m => m.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                u.Sessions.Any(s => s.FeatureName.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        FilteredUsers.Clear();
        foreach (var u in userQuery)
            FilteredUsers.Add(u);

        OnPropertyChanged(nameof(UsersTabLabel));
        OnPropertyChanged(nameof(ModulesTabLabel));
        OnPropertyChanged(nameof(HasNoFilteredFeatures));
        OnPropertyChanged(nameof(HasNoFilteredUsers));
    }

    private void BuildDiagnostics(LicenseSnapshot snapshot)
    {
        DiagnosticSteps.Clear();

        var envServer = LocalEnvItems.FirstOrDefault(e => e.Name == "AVEVA_LICENSE_SERVER_LIST");
        bool envOk = envServer?.IsSet == true;
        DiagnosticSteps.Add(new LicenseDiagnosticStep
        {
            Label = "1. Local Env",
            Value = envOk ? "Configured" : "Not Set",
            Detail = envOk ? envServer!.Value : "AVEVA_LICENSE_SERVER_LIST is empty",
            Status = envOk ? "Ok" : "Warn",
        });

        DiagnosticSteps.Add(new LicenseDiagnosticStep
        {
            Label = $"2. UDP {snapshot.Port} (RMS)",
            Value = snapshot.Ok ? $"OK · {snapshot.RmsLatencyMs}ms" : "Unreachable",
            Detail = snapshot.Ok ? $"Sentinel RMS {snapshot.RmsVersion}" : snapshot.Error,
            Status = snapshot.Ok ? "Ok" : "Fail",
        });

        DiagnosticSteps.Add(new LicenseDiagnosticStep
        {
            Label = $"3. TCP {snapshot.RulesPort} (RULES)",
            Value = snapshot.RulesPortOpen ? $"Open · {snapshot.RulesLatencyMs}ms" : "Blocked",
            Detail = snapshot.RulesPortOpen ? "ALS RULES heartbeat port reachable" : "Firewall or ALS RULES service down",
            Status = snapshot.RulesPortOpen ? "Ok" : "Fail",
        });

        var finite = _allFeatures.Where(f => !f.IsUnlimited && f.Total > 0).ToList();
        var fullPools = finite.Where(f => f.InUse >= f.Total).ToList();
        var highPools = finite.Where(f => f.InUse < f.Total && (double)f.InUse / f.Total >= 0.75).ToList();
        var expired = _allFeatures.Where(f => !f.IsPermanent && DateTime.TryParse(f.Expires, out var d) && d.Date < DateTime.Today).ToList();

        string poolStatus = !snapshot.Ok ? "Fail"
            : (fullPools.Count > 0 || expired.Count > 0) ? "Fail"
            : highPools.Count > 0 ? "Warn"
            : "Ok";
        string poolValue = !snapshot.Ok ? "Unavailable"
            : expired.Count > 0 ? $"{expired.Count} Expired"
            : fullPools.Count > 0 ? $"{fullPools.Count} Pool Full"
            : highPools.Count > 0 ? $"{highPools.Count} High Load"
            : "Healthy";

        DiagnosticSteps.Add(new LicenseDiagnosticStep
        {
            Label = "4. Cert Pools",
            Value = poolValue,
            Detail = snapshot.Ok ? $"{_allFeatures.Count} certs · {_allUsers.Count} active users" : "No certificate data",
            Status = poolStatus,
        });

        if (!snapshot.Ok)
        {
            DiagnosticTone = "Fail";
            DiagnosticVerdict = snapshot.RulesPortOpen
                ? $"RMS UDP {snapshot.Port} unreachable (TCP {snapshot.RulesPort} is open — check UDP firewall on {snapshot.Server})"
                : $"Network/Server unreachable: cannot contact {snapshot.Server}:{snapshot.Port} or RULES :{snapshot.RulesPort}";
        }
        else if (!snapshot.RulesPortOpen)
        {
            DiagnosticTone = "Fail";
            DiagnosticVerdict = $"RULES port TCP {snapshot.RulesPort} is blocked — E3D modules may fail to keep sessions alive";
        }
        else if (expired.Count > 0)
        {
            DiagnosticTone = "Fail";
            DiagnosticVerdict = $"Certificate expired: {string.Join(", ", expired.Select(e => e.Feature).Take(3))}";
        }
        else if (fullPools.Count > 0)
        {
            DiagnosticTone = "Fail";
            DiagnosticVerdict = $"Seats exhausted on {string.Join(", ", fullPools.Select(f => $"{f.DisplayName} ({f.InUse}/{f.Total})").Take(2))}";
        }
        else if (highPools.Count > 0)
        {
            DiagnosticTone = "Warn";
            DiagnosticVerdict = $"High utilization on {string.Join(", ", highPools.Select(f => $"{f.DisplayName} ({f.InUse}/{f.Total})").Take(2))}";
        }
        else
        {
            DiagnosticTone = "Ok";
            DiagnosticVerdict = $"All layers healthy · {snapshot.Server}:{snapshot.Port} ({snapshot.RmsLatencyMs}ms) · {_allUsers.Count} active user(s)";
        }
    }

    private void RebuildTopology()
    {
        var graph = new LicenseTopologyGraph();
        var snap = _lastSnapshot;
        string targetServer = snap?.Server ?? Server;
        int targetPort = snap?.Port ?? (int.TryParse(PortText, out int p) ? p : 4545);
        int rulesPort = snap?.RulesPort ?? (targetPort + 1);

        var envServer = LocalEnvItems.FirstOrDefault(e => e.Name == "AVEVA_LICENSE_SERVER_LIST");
        bool envOk = envServer?.IsSet == true;

        // Column 0: This PC + License Server
        graph.Nodes.Add(new LicenseTopologyNode
        {
            Id = "pc",
            Column = 0,
            Title = Environment.MachineName,
            Subtitle = "This Workstation",
            Meta = envOk ? envServer!.Value : "AVEVA_LICENSE_SERVER_LIST unset",
            BadgeText = envOk ? "ENV OK" : "ENV WARN",
            Tone = envOk ? "Ok" : "Warn",
            DetailSummary = $"Workstation {Environment.MachineName} · {(envOk ? envServer!.Value : "Env unset")}",
            DetailLines = new List<string>
            {
                $"Host: {Environment.MachineName}",
                $"AVEVA_LICENSE_SERVER_LIST: {(envOk ? envServer!.Value : "(not set)")}",
                $"Scope: {envServer?.Scope ?? "Unset"}",
            },
        });

        bool serverOk = snap?.Ok == true;
        bool rulesOk = snap?.RulesPortOpen == true;
        string serverTone = !serverOk ? "Fail" : !rulesOk ? "Warn" : "Ok";

        graph.Nodes.Add(new LicenseTopologyNode
        {
            Id = "server",
            Column = 0,
            Title = targetServer,
            Subtitle = serverOk ? $"AVEVA ALS · Sentinel RMS {snap!.RmsVersion}" : "License Server Offline",
            Meta = serverOk ? $"UDP {targetPort}: {snap!.RmsLatencyMs}ms   |   TCP {rulesPort}: {snap.RulesLatencyMs}ms" : (snap?.Error ?? "Not connected"),
            BadgeText = serverOk ? (rulesOk ? "ONLINE" : "RULES ERR") : "OFFLINE",
            Tone = serverTone,
            PointChips = serverOk
                ? new List<string> { $"UDP {targetPort} RMS · {snap!.RmsLatencyMs}ms", $"TCP {rulesPort} RULES · {(rulesOk ? $"{snap.RulesLatencyMs}ms" : "BLOCKED")}" }
                : new List<string> { $"UDP {targetPort} OFFLINE", $"TCP {rulesPort} {(rulesOk ? "OPEN" : "CLOSED")}" },
            DetailSummary = serverOk ? $"{targetServer}:{targetPort} (RMS {snap!.RmsVersion}) · {_allFeatures.Count} certs" : (snap?.Error ?? "Offline"),
            DetailLines = new List<string>
            {
                $"Server: {targetServer}",
                $"RMS Port: UDP {targetPort} ({(serverOk ? $"OK, {snap!.RmsLatencyMs}ms" : "Unreachable")})",
                $"RULES Port: TCP {rulesPort} ({(rulesOk ? $"Open, {snap!.RulesLatencyMs}ms" : "Blocked")})",
                $"Loaded Certificates: {_allFeatures.Count} features · {_allUsers.Count} active user(s)",
            },
        });

        string linkLabel = serverOk
            ? $"UDP {targetPort} ({snap!.RmsLatencyMs}ms) · TCP {rulesPort}"
            : $"UDP {targetPort} FAIL";
        graph.Edges.Add(new LicenseTopologyEdge
        {
            FromId = "pc",
            ToId = "server",
            Label = linkLabel,
            Tone = serverTone,
        });

        if (!serverOk || _allFeatures.Count == 0)
        {
            TopologyGraph = graph;
            return;
        }

        // Determine parent suites in the current feature set
        var parentNames = _allFeatures
            .Select(f => f.ParentFeature)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Choose which modules (Col 2) to show:
        // - Always include active modules (excluding pure parent suites that have active children)
        // - If ShowIdleInTopology is true, include all filtered non-parent modules
        var activeFeatures = FilteredFeatures.Where(f => f.InUse > 0).ToList();
        var modulesToShow = ShowIdleInTopology
            ? FilteredFeatures.Where(f => !parentNames.Contains(f.Feature)).ToList()
            : activeFeatures.Where(f => !parentNames.Contains(f.Feature)).ToList();

        // If a parent suite itself has active clients with no active child, include it as a module too
        foreach (var pf in activeFeatures.Where(f => parentNames.Contains(f.Feature)))
        {
            bool hasActiveChild = modulesToShow.Any(m => string.Equals(m.ParentFeature, pf.Feature, StringComparison.OrdinalIgnoreCase) && m.InUse > 0);
            if (!hasActiveChild && !modulesToShow.Contains(pf))
                modulesToShow.Add(pf);
        }

        // If nobody is active at all and ShowIdleInTopology is false, show key finite modules so the topology isn't empty
        if (modulesToShow.Count == 0)
        {
            modulesToShow = FilteredFeatures
                .Where(f => !parentNames.Contains(f.Feature) && !f.IsUnlimited)
                .Take(6)
                .ToList();
        }

        // Build Column 1 (Suites / Parent Pools)
        var suiteIdsAdded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool needStandalone = false;

        foreach (var mod in modulesToShow)
        {
            if (!string.IsNullOrWhiteSpace(mod.ParentFeature))
            {
                string pName = mod.ParentFeature;
                if (suiteIdsAdded.Add(pName))
                {
                    var pFeat = _allFeatures.FirstOrDefault(f => f.Feature.Equals(pName, StringComparison.OrdinalIgnoreCase));
                    string sTone = pFeat == null ? "Idle"
                        : pFeat.UsageLevel == "Full" ? "Fail"
                        : pFeat.UsageLevel == "High" ? "Warn"
                        : pFeat.InUse > 0 ? "Active" : "Idle";
                    graph.Nodes.Add(new LicenseTopologyNode
                    {
                        Id = $"suite:{pName}",
                        Column = 1,
                        Title = pFeat?.DisplayName ?? pName,
                        Subtitle = pName,
                        Meta = pFeat != null ? $"{pFeat.SeatSummary} · {pFeat.AvailableText} free" : "",
                        BadgeText = pFeat?.ExpiryLabel ?? "Suite",
                        Tone = sTone,
                        UsagePercent = pFeat?.UsagePercent,
                        TotalSeats = pFeat?.Total ?? 0,
                        InUseSeats = pFeat?.InUse ?? 0,
                        DetailSummary = pFeat != null ? $"{pName} · {pFeat.SeatSummary} · {pFeat.ExpiryLabel}" : pName,
                        DetailLines = pFeat != null
                            ? new List<string>
                            {
                                $"Purpose: {pFeat.Purpose}",
                                $"Suite Code: {pFeat.Feature} (v{pFeat.Version})",
                                $"Seats: {pFeat.SeatSummary} (Free: {pFeat.AvailableText}, Reserved: {pFeat.Reserved})",
                                $"Validity: {pFeat.StartDate} → {pFeat.ExpiryLabel}",
                                $"Certificate: {pFeat.VendorInfo}",
                            }
                            : new List<string> { $"Suite Code: {pName}" },
                    });
                    graph.Edges.Add(new LicenseTopologyEdge
                    {
                        FromId = "server",
                        ToId = $"suite:{pName}",
                        Tone = sTone,
                    });
                }
            }
            else
            {
                needStandalone = true;
            }
        }

        if (needStandalone)
        {
            var standaloneMods = modulesToShow.Where(m => string.IsNullOrWhiteSpace(m.ParentFeature)).ToList();
            int activeStandalone = standaloneMods.Count(m => m.InUse > 0);
            string sTone = activeStandalone > 0 ? "Active" : "Idle";
            graph.Nodes.Add(new LicenseTopologyNode
            {
                Id = "suite:STANDALONE",
                Column = 1,
                Title = "Shared & Standalone",
                Subtitle = "Direct Feature Pools",
                Meta = $"{activeStandalone} active / {standaloneMods.Count} shown",
                BadgeText = "DIRECT",
                Tone = sTone,
            });
            graph.Edges.Add(new LicenseTopologyEdge
            {
                FromId = "server",
                ToId = "suite:STANDALONE",
                Tone = sTone,
            });
        }

        // Build Column 2 (Modules) + Suite -> Module edges
        var shownModuleCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in modulesToShow)
        {
            shownModuleCodes.Add(mod.Feature);
            string mTone = mod.UsageLevel == "Full" ? "Fail"
                : mod.UsageLevel == "High" ? "Warn"
                : mod.InUse > 0 ? "Active" : "Idle";
            string modId = $"mod:{mod.Feature}";
            string suiteId = !string.IsNullOrWhiteSpace(mod.ParentFeature)
                ? $"suite:{mod.ParentFeature}"
                : "suite:STANDALONE";

            int userCnt = mod.Clients.Select(c => c.Principal).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            string modDetail = mod.InUse > 0
                ? $"{mod.Feature} v{mod.Version} · {mod.SeatSummary} ({mod.AvailableText} free) · {userCnt} user(s) · {mod.ExpiryLabel}"
                : $"{mod.Feature} v{mod.Version} · {mod.SeatSummary} · Idle · {mod.ExpiryLabel}";

            graph.Nodes.Add(new LicenseTopologyNode
            {
                Id = modId,
                Column = 2,
                Title = mod.DisplayName,
                Subtitle = $"{mod.Feature} · {mod.Category}",
                Meta = $"{mod.SeatSummary} · {mod.AvailableText} free",
                BadgeText = mod.InUse > 0 ? $"{userCnt} users · {mod.ExpiryLabel}" : mod.ExpiryLabel,
                Tone = mTone,
                UsagePercent = mod.UsagePercent,
                TotalSeats = mod.Total,
                InUseSeats = mod.InUse,
                DetailSummary = modDetail,
                DetailLines = new List<string>
                {
                    $"Purpose: {mod.Purpose}",
                    $"Feature: {mod.Feature} (v{mod.Version}) · {mod.Category}",
                    $"Seats: {mod.SeatSummary} (Free: {mod.AvailableText}, Reserved: {mod.Reserved})",
                    $"Validity: {mod.StartDate} → {mod.ExpiryLabel}",
                    $"Active Users: {(mod.HasActiveUsersPreview ? mod.ActiveUsersPreview : "None")}",
                    $"Certificate: {mod.VendorInfo}",
                },
            });
            graph.Edges.Add(new LicenseTopologyEdge
            {
                FromId = suiteId,
                ToId = modId,
                SeatCount = mod.InUse,
                Label = mod.InUse > 0 ? $"{mod.InUse}pt" : "",
                Tone = mTone,
            });
        }

        // Build Column 3 (Live Users) + Module -> User edges with explicit per-module seat points
        foreach (var u in FilteredUsers)
        {
            var matchedSessions = u.Sessions
                .Where(s => shownModuleCodes.Contains(s.FeatureName))
                .ToList();

            if (matchedSessions.Count == 0) continue;

            var byModule = matchedSessions
                .GroupBy(s => s.FeatureName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Code = g.Key,
                    Name = g.First().ModuleDisplayName,
                    Count = g.Count(),
                    Earliest = g.Select(x => x.StartTime).Where(t => !string.IsNullOrWhiteSpace(t)).OrderBy(t => t).FirstOrDefault() ?? "",
                })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string userId = $"user:{u.Principal}";
            int effectiveSeats = byModule.Sum(x => x.Count);
            var chips = byModule.Select(x => $"{x.Name} ×{x.Count}").ToList();
            string detail = $"{u.Host} · {effectiveSeats} seat point(s) · {string.Join(", ", chips)} · since {u.EarliestStart}";

            var detailLines = new List<string>
            {
                $"User: {u.User}   Host: {u.Host}",
                $"Total Occupied Points: {effectiveSeats} seat(s) · Active since {u.EarliestStart} ({u.DurationText})",
            };
            foreach (var m in byModule)
                detailLines.Add($"  • {m.Name} ({m.Code}): ×{m.Count} seat(s) since {m.Earliest}");

            graph.Nodes.Add(new LicenseTopologyNode
            {
                Id = userId,
                Column = 3,
                Title = u.User,
                Subtitle = u.Host,
                Meta = $"Since {u.EarliestStart}",
                BadgeText = $"{effectiveSeats} pt · {u.DurationText}",
                Tone = "Active",
                PointChips = chips,
                DetailSummary = detail,
                DetailLines = detailLines,
            });

            foreach (var m in byModule)
            {
                graph.Edges.Add(new LicenseTopologyEdge
                {
                    FromId = $"mod:{m.Code}",
                    ToId = userId,
                    SeatCount = m.Count,
                    Label = $"×{m.Count}",
                    Tone = "Active",
                });
            }
        }

        TopologyGraph = graph;
    }

    public void Dispose()
    {
        _autoTimer.Stop();
        _queryCts?.Cancel();
        _queryCts?.Dispose();
    }
}
