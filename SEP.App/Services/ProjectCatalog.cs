using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SEP.App.Models;
using SEP.App.Resources;

namespace SEP.App.Services;

public sealed class ProjectCatalog : IProjectCatalog, IDisposable
{
    private static readonly TimeSpan LibraryScanTimeout = TimeSpan.FromSeconds(12);   // same as rescan_library(timeout=12)
    private static readonly TimeSpan ScanReuseWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>Same palette as e3d_store.CATEGORY_COLORS, assigned round-robin to new categories.</summary>
    private static readonly string[] CategoryColors =
    {
        "#4f8cff", "#2dd4a7", "#f5b85c", "#ff5d6c", "#b07bff", "#36b6e8", "#ff8f6b", "#8bd66b", "#e86b9a", "#9aa8ff",
    };

    private readonly SepDataStore _store;
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly Timer _saveTimer;
    private int _savePending;
    private Task? _runningScan;
    private int _activeScans;
    private readonly HashSet<string> _scansInFlight = new();
    private DateTime _lastFullScan = DateTime.MinValue;
    private List<LibraryItem> _libraries = new();
    private List<ProjectItem> _projects = new();
    private List<ProjectItem> _myProjects = new();
    private List<CategoryInfo> _categories = new();
    private List<string> _allTags = new();

    public SepData Data { get; }
    public E3dPathsConfig Paths { get; }
    public IReadOnlyList<LibraryItem> Libraries => _libraries;
    public IReadOnlyList<ProjectItem> Projects => _projects;
    public IReadOnlyList<ProjectItem> MyProjects => _myProjects;
    public IReadOnlyList<CategoryInfo> Categories => _categories;
    public IReadOnlyList<string> AllTags => _allTags;
    public IReadOnlyList<NotificationRecord> ActiveNotifications => Data.Notifications.Where(n => !n.Dismissed).ToList();
    public bool IsScanning { get; private set; }
    public ProjectItem? ActiveProject => _projects.FirstOrDefault(p => p.IsActive);

    public string LocalProjectsDir
    {
        get
        {
            string dir = SepPaths.Normalize(Data.Settings.LocalProjectsDir);
            if (dir.Length == 0) dir = SepPaths.Normalize(Paths.ProjectsDir);
            return dir.Length == 0 ? Path.Combine(E3dLocator.AvevaRoot(Paths.InstallDir) ?? @"D:\AVEVA", "Projects", "E3D3.1") : dir;
        }
    }

    public event EventHandler? Changed;
    public event EventHandler? ScanStateChanged;

    public ProjectCatalog(SepDataStore store)
    {
        _store = store;
        Data = store.LoadData();
        Paths = store.LoadPaths();
        if (string.IsNullOrWhiteSpace(Data.Settings.LocalProjectsDir))
            Data.Settings.LocalProjectsDir = LocalProjectsDir;   // same default the Python store fills in
        CleanCategories();
        RebuildModels();
        _saveTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();   // Environment.Exit paths skip Application.OnExit
    }

    // ── model building (cache → UI items) ────────────────────────────────────────

    /// <summary>
    /// Maps the cached records to UI items. Existing <see cref="ProjectItem"/> instances are updated in place when
    /// the same project is still there, so cards keep their lock/session state and the UI does not flicker.
    /// </summary>
    private void RebuildModels()
    {
        List<LibraryItem> libs;
        List<ProjectItem> projs;
        lock (_gate)
        {
            var previousLibs = _libraries.ToDictionary(l => l.Id, l => l);
            libs = Data.Libraries.Select(r =>
            {
                string name = string.IsNullOrWhiteSpace(r.Name) ? r.Path : r.Name;
                // Same library as before: update it in place, so the page keeps its group and cards instead of
                // re-creating every card on each change (a favourite toggle used to rebuild the whole page).
                if (previousLibs.TryGetValue(r.Id, out var old) && old.Name == name && old.Path == r.Path)
                {
                    old.IsCollection = r.Type != "project";
                    old.LastError = string.IsNullOrWhiteSpace(r.LastError) ? null : r.LastError;
                    old.LastScan = SepPaths.ParseIso(r.LastScan);
                    return old;
                }
                var item = new LibraryItem
                {
                    Id = r.Id,
                    Name = name,
                    Path = r.Path,
                    IsUnc = SepPaths.IsUnc(r.Path),
                    IsCollection = r.Type != "project",
                    LastError = string.IsNullOrWhiteSpace(r.LastError) ? null : r.LastError,
                    LastScan = SepPaths.ParseIso(r.LastScan),
                };
                if (old != null)
                {
                    item.IsExpanded = old.IsExpanded;
                    item.IsScanning = old.IsScanning;
                }
                return item;
            }).ToList();

            var libById = libs.ToDictionary(l => l.Id, l => l);
            var libByPath = libs.GroupBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var mineIds = new HashSet<string>(Data.MyProjects.Select(m => m.Id));
            var mineBats = new HashSet<string>(Data.MyProjects.Select(m => SepPaths.Normalize(m.BatPath)), StringComparer.OrdinalIgnoreCase);
            string active = Data.Settings.LastLaunched ?? string.Empty;
            bool singleMode = Data.Settings.LastMode is "single" or "temp" or "";
            var previous = _projects.ToDictionary(p => p.Id, p => p);
            var categories = _categories.ToDictionary(c => c.Id, c => c);

            projs = new List<ProjectItem>();
            foreach (var r in Data.AllProjectsCache)
            {
                LibraryItem? lib = null;
                if (r.LibId != null) libById.TryGetValue(r.LibId, out lib);
                lib ??= libByPath.GetValueOrDefault(r.LibPath);
                if (lib == null) continue;   // orphaned cache entry (library removed)

                if (!previous.TryGetValue(r.Id, out var item)
                    || !string.Equals(item.BatPath, r.BatPath, StringComparison.OrdinalIgnoreCase)
                    || item.LibraryId != lib.Id)
                {
                    item = new ProjectItem
                    {
                        Id = r.Id,
                        Name = r.Name,
                        BatPath = r.BatPath,
                        ProjectDir = r.ProjectDir ?? (Path.GetDirectoryName(r.BatPath) ?? r.LibPath),
                        LibraryId = lib.Id,
                        LibraryName = lib.Name,
                        IsUnc = SepPaths.IsUnc(r.BatPath),
                        DiscoveredAt = SepPaths.ParseIso(r.DiscoveredAt),
                    };
                }
                item.Code = r.Code;
                ApplyMeta(item, categories);
                item.IsFavorite = mineIds.Contains(r.Id) || mineBats.Contains(r.BatPath);
                item.IsActive = singleMode && active.Length > 0 && string.Equals(r.Name, active, StringComparison.OrdinalIgnoreCase);
                item.IsCached = lib.LastError != null;
                projs.Add(item);
            }
            // indexed once: this runs after every library of a scan, and the old per-library Count() was O(L×P)
            var counts = new Dictionary<string, int>();
            var byId = new Dictionary<string, ProjectItem>();
            var byBat = new Dictionary<string, ProjectItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in projs)
            {
                counts[p.LibraryId] = counts.GetValueOrDefault(p.LibraryId) + 1;
                byId.TryAdd(p.Id, p);
                byBat.TryAdd(p.BatPath, p);
            }
            foreach (var lib in libs)
                lib.ProjectCount = counts.GetValueOrDefault(lib.Id);

            _libraries = libs;
            _projects = projs;
            var groupById = Data.MyProjectGroups.ToDictionary(g => g.Id, g => g.Name);
            _myProjects = Data.MyProjects
                .Select(m =>
                {
                    string bat = SepPaths.Normalize(m.BatPath);
                    var p = byId.GetValueOrDefault(m.Id) ?? (bat.Length == 0 ? null : byBat.GetValueOrDefault(bat));
                    if (p != null)
                    {
                        p.MyGroupId = m.GroupId;
                        p.MyGroupName = m.GroupId != null && groupById.TryGetValue(m.GroupId, out var gn) ? gn : null;
                    }
                    return p;
                })
                .Where(p => p != null).Select(p => p!).Distinct().ToList();
            _allTags = Data.ProjectMeta.Values.SelectMany(m => m.Tags ?? new List<string>())
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Key).ToList();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyMeta(ProjectItem item, Dictionary<string, CategoryInfo> categories)
    {
        Data.ProjectMeta.TryGetValue(item.Id, out var meta);
        item.Role = meta?.Role is "project" or "library" ? meta.Role : "auto";
        item.DetectedRole = meta?.DetectedRole;
        item.References = meta?.References?.Select(r => r.Copy()).ToList() ?? new List<ProjectReferenceRecord>();
        item.DisplayName = meta?.Name;
        item.Owner = meta?.Owner;
        // Tags is a list, so a fresh copy always counts as a change and every card re-templated its chips on every
        // rebuild; only replace it when the tags really differ.
        var tags = meta?.Tags;
        if (!SameTags(item.Tags, tags)) item.Tags = tags is { Count: > 0 } ? tags.ToList() : Array.Empty<string>();
        item.Description = meta?.Description;
        item.Notes = meta?.Notes;
        item.Status = meta?.Status is { Length: > 0 } st && IProjectCatalog.StatusOptions.Contains(st) ? st : string.Empty;
        item.Category = meta?.CategoryId is { Length: > 0 } cid && categories.TryGetValue(cid, out var cat) ? cat : null;
        item.MetaUpdatedAt = SepPaths.ParseIso(meta?.UpdatedAt);
    }

    private static bool SameTags(IReadOnlyList<string> current, IReadOnlyList<string>? wanted)
    {
        int n = wanted?.Count ?? 0;
        if (current.Count != n) return false;
        for (int i = 0; i < n; i++)
            if (!string.Equals(current[i], wanted![i], StringComparison.Ordinal)) return false;
        return true;
    }

    private void CleanCategories()
    {
        Data.Categories = Data.Categories.Where(c => !string.IsNullOrWhiteSpace(c.Id)).ToList();
        for (int i = 0; i < Data.Categories.Count; i++)
        {
            var c = Data.Categories[i];
            if (string.IsNullOrWhiteSpace(c.Name)) c.Name = Strings.Category_Unnamed;
            if (string.IsNullOrWhiteSpace(c.Color)) c.Color = CategoryColors[i % CategoryColors.Length];
        }
        _categories = Data.Categories.Select(c => new CategoryInfo(c.Id, c.Name, c.Color)).ToList();
    }

    // ── scanning ─────────────────────────────────────────────────────────────────

    public Task RescanAllAsync(bool force = false)
    {
        lock (_gate)
        {
            if (_runningScan != null && !_runningScan.IsCompleted) return _runningScan;
            if (!force && DateTime.UtcNow - _lastFullScan < ScanReuseWindow) return Task.CompletedTask;
            if (force) LibraryScanner.ForgetOfflineHosts();   // the user asked: try servers that were down again
            // Automatic scans (start-up, page open) stay on this PC: a network library is only listed when the user
            // refreshes, or once when it has never been scanned. Every PC re-listing every share on each start was
            // what kept SMB sessions busy and filled the server's connection limit (system error 71).
            var records = force
                ? Data.Libraries.ToList()
                : Data.Libraries.Where(l => !SepPaths.IsUnc(l.Path) || string.IsNullOrEmpty(l.LastScan)).ToList();
            _runningScan = ScanLibrariesAsync(records, markFull: true);
            return _runningScan;
        }
    }

    public Task RescanLibraryAsync(string libraryId)
    {
        var rec = Data.Libraries.FirstOrDefault(l => l.Id == libraryId);
        if (rec == null) return Task.CompletedTask;
        if (SepPaths.IsUnc(rec.Path)) LibraryScanner.ForgetOfflineHosts();
        return ScanLibrariesAsync(new List<LibraryRecord> { rec }, markFull: false);
    }

    private async Task ScanLibrariesAsync(List<LibraryRecord> records, bool markFull)
    {
        // a library whose scan is still running (a single rescan during a full one) is not scanned a second time
        lock (_gate) records = records.Where(r => _scansInFlight.Add(r.Id)).ToList();
        if (records.Count == 0) { if (markFull) _lastFullScan = DateTime.UtcNow; return; }
        SetScanning(true);
        foreach (var rec in records) { var it = FindItem(rec.Id); if (it != null) it.IsScanning = true; }
        try
        {
            // Each library is applied as soon as its own scan finishes: a fast local library shows up at once
            // instead of waiting for the slowest (or an offline) server.
            using var limiter = new SemaphoreSlim(8);
            int pending = records.Count;
            await Task.WhenAll(records.Select(async rec =>
            {
                ScanResult result;
                await limiter.WaitAsync();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try { result = await LibraryScanner.ScanAsync(rec.Path, LibraryScanTimeout); }
                catch (Exception ex) { result = new ScanResult(LibraryKind.Invalid, string.Format(Strings.Scan_Error, ex.Message), new()); }
                finally { limiter.Release(); }
                App.Log($"Scan {rec.Path}: {(result.Ok ? $"{result.Projects.Count} project(s)" : result.Reason)} in {watch.ElapsedMilliseconds} ms");

                ApplyScanResult(rec, result);
                var it = FindItem(rec.Id);
                if (it != null) it.IsScanning = false;
                if (Interlocked.Decrement(ref pending) > 0) RebuildModels();   // the last one is rebuilt below
            }));

            if (markFull) _lastFullScan = DateTime.UtcNow;
            RebuildModels();
            Save();
        }
        finally
        {
            lock (_gate) foreach (var rec in records) _scansInFlight.Remove(rec.Id);
            foreach (var rec in records) { var it = FindItem(rec.Id); if (it != null) it.IsScanning = false; }
            SetScanning(false);
        }

    }

    private void ApplyScanResult(LibraryRecord rec, ScanResult result)
    {
        lock (_gate)
        {
            if (!Data.Libraries.Contains(rec)) return;   // removed (or replaced by an import) while its scan ran
            rec.LastScan = SepPaths.NowIso();
            if (!result.Ok)
            {
                rec.LastError = result.Reason;   // cached projects are kept, exactly like the Python tool
                return;
            }
            rec.LastError = null;
            rec.Type = result.Kind == LibraryKind.Project ? "project" : "collection";
            string norm = SepPaths.Normalize(rec.Path);
            Data.AllProjectsCache.RemoveAll(p => p.LibId == rec.Id ||
                (p.LibId == null && string.Equals(p.LibPath, norm, StringComparison.OrdinalIgnoreCase)));
            foreach (var p in result.Projects)
            {
                p.LibId = rec.Id;
                p.DiscoveredAt = rec.LastScan;
                Data.AllProjectsCache.Add(p);
            }
        }
    }

    private LibraryItem? FindItem(string id) { lock (_gate) return _libraries.FirstOrDefault(l => l.Id == id); }

    /// <summary>Scanning while any scan runs: a single rescan finishing must not hide the spinner of a full one.</summary>
    private void SetScanning(bool value)
    {
        bool scanning = (value ? Interlocked.Increment(ref _activeScans) : Interlocked.Decrement(ref _activeScans)) > 0;
        if (IsScanning == scanning) return;
        IsScanning = scanning;
        ScanStateChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── libraries ────────────────────────────────────────────────────────────────

    public async Task<(bool Success, string Message)> AddLibraryAsync(string path)
    {
        string norm = SepPaths.Normalize(path);
        if (norm.Length == 0) return (false, string.Format(Strings.Lib_AddFailed, Strings.Scan_NotFound));
        string id = SepPaths.GenerateId("lib", norm);
        if (Data.Libraries.Any(l => l.Id == id)) return (false, Strings.Lib_AlreadyAdded);

        var result = await LibraryScanner.ScanAsync(norm, LibraryScanTimeout);
        if (!result.Ok) return (false, string.Format(Strings.Lib_AddFailed, result.Reason));

        bool isProject = result.Kind == LibraryKind.Project;
        string name = isProject
            ? (File.Exists(norm) ? LibraryScanner.ProjectName(norm) : Path.GetFileName(norm.TrimEnd('\\')))
            : Path.GetFileName(norm.TrimEnd('\\'));
        if (string.IsNullOrEmpty(name)) name = norm;

        var rec = new LibraryRecord
        {
            Id = id,
            Name = name,
            Path = norm,
            Type = isProject ? "project" : "collection",
            Protocol = SepPaths.Protocol(norm),
            Source = "user",
            LastScan = SepPaths.NowIso(),
            LastError = null,
        };
        lock (_gate)
        {
            Data.Libraries.Add(rec);
            foreach (var p in result.Projects)
            {
                p.LibId = id;
                p.DiscoveredAt = rec.LastScan;
                Data.AllProjectsCache.Add(p);
            }
        }
        RebuildModels();
        Save();
        return (true, string.Format(Strings.Lib_Added, name, result.Projects.Count));
    }

    public (bool Success, string Message) RemoveLibrary(string libraryId)
    {
        LibraryRecord? rec;
        lock (_gate)
        {
            rec = Data.Libraries.FirstOrDefault(l => l.Id == libraryId);
            if (rec == null) return (false, Strings.Scan_NotFound);
            Data.Libraries.Remove(rec);
            string norm = SepPaths.Normalize(rec.Path);
            Data.AllProjectsCache.RemoveAll(p => p.LibId == libraryId ||
                (p.LibId == null && string.Equals(p.LibPath, norm, StringComparison.OrdinalIgnoreCase)));
        }
        RebuildModels();
        Save();
        return (true, string.Format(Strings.Lib_Removed, rec.Name));
    }

    // ── my projects / active project ─────────────────────────────────────────────

    public bool ToggleMyProject(ProjectItem project)
    {
        bool nowMine;
        lock (_gate)
        {
            nowMine = RemoveMine(project) == 0;
            if (nowMine) AddMine(project);
        }
        project.IsFavorite = nowMine;
        RefreshMyProjects();
        Save();
        return nowMine;
    }

    public void SetMyProjects(IEnumerable<ProjectItem> projects, bool mine)
    {
        lock (_gate)
        {
            foreach (var p in projects)
            {
                RemoveMine(p);
                if (mine) AddMine(p);
                p.IsFavorite = mine;
            }
        }
        RefreshMyProjects();
        Save();
    }

    public void ClearMyProjects()
    {
        lock (_gate)
        {
            Data.MyProjects.Clear();
            foreach (var p in _projects) p.IsFavorite = false;
        }
        RefreshMyProjects();
        Save();
    }

    private int RemoveMine(ProjectItem project) =>
        Data.MyProjects.RemoveAll(m => m.Id == project.Id ||
            string.Equals(SepPaths.Normalize(m.BatPath), project.BatPath, StringComparison.OrdinalIgnoreCase));

    private void AddMine(ProjectItem project) =>
        Data.MyProjects.Add(new MyProjectRecord
        {
            Id = project.Id,
            Name = project.Name,
            BatPath = project.BatPath,
            LibId = project.LibraryId,
            Source = "user",
            AddedAt = SepPaths.NowIso(),
        });

    private void RefreshMyProjects()
    {
        lock (_gate)
        {
            var groupById = Data.MyProjectGroups.ToDictionary(g => g.Id, g => g.Name);
            _myProjects = Data.MyProjects
                .Select(m =>
                {
                    string bat = SepPaths.Normalize(m.BatPath);
                    var p = _projects.FirstOrDefault(x => x.Id == m.Id) ??
                            (bat.Length == 0 ? null : _projects.FirstOrDefault(x => string.Equals(x.BatPath, bat, StringComparison.OrdinalIgnoreCase)));
                    if (p != null)
                    {
                        p.MyGroupId = m.GroupId;
                        p.MyGroupName = m.GroupId != null && groupById.TryGetValue(m.GroupId, out var gn) ? gn : null;
                    }
                    return p;
                })
                .Where(p => p != null).Select(p => p!).Distinct().ToList();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<MyProjectGroupRecord> MyProjectGroups
    {
        get
        {
            lock (_gate) return Data.MyProjectGroups.OrderBy(g => g.Order).ToList();
        }
    }

    public MyProjectGroupRecord AddMyProjectGroup(string name)
    {
        name = name.Trim();
        string id = SepPaths.GenerateId("grp", name + "_" + DateTime.UtcNow.Ticks);
        var rec = new MyProjectGroupRecord
        {
            Id = id,
            Name = name,
            IsExpanded = true,
            Order = Data.MyProjectGroups.Count
        };
        lock (_gate)
        {
            Data.MyProjectGroups.Add(rec);
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return rec;
    }

    public bool RenameMyProjectGroup(string groupId, string newName)
    {
        newName = newName.Trim();
        if (string.IsNullOrEmpty(newName)) return false;
        lock (_gate)
        {
            var grp = Data.MyProjectGroups.FirstOrDefault(g => g.Id == groupId);
            if (grp == null) return false;
            grp.Name = newName;
            foreach (var p in _myProjects.Where(p => p.MyGroupId == groupId))
                p.MyGroupName = newName;
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool RemoveMyProjectGroup(string groupId)
    {
        lock (_gate)
        {
            var grp = Data.MyProjectGroups.FirstOrDefault(g => g.Id == groupId);
            if (grp == null) return false;
            Data.MyProjectGroups.Remove(grp);
            foreach (var m in Data.MyProjects.Where(m => m.GroupId == groupId))
                m.GroupId = null;
            foreach (var p in _myProjects.Where(p => p.MyGroupId == groupId))
            {
                p.MyGroupId = null;
                p.MyGroupName = null;
            }
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void SetProjectGroup(ProjectItem project, string? groupId)
    {
        lock (_gate)
        {
            var m = Data.MyProjects.FirstOrDefault(x => x.Id == project.Id ||
                string.Equals(SepPaths.Normalize(x.BatPath), project.BatPath, StringComparison.OrdinalIgnoreCase));
            if (m != null)
            {
                m.GroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
            }
            project.MyGroupId = m?.GroupId;
            var grp = Data.MyProjectGroups.FirstOrDefault(g => g.Id == project.MyGroupId);
            project.MyGroupName = grp?.Name;
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetMyProjectGroupExpanded(string groupId, bool isExpanded)
    {
        lock (_gate)
        {
            var grp = Data.MyProjectGroups.FirstOrDefault(g => g.Id == groupId);
            if (grp != null && grp.IsExpanded != isExpanded)
            {
                grp.IsExpanded = isExpanded;
                Save();
            }
        }
    }

    public void MoveMyProject(ProjectItem project, int delta)
    {
        lock (_gate)
        {
            var list = Data.MyProjects;
            int idx = list.FindIndex(m => m.Id == project.Id ||
                string.Equals(SepPaths.Normalize(m.BatPath), project.BatPath, StringComparison.OrdinalIgnoreCase));
            int target = idx + delta;
            if (idx < 0 || target < 0 || target >= list.Count) return;
            (list[idx], list[target]) = (list[target], list[idx]);
        }
        RefreshMyProjects();
        Save();
    }

    public void ReorderMyProject(ProjectItem project, string? targetGroupId, ProjectItem? targetRelativeItem, bool insertAfter = false)
    {
        lock (_gate)
        {
            var list = Data.MyProjects;
            int srcIdx = list.FindIndex(m => m.Id == project.Id ||
                string.Equals(SepPaths.Normalize(m.BatPath), project.BatPath, StringComparison.OrdinalIgnoreCase));
            if (srcIdx < 0) return;

            var record = list[srcIdx];
            record.GroupId = string.IsNullOrWhiteSpace(targetGroupId) ? null : targetGroupId;
            project.MyGroupId = record.GroupId;
            var grp = Data.MyProjectGroups.FirstOrDefault(g => g.Id == project.MyGroupId);
            project.MyGroupName = grp?.Name;

            list.RemoveAt(srcIdx);

            if (targetRelativeItem != null)
            {
                int targetIdx = list.FindIndex(m => m.Id == targetRelativeItem.Id ||
                    string.Equals(SepPaths.Normalize(m.BatPath), targetRelativeItem.BatPath, StringComparison.OrdinalIgnoreCase));
                if (targetIdx >= 0)
                {
                    int insertIdx = insertAfter ? targetIdx + 1 : targetIdx;
                    if (insertIdx > list.Count) insertIdx = list.Count;
                    list.Insert(insertIdx, record);
                }
                else
                {
                    list.Add(record);
                }
            }
            else
            {
                int lastInGroup = list.FindLastIndex(m => string.Equals(m.GroupId, record.GroupId, StringComparison.OrdinalIgnoreCase));
                if (lastInGroup >= 0)
                {
                    list.Insert(lastInGroup + 1, record);
                }
                else
                {
                    list.Add(record);
                }
            }
        }
        RefreshMyProjects();
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLastLaunched(ProjectItem project, string mode)
    {
        Data.Settings.LastLaunched = project.Name;
        Data.Settings.LastMode = mode;
        lock (_gate)
        {
            foreach (var p in _projects) p.IsActive = ReferenceEquals(p, project) || string.Equals(p.Name, project.Name, StringComparison.OrdinalIgnoreCase);
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLastLaunchedLibrary(LibraryItem library)
    {
        Data.Settings.LastLaunched = library.Name;
        Data.Settings.LastMode = "library";
        lock (_gate) { foreach (var p in _projects) p.IsActive = false; }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLastLaunchedAll()
    {
        Data.Settings.LastLaunched = "全部";   // the literal the Python UI writes for this mode
        Data.Settings.LastMode = "all";
        lock (_gate) { foreach (var p in _projects) p.IsActive = false; }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── metadata (mirrors e3d_store.update_project_meta) ─────────────────────────

    public void UpdateProjectMeta(ProjectItem project, ProjectMetaUpdate update)
    {
        lock (_gate) ApplyUpdate(project, update);
        RefreshTags();
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateProjectsMeta(IEnumerable<ProjectItem> projects, ProjectMetaUpdate update)
    {
        lock (_gate) foreach (var p in projects) ApplyUpdate(p, update);
        RefreshTags();
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyUpdate(ProjectItem project, ProjectMetaUpdate update)
    {
        if (!Data.ProjectMeta.TryGetValue(project.Id, out var meta))
        {
            meta = new ProjectMetaRecord();
            Data.ProjectMeta[project.Id] = meta;
        }
        if (update.DisplayName != null) meta.Name = Truncate(Squash(update.DisplayName), 60);
        if (update.Role != null) meta.Role = update.Role is "project" or "library" ? update.Role : "auto";
        if (update.DetectedRole != null) meta.DetectedRole = update.DetectedRole;
        if (update.References != null) meta.References = update.References.Select(r => r.Copy()).ToList();
        if (update.ReferencesScannedAt != null) meta.ReferencesScannedAt = update.ReferencesScannedAt;
        if (update.CategoryId != null) meta.CategoryId = _categories.Any(c => c.Id == update.CategoryId) ? update.CategoryId : string.Empty;
        if (update.Tags != null) meta.Tags = NormalizeTags(update.Tags);
        if (update.Description != null) meta.Description = Truncate(update.Description.Trim(), 2000);
        if (update.Notes != null) meta.Notes = Truncate(update.Notes.Trim(), 2000);
        if (update.Status != null) meta.Status = IProjectCatalog.StatusOptions.Contains(update.Status) ? update.Status : string.Empty;
        if (update.Owner != null) meta.Owner = Truncate(update.Owner.Trim(), 100);
        meta.UpdatedAt = SepPaths.NowIso();
        ApplyMeta(project, _categories.ToDictionary(c => c.Id, c => c));
    }

    private void RefreshTags()
    {
        lock (_gate)
        {
            _allTags = Data.ProjectMeta.Values.SelectMany(m => m.Tags ?? new List<string>())
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Key).ToList();
        }
    }

    /// <summary>e3d_store.normalize_tags: collapse whitespace, drop empties/duplicates, at most 20 tags of 20 chars.</summary>
    private static List<string> NormalizeTags(IEnumerable<string> tags)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in tags)
        {
            string t = Squash(raw);
            if (t.Length == 0 || t.Length > 20 || !seen.Add(t)) continue;
            result.Add(t);
            if (result.Count >= 20) break;
        }
        return result;
    }

    private static string Squash(string s) => Regex.Replace(s.Trim(), @"\s+", " ");
    private static string Truncate(string s, int max) => s.Length > max ? s[..max] : s;

    public CategoryInfo AddCategory(string name, string? color = null)
    {
        name = Truncate(Squash(name), 30);
        if (name.Length == 0) throw new ArgumentException(Strings.Category_NameRequired);
        string id = SepPaths.GenerateId("cat", name.ToLowerInvariant());
        CategoryInfo info;
        lock (_gate)
        {
            var existing = Data.Categories.FirstOrDefault(c => c.Id == id);
            if (existing != null) return new CategoryInfo(existing.Id, existing.Name, existing.Color);
            var rec = new CategoryRecord { Id = id, Name = name, Color = color ?? CategoryColors[Data.Categories.Count % CategoryColors.Length] };
            Data.Categories.Add(rec);
            info = new CategoryInfo(rec.Id, rec.Name, rec.Color);
            _categories = Data.Categories.Select(c => new CategoryInfo(c.Id, c.Name, c.Color)).ToList();
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return info;
    }

    public (bool Success, string Message) UpdateCategory(string id, string? name, string? color)
    {
        lock (_gate)
        {
            var rec = Data.Categories.FirstOrDefault(c => c.Id == id);
            if (rec == null) return (false, Strings.Category_NotFound);
            if (name != null)
            {
                string n = Truncate(Squash(name), 30);
                if (n.Length > 0)
                {
                    if (Data.Categories.Any(o => o != rec && o.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
                        return (false, string.Format(Strings.Category_Duplicate, n));
                    rec.Name = n;
                }
            }
            if (!string.IsNullOrWhiteSpace(color)) rec.Color = color;
            _categories = Data.Categories.Select(c => new CategoryInfo(c.Id, c.Name, c.Color)).ToList();
            var map = _categories.ToDictionary(c => c.Id, c => c);
            foreach (var p in _projects) ApplyMeta(p, map);
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return (true, Strings.Category_Saved);
    }

    public bool RemoveCategory(string id)
    {
        lock (_gate)
        {
            int removed = Data.Categories.RemoveAll(c => c.Id == id);
            if (removed == 0) return false;
            foreach (var meta in Data.ProjectMeta.Values.Where(m => m.CategoryId == id))
            {
                meta.CategoryId = string.Empty;
                meta.UpdatedAt = SepPaths.NowIso();
            }
            _categories = Data.Categories.Select(c => new CategoryInfo(c.Id, c.Name, c.Color)).ToList();
            var map = _categories.ToDictionary(c => c.Id, c => c);
            foreach (var p in _projects) ApplyMeta(p, map);
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // ── notifications (mirrors e3d_store.add_device_notification) ────────────────

    public NotificationRecord AddNotification(string level, string title, string message, string? actionLabel = null, string? actionUrl = null)
    {
        NotificationRecord item;
        lock (_gate)
        {
            var open = Data.Notifications.FirstOrDefault(n => n.Title == title && !n.Dismissed);
            if (open != null)
            {
                open.Message = message;
                open.UpdatedAt = SepPaths.NowIso();
                item = open;
            }
            else
            {
                item = new NotificationRecord
                {
                    Id = SepPaths.GenerateId("notif", $"{title}_{message}_{SepPaths.NowIso()}"),
                    Level = level,
                    Title = title,
                    Message = message,
                    ActionLabel = actionLabel,
                    ActionUrl = actionUrl,
                    CreatedAt = SepPaths.NowIso(),
                };
                Data.Notifications.Add(item);
                if (Data.Notifications.Count > 30) Data.Notifications.RemoveRange(0, Data.Notifications.Count - 30);
            }
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public void DismissNotification(string idOrAll)
    {
        lock (_gate)
        {
            foreach (var n in Data.Notifications)
                if (idOrAll == "all" || n.Id == idOrAll) n.Dismissed = true;
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ImportData(SepData data)
    {
        lock (_gate)
        {
            Data.Version = Math.Max(data.Version, 3);
            Data.Settings = data.Settings;
            Data.Categories = data.Categories;
            Data.ProjectMeta = data.ProjectMeta;
            Data.Libraries = data.Libraries;
            Data.MyProjects = data.MyProjects;
            Data.AllProjectsCache = data.AllProjectsCache;
            Data.Notifications = data.Notifications;
            Data.Extra = data.Extra;
            if (string.IsNullOrWhiteSpace(Data.Settings.LocalProjectsDir)) Data.Settings.LocalProjectsDir = LocalProjectsDir;
            _lastFullScan = DateTime.MinValue;
        }
        CleanCategories();
        RebuildModels();
        Save();
        Flush();   // an import is something the user just did on purpose: on disk now
    }

    /// <summary>
    /// Queues a write of both config files. Writes are coalesced and done off the UI thread: a favourite toggle, a
    /// group collapse and a launch each used to serialise the whole catalog on the click, holding the lock that the
    /// scans wait for. <see cref="Flush"/> writes at once; exit and import call it.
    /// </summary>
    public void Save()
    {
        Volatile.Write(ref _savePending, 1);
        try { _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { Flush(); }
    }

    public void Flush()
    {
        if (Interlocked.Exchange(ref _savePending, 0) == 0) return;
        try
        {
            lock (_writeGate)   // snapshots and writes in one order, even when a timer write and the exit flush overlap
            {
                string data, paths;
                lock (_gate)
                {
                    data = _store.SerializeData(Data);
                    paths = _store.SerializePaths(Paths);
                }
                _store.WriteData(data);
                _store.WritePaths(paths);
            }
        }
        catch (Exception ex)
        {
            App.Log($"Save failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        // let a write that is already running finish, then write whatever is still pending
        using var drained = new ManualResetEvent(false);
        if (_saveTimer.Dispose(drained)) drained.WaitOne(TimeSpan.FromSeconds(5));
        Flush();
    }

    public string? GetPluginDisplayName(string pluginName)
    {
        lock (_gate)
        {
            return Data.PluginMeta.TryGetValue(pluginName, out var meta) ? meta.DisplayName : null;
        }
    }

    public void SetPluginDisplayName(string pluginName, string? displayName)
    {
        lock (_gate)
        {
            if (!Data.PluginMeta.TryGetValue(pluginName, out var meta))
            {
                meta = new PluginMetaRecord();
                Data.PluginMeta[pluginName] = meta;
            }
            meta.DisplayName = displayName;
        }
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
