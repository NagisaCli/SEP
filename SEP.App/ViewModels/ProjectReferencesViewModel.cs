using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SEP.App.Models;
using SEP.App.Services;

namespace SEP.App.ViewModels;

public sealed record ProjectRoleOption(string Value, string Label);

public partial class ProjectReferenceOption : ObservableObject
{
    public ProjectReferenceRecord Reference { get; init; } = new();
    public string Title { get; init; } = string.Empty;
    public string SourcePath => Reference.BatPath ?? "Source not resolved. Select a matching registered library below.";
    public string Evidence => Reference.Databases.Count > 0 ? string.Join("\n", Reference.Databases) : "Manually selected startup reference";
    public bool IsUnresolved => string.IsNullOrEmpty(Reference.BatPath);
    [ObservableProperty] private bool _isSelected;
}

public partial class ProjectReferencesViewModel : ObservableObject
{
    private readonly IProjectCatalog _catalog;
    private readonly ProjectDependencyDiscovery _discovery;
    private readonly ProjectItem _project;
    private string? _scannedAt;
    private string? _detectedRole;
    public string Title => "References · " + _project.Title;
    public ObservableCollection<ProjectReferenceOption> Options { get; } = new();
    public ICollectionView OptionsView { get; }
    public IReadOnlyList<ProjectRoleOption> Roles { get; } = new[]
    {
        new ProjectRoleOption("auto", "Automatic"), new ProjectRoleOption("project", "Project"), new ProjectRoleOption("library", "Shared library")
    };
    [ObservableProperty] private ProjectRoleOption _selectedRole;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _scanMessage = "Scan the project's registered foreign databases, or select multiple sources manually.";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private bool _isScanning;
    public bool CanSave => !IsScanning;
    partial void OnSearchTextChanged(string value) => OptionsView.Refresh();

    public ProjectReferencesViewModel(IProjectCatalog catalog, ProjectDependencyDiscovery discovery, ProjectItem project)
    {
        _catalog = catalog; _discovery = discovery; _project = project;
        _selectedRole = Roles.First(r => r.Value == project.Role);
        _detectedRole = project.DetectedRole;
        _scannedAt = catalog.Data.ProjectMeta.GetValueOrDefault(project.Id)?.ReferencesScannedAt;
        if (_scannedAt != null) ScanMessage = "Last native scan: " + _scannedAt;
        RebuildOptions(project.References);
        OptionsView = CollectionViewSource.GetDefaultView(Options);
        OptionsView.Filter = item => item is ProjectReferenceOption option && (SearchText.Length == 0
            || option.Title.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
            || option.SourcePath.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
    }

    private void RebuildOptions(IEnumerable<ProjectReferenceRecord> references)
    {
        var saved = references.Select(r => r.Copy()).ToList();
        Options.Clear();
        foreach (var candidate in _catalog.Projects.Where(p => p.Id != _project.Id
            && (string.IsNullOrEmpty(p.Code) || !string.Equals(p.Code, _project.Code, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(p => p.IsSharedLibrary).ThenBy(p => p.Code ?? p.Name).ThenBy(p => p.BatPath))
        {
            var existing = saved.FirstOrDefault(r => string.Equals(r.BatPath, candidate.BatPath, StringComparison.OrdinalIgnoreCase));
            Options.Add(new ProjectReferenceOption
            {
                Title = (candidate.Code ?? candidate.Name) + " · " + candidate.Title + (candidate.IsSharedLibrary ? " · Shared library" : ""),
                Reference = existing ?? new ProjectReferenceRecord { Code = candidate.Code ?? candidate.Name, BatPath = candidate.BatPath },
                IsSelected = existing != null
            });
        }
        foreach (var missing in saved.Where(r => r.BatPath == null || !Options.Any(o => string.Equals(o.Reference.BatPath, r.BatPath, StringComparison.OrdinalIgnoreCase))).ToList())
            Options.Insert(0, new ProjectReferenceOption { Title = missing.Code + " · Missing or unresolved source", Reference = missing, IsSelected = true });
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task ScanAsync()
    {
        IsScanning = true;
        ScanMessage = "Reading registered database references through AVEVA ADMIN...";
        try
        {
            var previous = Options.Where(o => o.IsSelected).Select(o => o.Reference.Copy()).ToList();
            var result = await _discovery.ScanAsync(_project);
            foreach (var detected in result.References.Where(r => string.IsNullOrEmpty(r.BatPath)))
            {
                var pinned = previous.FirstOrDefault(r => r.Code == detected.Code && r.BatPath != null);
                if (pinned != null && _catalog.Projects.Any(p => string.Equals(p.BatPath, pinned.BatPath, StringComparison.OrdinalIgnoreCase)))
                    detected.BatPath = pinned.BatPath;
            }
            var merged = result.References.Concat(previous.Where(r => r.Source == "manual"
                && !result.References.Any(found => found.Code == r.Code))).ToList();
            RebuildOptions(merged);
            _detectedRole = result.DetectedRole;
            _scannedAt = SepPaths.NowIso();
            ScanMessage = result.Message + " Detected role: " + (result.DetectedRole == "library" ? "Shared library." : "Project.");
        }
        catch (Exception ex) { ScanMessage = "Scan failed. Existing references were retained. " + ex.Message; }
        finally { IsScanning = false; }
    }

    public bool Save()
    {
        if (IsScanning) return false;
        var selected = Options.Where(o => o.IsSelected).Select(o => o.Reference.Copy()).ToList();
        var resolvedCodes = selected.Where(r => r.BatPath != null).Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        selected.RemoveAll(r => r.BatPath == null && resolvedCodes.Contains(r.Code));
        var conflict = selected.Where(r => r.BatPath != null).GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Select(r => r.BatPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
        if (conflict != null) { ScanMessage = "Choose one source for " + conflict.Key + "; multiple versions cannot share the same project code."; return false; }
        _catalog.UpdateProjectMeta(_project, new ProjectMetaUpdate
        {
            Role = SelectedRole.Value, DetectedRole = _detectedRole, References = selected, ReferencesScannedAt = _scannedAt
        });
        return true;
    }
}
