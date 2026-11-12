using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SEP.App.Models;
using SEP.App.Resources;

namespace SEP.App.Services;

/// <summary>Outcome of adopting legacy hand-written plugin and project configurations.</summary>
public sealed record AdoptionReport(
    bool Changed,
    int PluginsAdopted,
    int ProjectsAdopted,
    List<string> AdoptedPluginNames,
    List<string> AdoptedProjectNames,
    string? BackupPath,
    string Message
);

/// <summary>
/// PML / PML.NET plug-in management — the port of e3d_plugin.py. A plug-in is a folder under the plug-ins root
/// (settings.plugins_dir, default D:\AVEVA\Plugins) with pmllib / pdmsui / bin / dflts sub-folders. Enabled
/// plug-ins are wired into E3D through a managed block in the local custom_evars.bat (PMLLIB/PMLUI/PMLNET/DFLTS
/// appends), separate from the projects block and shared with the Python tool.
/// </summary>
public sealed partial class PluginService
{
    public const string BlockStart = ":: >>> SEP MANAGED PLUGINS (do not edit) >>>";
    public const string BlockEnd = ":: <<< SEP MANAGED PLUGINS <<<";
    private const string ProjectsBlockStart = ":: >>> SEP MANAGED PROJECTS (do not edit) >>>";
    private const string ProjectsBlockEnd = ":: <<< SEP MANAGED PROJECTS <<<";
    public static readonly Regex BlockRe = new(@"(?ms)^[ \t]*" + Regex.Escape(BlockStart) + @".*?" + Regex.Escape(BlockEnd) + @"[ \t]*\r?\n?", RegexOptions.Compiled);
    public static readonly Regex ProjectsBlockRe = new(@"(?ms)^[ \t]*" + Regex.Escape(ProjectsBlockStart) + @".*?" + Regex.Escape(ProjectsBlockEnd) + @"[ \t]*\r?\n?", RegexOptions.Compiled);
    private static readonly Regex EnabledRe = new(@"set\s+(?:PMLLIB|PMLNET|CAF_ADDINS_PATH|PMLUI|AVEVA_DESIGN_DFLTS)=[^\r\n]*?\\Plugins\\([^\\\r\n;]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> PmlExts = new(StringComparer.OrdinalIgnoreCase) { ".pmlfrm", ".pmlobj", ".pmlfnc", ".pmlcmd", ".pmlmac" };
    private static readonly Regex FormRe = new(@"setup\s+form\s+!!([a-zA-Z0-9_]+)(?:\s+(dialog|modal|dockable|main))?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ObjectRe = new(@"define\s+object\s+([a-zA-Z0-9_]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FunctionRe = new(@"define\s+function\s+!!?([a-zA-Z0-9_]+)\s*\((.*?)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int MaxParseBytes = 4 * 1024 * 1024;

    private readonly IProjectCatalog _catalog;
    private FileSystemWatcher? _watcher;
    private readonly System.Timers.Timer _debounceTimer;
    // One writer of custom_evars.bat and the E3D folder at a time: two quick toggles used to read the same enabled
    // list, and the second write undid the first while both regenerated SEP.uic.
    private readonly object _writeGate = new();
    private const string RecycleDirName = "_recycle";   // uninstalled plug-ins wait here; never listed as a plug-in

    public event Action? PluginsDirectoryChanged;

    public PluginService(IProjectCatalog catalog)
    {
        _catalog = catalog;
        _debounceTimer = new System.Timers.Timer(600) { AutoReset = false };
        _debounceTimer.Elapsed += (_, _) => PluginsDirectoryChanged?.Invoke();
        SetupWatcher();
    }

    public void SetupWatcher()
    {
        try
        {
            _watcher?.Dispose();
            string root = PluginsDir;
            if (!Directory.Exists(root)) return;
            _watcher = new FileSystemWatcher(root)
            {
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite,
                IncludeSubdirectories = true,
                EnableRaisingEvents = true,
            };

            void OnChanged(object sender, FileSystemEventArgs e)
            {
                string fn = Path.GetFileName(e.FullPath);
                if (fn.StartsWith('.') || fn.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
                _debounceTimer.Stop();
                _debounceTimer.Start();
            }

            _watcher.Created += OnChanged;
            _watcher.Deleted += OnChanged;
            _watcher.Renamed += (_, e) => OnChanged(_, e);
        }
        catch { }
    }

    // ── locations ────────────────────────────────────────────────────────────────

    /// <summary>Configured plug-ins root, else the first existing of the usual places, else D:\AVEVA\Plugins.</summary>
    public string PluginsDir
    {
        get
        {
            string configured = SepPaths.Normalize(_catalog.Data.Settings.PluginsDir);
            if (configured.Length > 0) return configured;
            var candidates = new List<string>();
            string install = SepPaths.Normalize(_catalog.Paths.InstallDir);
            if (install.Length > 0) candidates.Add(Path.Combine(Path.GetDirectoryName(install.TrimEnd('\\')) ?? install, "Plugins"));
            candidates.AddRange(new[] { @"D:\AVEVA\Plugins", @"C:\AVEVA\Plugins", @"E:\AVEVA\Plugins" });
            return candidates.FirstOrDefault(Directory.Exists) ?? @"D:\AVEVA\Plugins";
        }
    }

    public void SetPluginsDir(string path)
    {
        string norm = SepPaths.Normalize(path);
        _catalog.Data.Settings.PluginsDir = norm.Length == 0 ? null : norm;
        _catalog.Save();
        SetupWatcher();
    }

    public string CustomEvarsPath
    {
        get
        {
            string dir = _catalog.LocalProjectsDir;
            foreach (var name in new[] { "custom_evars.bat", "custom_evar.bat" })
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
            return Path.Combine(dir, "custom_evars.bat");
        }
    }

    // ── scanning ─────────────────────────────────────────────────────────────────

    public Task<List<PluginInfo>> ScanAsync(bool autoHeal = true) => Task.Run(() => Scan(autoHeal));

    /// <summary>The ribbon sync is a full plug-in scan plus writes into the E3D folder: never on the UI thread.</summary>
    public Task SyncE3dRibbonAsync(IEnumerable<string>? enabledNames = null) => Task.Run(() => SyncE3dRibbon(enabledNames));

    private List<PluginInfo> Scan(bool autoHeal)
    {
        string root = PluginsDir;
        var result = new List<PluginInfo>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabled = new HashSet<string>(ReadEnabled(), StringComparer.OrdinalIgnoreCase);

        // Discovered external directories from custom_evars.bat (e.g. C:\Cad2E3DAids)
        var externalDirs = DiscoverPluginDirsFromCustomEvars();

        var dirsToScan = new List<string>();

        // 1. Scan default PluginsDir
        if (Directory.Exists(root))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(dir);
                    if (name.StartsWith('.') || name.Equals(RecycleDirName, StringComparison.OrdinalIgnoreCase) || name.Contains(".bak", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".old", StringComparison.OrdinalIgnoreCase) || name.Contains("_backup_", StringComparison.OrdinalIgnoreCase)) continue;
                    dirsToScan.Add(dir);
                    seenNames.Add(name);
                }
            }
            catch { }
        }

        // 2. Scan remaining external directories not under PluginsDir
        foreach (var extDir in externalDirs)
        {
            string name = Path.GetFileName(extDir);
            if (seenNames.Add(name))
            {
                dirsToScan.Add(extDir);
            }
        }

        string? inst = _catalog.Paths.InstallDir;
        string? ver = _catalog.Paths.E3dVersion;
        foreach (var dir in dirsToScan)
        {
            string name = Path.GetFileName(dir);
            var info = Inspect(dir, inst, ver);
            if (autoHeal && info.HasPmlLib && info.IndexNeedsRebuild && info.PmlFileCount > 0)
            {
                if (RebuildIndex(info.PmlLibPath!).Ok) info = Inspect(dir, inst, ver);
            }
            info.Enabled = enabled.Contains(name);
            info.DisplayName = _catalog.GetPluginDisplayName(name) ?? string.Empty;
            result.Add(info);
        }

        return result;
    }

    [DllImport("Kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// Detects the numeric version string (e.g. "3.1", "2.1", "12.1") of the active E3D installation.
    /// </summary>
    public static string DetectActiveE3dVersion(string? installDir, string? configuredVersion = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredVersion))
        {
            var m = Regex.Match(configuredVersion, @"\b(\d+\.\d+|\d+)\b");
            if (m.Success) return m.Groups[1].Value;
        }

        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
        {
            string desExe = Path.Combine(installDir, "des.exe");
            if (File.Exists(desExe))
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(desExe);
                    if (fvi.ProductMajorPart > 0) return $"{fvi.ProductMajorPart}.{fvi.ProductMinorPart}";
                    if (fvi.FileMajorPart > 0) return $"{fvi.FileMajorPart}.{fvi.FileMinorPart}";
                }
                catch { }
            }

            string dirName = Path.GetFileName(installDir.TrimEnd('\\', '/'));
            var dm = Regex.Match(dirName, @"(?i)(?:E3D|Everything3D|PDMS)[^\d]*(\d+\.\d+|\d+)");
            if (dm.Success) return dm.Groups[1].Value;
        }

        return "3.1";
    }

    /// <summary>
    /// Checks if a plugin folder contains version-specific subdirectories (e.g. E3D3.1, E3D2.1, 120sp4, 12.1).
    /// If so, returns the best-matching subdirectory path for the active E3D version.
    /// </summary>
    public static (string? VersionDir, string? MatchedVersion) ResolveVersionDirectory(string pluginDir, string activeVersion)
    {
        if (!Directory.Exists(pluginDir)) return (null, null);

        var subs = Directory.EnumerateDirectories(pluginDir).ToList();
        if (subs.Count == 0) return (null, null);

        string normActive = activeVersion.Trim();
        string compactActive = normActive.Replace(".", "");

        var candidates = new List<(string Dir, string CleanName, int Score)>();

        foreach (var sub in subs)
        {
            string name = Path.GetFileName(sub);
            string low = name.ToLowerInvariant();
            if (low is "pmllib" or "pml" or "pdmsui" or "pmlui" or "ui" or "dflts" or "defaults" or ".git" or "doc" or "docs")
                continue;
            if (low.StartsWith('.') || low.Contains("bak") || low.Contains("backup") || low.EndsWith(".old", StringComparison.Ordinal))
                continue;

            int score = 0;
            if (Regex.IsMatch(name, $@"(?i)\bE3D[_\-\s]*{Regex.Escape(normActive)}\b") || name.Equals($"E3D{normActive}", StringComparison.OrdinalIgnoreCase))
            {
                score = 100;
            }
            else if (name.Equals(normActive, StringComparison.OrdinalIgnoreCase))
            {
                score = 95;
            }
            else if (Regex.IsMatch(name, $@"(?i)\bE3D[_\-\s]*{Regex.Escape(compactActive)}\b") || name.Equals($"E3D{compactActive}", StringComparison.OrdinalIgnoreCase))
            {
                score = 90;
            }
            else if (name.Contains(normActive, StringComparison.OrdinalIgnoreCase))
            {
                score = 80;
            }
            else if (compactActive.Length > 1 && name.Contains(compactActive, StringComparison.OrdinalIgnoreCase))
            {
                score = 70;
            }

            if (score > 10)
            {
                candidates.Add((sub, name, score));
            }
        }

        if (candidates.Count > 0)
        {
            var best = candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.CleanName).First();
            return (best.Dir, best.CleanName);
        }

        return (null, null);
    }

    private static readonly string[] TestDirNames = { "test", "tests", "testresults", "unittests", "integrationtests" };
    private static readonly string[] TestAssemblyPrefixes = { "xunit", "testhost", "nunit", "mstest", "moq", "fluentassertions", "coverlet" };

    /// <summary>
    /// Why E3D must never be given this DLL (null = it may be): it belongs to a test project, is a test framework,
    /// or targets .NET Core / .NET 5+ / .NET Standard 2.1, which E3D's .NET Framework 4.x runtime cannot load.
    /// Importing such a DLL from the start hook makes E3D Design exit at start (System.Runtime 10.0 not found).
    /// </summary>
    public static string? E3dUnloadableReason(string dllPath, string pluginRoot)
    {
        string name = Path.GetFileNameWithoutExtension(dllPath);
        if (TestAssemblyPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return "test framework";
        foreach (string dir in RelativeDirs(dllPath, pluginRoot))
        {
            if (TestDirNames.Contains(dir, StringComparer.OrdinalIgnoreCase) ||
                dir.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) || dir.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase))
                return "test project";
        }
        string? tfm = TargetFramework(dllPath);
        if (tfm != null && (tfm.StartsWith(".NETCoreApp", StringComparison.OrdinalIgnoreCase) ||
                            tfm.StartsWith(".NETStandard,Version=v2.1", StringComparison.OrdinalIgnoreCase)))
            return "targets " + tfm;
        return null;
    }

    private static IEnumerable<string> RelativeDirs(string path, string root) => AddinSourcePolicy.RelativeDirs(path, root);

    private static bool IsFrameworkAssemblyName(string asm) =>
        asm.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        asm.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        asm.StartsWith("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        asm.StartsWith("WindowsBase", StringComparison.OrdinalIgnoreCase);

    /// <summary>The add-ins and imports a plug-in's DLLs yield, and how many DLLs were left out and why.</summary>
    internal sealed record DllSelection(List<PluginAssembly> Addins, List<PluginSymbol> Symbols, int Skipped, List<string> Diagnostics);

    /// <summary>Where add-in source decisions are logged (sep_debug.log; tests capture it).</summary>
    internal static Action<string> AddinLog = App.Log;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> LastAddinChoice = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Chooses, per assembly name, the one copy of a plug-in's DLLs that is registered as an add-in or imported
    /// (AddinSourcePolicy): never from obj\, artifacts\ or a test project; bin\ first, then the highest
    /// AssemblyVersion. A source-tree copy (src\, source\) is used only for an add-in that has no other copy, and
    /// never imported. An add-in whose file name is not its assembly name is a renamed copy and is never registered.
    /// Every add-in chosen from several copies, or from the source tree, is reported in the diagnostics and logged.
    /// </summary>
    internal static DllSelection SelectAssemblies(string pluginName, IEnumerable<string> dllFiles, string pluginRoot, string? versionDir, string? installDir)
    {
        var addins = new List<PluginAssembly>();
        var symbols = new List<PluginSymbol>();
        var diagnostics = new List<string>();
        int skipped = 0;
        var usable = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var excluded = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in dllFiles)
        {
            string asm = Path.GetFileNameWithoutExtension(file);
            if (IsFrameworkAssemblyName(asm)) continue;
            string? reason = E3dUnloadableReason(file, pluginRoot) ?? AddinSourcePolicy.ExclusionReason(file, pluginRoot);
            if (reason != null)
            {
                skipped++;
                Bucket(excluded, asm).Add($"{AddinSourcePolicy.Relative(file, pluginRoot)} ({reason})");
                continue;
            }
            Bucket(usable, asm).Add(file);
        }

        foreach (var (asm, files) in usable.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var ranked = AddinSourcePolicy.Rank(files, pluginRoot, versionDir);
            var passedOver = new List<string>();
            DllCandidate? chosen = null;
            PluginAssembly? chosenAssembly = null;
            int index = 0;
            for (; index < ranked.Count; index++)
            {
                var c = ranked[index];
                var pa = ClassifyAssembly(c.Path, installDir);
                if (pa.IsAddin)
                {
                    string? identity = AddinSourcePolicy.AssemblyIdentityName(c.Path);
                    if (identity != null && !identity.Equals(asm, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped++;
                        passedOver.Add($"{AddinSourcePolicy.Describe(c)}, a renamed copy of {identity}");
                        continue;
                    }
                }
                else if (c.Kind == DllSourceKind.SourceTree)
                {
                    skipped++;   // never imported from a source tree
                    continue;
                }
                chosen = c;
                chosenAssembly = pa;
                break;
            }
            if (chosen == null || chosenAssembly == null)
            {
                if (passedOver.Count > 0) diagnostics.Add($"{asm}.dll not registered as an add-in: {string.Join("; ", passedOver)}.");
                continue;
            }

            string fname = Path.GetFileName(chosen.Path);
            if (!chosenAssembly.IsAddin)
            {
                symbols.Add(new PluginSymbol("assembly", asm, fname, chosen.Path, $"import '{asm}'"));
                continue;
            }

            addins.Add(chosenAssembly);
            symbols.Add(new PluginSymbol("addin", asm, fname, chosen.Path, $"-- Addin: {asm}"));

            var ignored = new List<string>(passedOver);
            foreach (var c in ranked.Skip(index + 1))
            {
                string why = c.Kind != chosen.Kind ? "lower-priority location"
                    : (c.Version ?? new Version(0, 0)) < (chosen.Version ?? new Version(0, 0)) ? "older version" : "duplicate";
                ignored.Add($"{AddinSourcePolicy.Describe(c)}, {why}");
            }
            var never = excluded.TryGetValue(asm, out var list) ? list.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
            if (ignored.Count == 0 && never.Count == 0 && chosen.Kind != DllSourceKind.SourceTree) continue;

            string head = $"Add-in {asm}: using {AddinSourcePolicy.Describe(chosen)}"
                + (chosen.Kind == DllSourceKind.SourceTree ? " from the source tree, as the plug-in has no deployed copy in bin\\" : string.Empty);
            string alternates = ignored.Count > 0 ? "; ignored " + string.Join("; ", ignored) : string.Empty;
            // the panel shows a count of the never-used copies; the log names each one
            diagnostics.Add(head + alternates + (never.Count > 0 ? $"; {never.Count} copy(ies) under obj\\, artifacts\\ or test folders never used" : string.Empty) + ".");
            string logged = head + alternates + (never.Count > 0 ? "; never used " + string.Join("; ", never) : string.Empty) + ".";
            string key = pluginName + "|" + asm;
            if (!LastAddinChoice.TryGetValue(key, out var last) || last != logged)
            {
                LastAddinChoice[key] = logged;
                AddinLog($"[{pluginName}] {logged}");
            }
        }
        return new DllSelection(addins, symbols, skipped, diagnostics);

        static List<string> Bucket(Dictionary<string, List<string>> map, string key)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
            return list;
        }
    }

    private static readonly object DesignAddinsGate = new();
    private static (string Path, DateTime Stamp, string Text) _designAddins;

    /// <summary>DesignAddins.xml is consulted for every DLL of every plug-in: read once per change, not once per DLL.</summary>
    private static string? CachedDesignAddins(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            lock (DesignAddinsGate)
            {
                if (_designAddins.Path != path || _designAddins.Stamp != info.LastWriteTimeUtc)
                    _designAddins = (path, info.LastWriteTimeUtc, File.ReadAllText(path));
                return _designAddins.Text;
            }
        }
        catch { return null; }
    }

    /// <summary>The assembly's TargetFrameworkAttribute (e.g. ".NETFramework,Version=v4.7.2"), or null.</summary>
    public static string? TargetFramework(string dllPath)
    {
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata) return null;
            var md = peReader.GetMetadataReader();
            if (!md.IsAssembly) return null;
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attr = md.GetCustomAttribute(h);
                if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
                var ctor = md.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
                if (md.GetString(md.GetTypeReference((TypeReferenceHandle)ctor.Parent).Name) != "TargetFrameworkAttribute") continue;
                var blob = md.GetBlobReader(attr.Value);
                if (blob.ReadUInt16() != 1) return null; // custom attribute prolog
                return blob.ReadSerializedString();
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Inspects a .NET assembly without executing or loading it into process memory.
    /// Categorizes whether it is an AVEVA Application Add-in (IAddin) or PML.NET assembly.
    /// </summary>
    public static PluginAssembly ClassifyAssembly(string dllPath, string? installDir = null)
    {
        string asmName = Path.GetFileNameWithoutExtension(dllPath);
        string? pdbPath = Path.ChangeExtension(dllPath, ".pdb");
        if (!File.Exists(pdbPath)) pdbPath = null;

        bool isAddin = false;
        bool isPmlNet = false;
        bool hasAppFramework = false;
        bool hasPmlNetRef = false;
        bool hasAvevaRef = false;

        if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
        {
            string? xml = CachedDesignAddins(Path.Combine(installDir, "DesignAddins.xml"));
            if (xml != null && xml.Contains($"<string>{asmName}</string>", StringComparison.OrdinalIgnoreCase))
                isAddin = true;
        }

        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (peReader.HasMetadata)
            {
                var mdReader = peReader.GetMetadataReader();

                foreach (var h in mdReader.AssemblyReferences)
                {
                    var aref = mdReader.GetAssemblyReference(h);
                    string refName = mdReader.GetString(aref.Name);

                    if (refName.Equals("Aveva.ApplicationFramework", StringComparison.OrdinalIgnoreCase) ||
                        refName.Equals("Aveva.ApplicationFramework.Presentation", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAppFramework = true;
                    }
                    else if (refName.Equals("PMLNet", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPmlNetRef = true;
                    }
                    else if (refName.StartsWith("Aveva.", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAvevaRef = true;
                    }
                }

                if (hasAppFramework)
                {
                    foreach (var h in mdReader.TypeDefinitions)
                    {
                        var tdef = mdReader.GetTypeDefinition(h);
                        string typeName = mdReader.GetString(tdef.Name);

                        if (typeName.Contains("addin", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Equals("IAddin", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Equals("addinClass1", StringComparison.OrdinalIgnoreCase))
                        {
                            isAddin = true;
                            break;
                        }
                    }

                    if (!isAddin && !hasPmlNetRef)
                    {
                        isAddin = true;
                    }
                }
            }
        }
        catch { }

        if (isAddin)
        {
            isPmlNet = false;
        }
        else
        {
            if (hasPmlNetRef || hasAvevaRef)
            {
                isPmlNet = true;
            }
            else
            {
                string parentName = Path.GetFileName(Path.GetDirectoryName(dllPath) ?? string.Empty);
                if (parentName.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    parentName.Equals("pmlnet", StringComparison.OrdinalIgnoreCase) ||
                    parentName.Equals("lib", StringComparison.OrdinalIgnoreCase))
                {
                    isPmlNet = true;
                }
            }
        }

        return new PluginAssembly(asmName, dllPath, isAddin, isPmlNet, pdbPath);
    }

    private PluginInfo Inspect(string folder, string? installDir = null, string? configuredVersion = null)
    {
        string name = Path.GetFileName(folder);
        string inst = !string.IsNullOrEmpty(installDir) ? SepPaths.Normalize(installDir) :
            (E3dLocator.InstallDir ?? string.Empty);
        string activeVersion = DetectActiveE3dVersion(inst, configuredVersion ?? _catalog.Paths.E3dVersion);

        string folderToInspect = folder;
        string? effectiveRoot = PluginDiscoveryService.FindEffectivePluginRoot(folder);
        if (effectiveRoot != null && !effectiveRoot.Equals(folder, StringComparison.OrdinalIgnoreCase))
        {
            folderToInspect = effectiveRoot;
        }

        var (versionDir, matchedVer) = ResolveVersionDirectory(folderToInspect, activeVersion);
        if (versionDir == null && folderToInspect != folder)
        {
            (versionDir, matchedVer) = ResolveVersionDirectory(folder, activeVersion);
        }

        string? pmllib = null, pmlui = null, pmlnet = null, dflts = null;
        var diagnostics = new List<string>();

        try
        {
            if (versionDir != null)
            {
                foreach (var sub in Directory.EnumerateDirectories(versionDir))
                {
                    switch (Path.GetFileName(sub).ToLowerInvariant())
                    {
                        case "pmllib": case "pml": pmllib = sub; break;
                        case "pdmsui": case "pmlui": case "ui": pmlui = sub; break;
                        case "bin": case "pmlnet": case "lib": pmlnet = sub; break;
                        case "dflts": case "defaults": dflts = sub; break;
                    }
                }
                if (pmlnet == null && Directory.EnumerateFiles(versionDir).Any(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                {
                    pmlnet = versionDir;
                }
                if (pmllib == null && Directory.EnumerateFiles(versionDir).Any(f => PmlExts.Contains(Path.GetExtension(f)) || f.EndsWith(".mac", StringComparison.OrdinalIgnoreCase)))
                {
                    pmllib = versionDir;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(folderToInspect))
            {
                switch (Path.GetFileName(sub).ToLowerInvariant())
                {
                    case "pmllib": case "pml": pmllib ??= sub; break;
                    case "pdmsui": case "pmlui": case "ui": pmlui ??= sub; break;
                    case "bin": case "pmlnet": case "lib": pmlnet ??= sub; break;
                    case "dflts": case "defaults": dflts ??= sub; break;
                }
            }
            if (pmllib == null && Directory.EnumerateFiles(folderToInspect).Any(f => PmlExts.Contains(Path.GetExtension(f)))) pmllib = folderToInspect;
            if (pmlnet == null && Directory.EnumerateFiles(folderToInspect).Any(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) pmlnet = folderToInspect;
        }
        catch (Exception ex)
        {
            diagnostics.Add(string.Format(Strings.Plugins_DiagUnreadable, ex.Message));
        }

        var excludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (versionDir != null)
        {
            foreach (var sub in Directory.EnumerateDirectories(folderToInspect))
            {
                if (!sub.Equals(versionDir, StringComparison.OrdinalIgnoreCase))
                {
                    string subName = Path.GetFileName(sub).ToLowerInvariant();
                    if (subName.StartsWith("e3d", StringComparison.Ordinal) || subName.StartsWith("12", StringComparison.Ordinal) || subName.StartsWith("pdms", StringComparison.Ordinal) || subName.Contains("sp"))
                    {
                        excludedDirs.Add(sub);
                    }
                }
            }
        }

        var forms = new List<PluginSymbol>(); var objects = new List<PluginSymbol>(); var functions = new List<PluginSymbol>();
        var macros = new List<PluginSymbol>(); var assemblies = new List<PluginSymbol>(); var uics = new List<PluginSymbol>();
        var addins = new List<PluginAssembly>();
        var dllFiles = new List<string>();
        int unloadableDlls = 0;

        foreach (var file in EnumerateFiles(folderToInspect, excludedDirs))
        {
            string fname = Path.GetFileName(file);
            string low = fname.ToLowerInvariant();
            if (low.EndsWith(".bak", StringComparison.Ordinal) || low.EndsWith(".old", StringComparison.Ordinal) || low.EndsWith(".invalid", StringComparison.Ordinal) || low.Contains(".bak")) continue;
            string ext = Path.GetExtension(low);
            try
            {
                switch (ext)
                {
                    case ".pmlfrm":
                    {
                        string text = ReadHead(file);
                        var m = FormRe.Match(text);
                        string fn = m.Success ? m.Groups[1].Value : Path.GetFileNameWithoutExtension(fname);
                        forms.Add(new PluginSymbol("form", fn, fname, file, $"show !!{fn}"));
                        break;
                    }
                    case ".pmlobj":
                    {
                        var m = ObjectRe.Match(ReadHead(file));
                        string on = m.Success ? m.Groups[1].Value : Path.GetFileNameWithoutExtension(fname);
                        objects.Add(new PluginSymbol("object", on, fname, file, null));
                        break;
                    }
                    case ".pmlfnc":
                    {
                        var m = FunctionRe.Match(ReadHead(file));
                        string fn = m.Success ? m.Groups[1].Value : Path.GetFileNameWithoutExtension(fname);
                        string args = m.Success ? m.Groups[2].Value.Trim() : string.Empty;
                        functions.Add(new PluginSymbol("function", fn, fname, file, $"!!{fn}({args})"));
                        break;
                    }
                    case ".pmlcmd": case ".pmlmac": case ".mac":
                        macros.Add(new PluginSymbol("macro", Path.GetFileNameWithoutExtension(fname), fname, file, $"$m {file}"));
                        break;
                    case ".dll":
                        dllFiles.Add(file);   // the copy to use is chosen once all are known (SelectAssemblies)
                        break;
                    case ".uic":
                        uics.Add(new PluginSymbol("uic", Path.GetFileNameWithoutExtension(fname), fname, file, null));
                        break;
                    case ".xml":
                        if (low.Contains("uic") || low.Contains("ribbon")) uics.Add(new PluginSymbol("uic", Path.GetFileNameWithoutExtension(fname), fname, file, null));
                        break;
                }
            }
            catch { }
        }
        var dlls = SelectAssemblies(name, dllFiles, folderToInspect, versionDir, inst);
        addins.AddRange(dlls.Addins);
        assemblies.AddRange(dlls.Symbols);
        unloadableDlls += dlls.Skipped;
        diagnostics.AddRange(dlls.Diagnostics);
        if (unloadableDlls > 0)
            diagnostics.Add($"{unloadableDlls} DLL(s) not imported: test projects, source build output (obj, src), artifacts or builds for .NET Core/.NET 5+, which E3D (.NET Framework) cannot load.");

        string status = "none";
        int indexCount = 0;
        int pmlIndexableCount = 0;

        if (pmllib != null && Directory.Exists(pmllib))
        {
            var pmlFilesInLib = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in EnumerateFiles(pmllib))
            {
                string fn = Path.GetFileName(file);
                string low = fn.ToLowerInvariant();
                string ext = Path.GetExtension(low);
                if (PmlExts.Contains(ext) &&
                    !low.EndsWith(".bak", StringComparison.Ordinal) &&
                    !low.EndsWith(".old", StringComparison.Ordinal) &&
                    !low.EndsWith(".invalid", StringComparison.Ordinal) &&
                    !low.Contains(".bak"))
                {
                    pmlFilesInLib.Add(fn);
                }
            }

            pmlIndexableCount = pmlFilesInLib.Count;

            if (pmlIndexableCount == 0)
            {
                // This library directory does not contain indexable PML definitions (.pmlfrm, .pmlobj, .pmlfnc, .pmlcmd, .pmlmac)
                status = "none";
                string idx = Path.Combine(pmllib, "pml.index");
                if (File.Exists(idx))
                {
                    try { File.Delete(idx); } catch { }
                }
            }
            else
            {
                string idx = Path.Combine(pmllib, "pml.index");
                if (File.Exists(idx))
                {
                    try
                    {
                        var indexedFiles = SepPaths.ReadTextSmart(idx).Text.Split('\n')
                            .Select(l => l.Trim())
                            .Where(l => l.Length > 0 && !l.StartsWith('/'))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);

                        indexCount = indexedFiles.Count;
                        bool isMatch = indexedFiles.SetEquals(pmlFilesInLib);
                        status = isMatch ? "ok" : "outdated";

                        if (status == "outdated")
                        {
                            diagnostics.Add(string.Format(Strings.Plugins_DiagIndexOutdated, indexCount, pmlIndexableCount));
                        }
                    }
                    catch (Exception ex)
                    {
                        status = "error";
                        diagnostics.Add(string.Format(Strings.Plugins_DiagIndexError, ex.Message));
                    }
                }
                else
                {
                    status = "missing";
                    diagnostics.Add(Strings.Plugins_DiagIndexMissing);
                }
            }
        }

        // Find preferred launcher macro (e.g. launch_*.mac, start_*.mac, run_*.mac)
        var launcherMacro = macros.FirstOrDefault(m => Regex.IsMatch(m.Name, @"(?i)^(?:launch|start|run)_"));
        string? preferredLauncher = launcherMacro?.CallCommand;

        var entry = new List<string>();
        if (!string.IsNullOrEmpty(preferredLauncher)) entry.Add(preferredLauncher);
        entry.AddRange(forms.Select(f => f.CallCommand!));
        if (entry.Count == 0) entry.AddRange(functions.Select(f => f.CallCommand!));
        if (entry.Count == 0) entry.AddRange(macros.Select(m => m.CallCommand!));
        entry.AddRange(assemblies.Select(a => a.CallCommand!));

        var hot = new List<string>();
        if (pmllib != null) { hot.Add("pml rehash all"); }
        hot.AddRange(assemblies.Where(a => a.Kind != "addin").Select(a => a.CallCommand!));

        PluginStructureType structType;
        if (versionDir != null) structType = PluginStructureType.MultiVersion;
        else if (!folder.Equals(folderToInspect, StringComparison.OrdinalIgnoreCase)) structType = PluginStructureType.NestedPackage;
        else if (pmllib != null && pmllib.Equals(folder, StringComparison.OrdinalIgnoreCase)) structType = PluginStructureType.Flat;
        else if (addins.Count > 0 && forms.Count == 0 && pmlIndexableCount == 0) structType = PluginStructureType.AddinOnly;
        else if (forms.Count == 0 && functions.Count > 0) structType = PluginStructureType.FunctionOnly;
        else structType = PluginStructureType.Standard;

        return new PluginInfo
        {
            Name = name, Path = folder, PmlLibPath = pmllib, PmlUiPath = pmlui, PmlNetPath = pmlnet, DfltsPath = dflts,
            TargetVersion = matchedVer, ResolvedVersionDir = versionDir,
            PmlIndexStatus = status, PmlIndexCount = indexCount, PmlFileCount = pmlIndexableCount,
            Forms = forms, Objects = objects, Functions = functions, Macros = macros, Assemblies = assemblies, UicConfigs = uics,
            Diagnostics = diagnostics, EntryCommands = entry, HotloadCommands = hot,
            AddinAssemblies = addins,
            StructureType = structType,
            PreferredLauncher = preferredLauncher,
        };
    }

    private static IEnumerable<string> EnumerateFiles(string folder, ISet<string>? excludedDirs = null)
    {
        var stack = new Stack<string>();
        stack.Push(folder);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            if (excludedDirs != null && excludedDirs.Contains(dir)) continue;
            IEnumerable<string> files, subs;
            try { files = Directory.EnumerateFiles(dir).ToList(); subs = Directory.EnumerateDirectories(dir).ToList(); }
            catch { continue; }
            foreach (var f in files) yield return f;
            foreach (var s in subs)
            {
                if (excludedDirs != null && excludedDirs.Contains(s)) continue;
                string n = Path.GetFileName(s).ToLowerInvariant();
                if (n.StartsWith('.') || n.Contains("backup") || n.Contains("bak")) continue;
                stack.Push(s);
            }
        }
    }

    private static string ReadHead(string file)
    {
        var fi = new FileInfo(file);
        if (fi.Length > MaxParseBytes) return string.Empty;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[Math.Min(fi.Length, 256 * 1024)];
        int n = fs.Read(buf, 0, buf.Length);
        return Encoding.Latin1.GetString(buf, 0, n);
    }

    // ── helpers for paths and external plugins ───────────────────────────────────

    public static string ExtractPluginNameFromPath(string path)
    {
        string norm = SepPaths.Normalize(path);
        if (norm.Length == 0) return string.Empty;
        int pIdx = norm.IndexOf(@"\Plugins\", StringComparison.OrdinalIgnoreCase);
        if (pIdx >= 0)
        {
            string after = norm[(pIdx + @"\Plugins\".Length)..];
            string pluginName = after.Split('\\', '/')[0];
            if (!string.IsNullOrEmpty(pluginName)) return pluginName;
        }
        string leaf = Path.GetFileName(norm).ToLowerInvariant();
        if (leaf is "pmllib" or "pml" or "pdmsui" or "pmlui" or "bin" or "dflts" or "defaults")
        {
            string? parent = Path.GetDirectoryName(norm);
            return parent != null ? Path.GetFileName(parent) : string.Empty;
        }
        return Path.GetFileName(norm);
    }

    public List<string> DiscoverPluginDirsFromCustomEvars()
    {
        string custom = CustomEvarsPath;
        var dirs = new List<string>();
        if (!File.Exists(custom)) return dirs;
        string text;
        try { text = SepPaths.ReadTextSmart(custom).Text; } catch { return dirs; }

        string root = PluginsDir.TrimEnd('\\', '/');
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("rem [SEP ADOPTED PLUGINS:", StringComparison.OrdinalIgnoreCase))
            {
                int colonIdx = t.IndexOf(']');
                if (colonIdx > 0) t = t[(colonIdx + 1)..].Trim();
            }
            else if (t.StartsWith("rem", StringComparison.OrdinalIgnoreCase) || t.StartsWith("::", StringComparison.Ordinal))
            {
                continue;
            }

            var ms = Regex.Match(t, @"^(?:if\s+exist\s+""[^""]*""\s+)?set\s+(?:PMLLIB|PMLNET|CAF_ADDINS_PATH|PMLUI|AVEVA_DESIGN_DFLTS)=(.+)$", RegexOptions.IgnoreCase);
            if (!ms.Success) continue;
            foreach (var part in ms.Groups[1].Value.Split(';'))
            {
                string p = part.Trim().Trim('"').Trim();
                if (p.Length == 0 || p.StartsWith('%')) continue;
                string norm = SepPaths.Normalize(p);

                // If inside PluginsDir, resolve to top-level plugin root
                if (norm.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    string rel = norm[(root.Length + 1)..];
                    string pluginName = rel.Split('\\', '/')[0];
                    string actualPluginDir = Path.Combine(root, pluginName);
                    if (Directory.Exists(actualPluginDir) && seen.Add(actualPluginDir))
                    {
                        dirs.Add(actualPluginDir);
                    }
                    continue;
                }

                string leaf = Path.GetFileName(norm).ToLowerInvariant();
                string rootCandidate = (leaf is "pmllib" or "pml" or "pdmsui" or "pmlui" or "bin" or "dflts" or "defaults")
                    ? Path.GetDirectoryName(norm) ?? norm
                    : norm;
                if (Directory.Exists(rootCandidate) && seen.Add(rootCandidate))
                {
                    dirs.Add(rootCandidate);
                }
            }
        }
        return dirs;
    }

    // ── enable / disable through custom_evars.bat ───────────────────────────────

    public List<string> ReadEnabled()
    {
        string custom = CustomEvarsPath;
        if (!File.Exists(custom)) return new List<string>();
        string text;
        try { text = SepPaths.ReadTextSmart(custom).Text; } catch { return new List<string>(); }
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. From managed block (authoritative: read from plugin comment header)
        var mb = BlockRe.Match(text);
        if (mb.Success)
        {
            foreach (var line in mb.Value.Split('\n'))
            {
                string t = line.Trim();
                var mp = Regex.Match(t, @"^rem\s+---\s+E3D Plugin:\s*([^\r\n-]+?)\s*---", RegexOptions.IgnoreCase);
                if (mp.Success) enabled.Add(mp.Groups[1].Value.Trim());
            }
        }

        // 2. From unmanaged lines outside managed blocks (e.g. legacy hand-written configs before adoption)
        string outside = BlockRe.Replace(text, string.Empty);
        outside = ProjectsBlockRe.Replace(outside, string.Empty);
        foreach (var line in outside.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("rem", StringComparison.OrdinalIgnoreCase) || t.StartsWith("::", StringComparison.Ordinal)) continue;
            var ms = Regex.Match(t, @"^(?:if\s+exist\s+""[^""]*""\s+)?set\s+(?:PMLLIB|PMLNET|CAF_ADDINS_PATH|PMLUI|AVEVA_DESIGN_DFLTS)=(.+)$", RegexOptions.IgnoreCase);
            if (ms.Success)
            {
                foreach (var part in ms.Groups[1].Value.Split(';'))
                {
                    string p = part.Trim().Trim('"').Trim();
                    if (p.Length == 0 || p.StartsWith('%')) continue;
                    string name = ExtractPluginNameFromPath(p);
                    if (name.Length > 0) enabled.Add(name);
                }
            }
        }

        return enabled.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<ToolResult> SetEnabledAsync(string name, bool enabled) => Task.Run(() =>
    {
        try
        {
            lock (_writeGate)
            {
                var current = new HashSet<string>(ReadEnabled(), StringComparer.OrdinalIgnoreCase);
                if (enabled) current.Add(name); else current.Remove(name);
                var sorted = current.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                WriteBlock(sorted);
                SyncE3dRibbon(sorted);
            }
            return ToolResult.Success(string.Format(enabled ? Strings.Plugins_Enabled : Strings.Plugins_Disabled, name));
        }
        catch (Exception ex)
        {
            return ToolResult.Failure(string.Format(Strings.Plugins_WriteFailed, ex.Message));
        }
    });

    public Task<ToolResult> SetAllEnabledAsync(IEnumerable<PluginInfo> plugins, bool enabled) => Task.Run(() =>
    {
        try
        {
            var names = enabled ? plugins.Select(p => p.Name).ToList() : new List<string>();
            lock (_writeGate)
            {
                WriteBlock(names);
                SyncE3dRibbon(names);
            }
            return ToolResult.Success(enabled ? string.Format(Strings.Plugins_AllEnabled, names.Count) : Strings.Plugins_AllDisabled);
        }
        catch (Exception ex)
        {
            return ToolResult.Failure(string.Format(Strings.Plugins_WriteFailed, ex.Message));
        }
    });

    /// <summary>
    /// Enables and disables several plug-ins in one write; every other plug-in keeps its state (the headless
    /// installer switch, see PluginCli). Disabling withdraws the add-ins SEP deployed for them from E3D.
    /// </summary>
    public Task<ToolResult> ChangeEnabledAsync(IEnumerable<string> enable, IEnumerable<string> disable) => Task.Run(() =>
    {
        try
        {
            int count;
            lock (_writeGate)
            {
                var current = new HashSet<string>(ReadEnabled(), StringComparer.OrdinalIgnoreCase);
                var off = disable.Where(n => !enable.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
                foreach (var n in off) current.Remove(n);
                foreach (var n in enable) current.Add(n);
                var sorted = current.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                count = sorted.Count;
                WriteBlock(sorted);
                // add-ins of the plug-ins switched off, also ones deployed before SEP tracked them; the sync below
                // puts back any add-in a still-enabled plug-in shares with them
                string installDir = SepPaths.Normalize(_catalog.Paths.InstallDir);
                if (installDir.Length > 0 && Directory.Exists(installDir))
                {
                    foreach (var n in off)
                    {
                        string dir = Path.Combine(PluginsDir, n);
                        if (Directory.Exists(dir)) WithdrawAddinsForPlugin(installDir, n, dir);
                    }
                }
                // the sync already scanned every plug-in: the macro is built from that list, not from a third scan
                var all = SyncE3dRibbon(sorted) ?? Scan(autoHeal: false);
                try { GenerateHotloadMacro(all); } catch { }
            }
            return ToolResult.Success(string.Format(Strings.Plugins_AllEnabled, count));
        }
        catch (Exception ex)
        {
            return ToolResult.Failure(string.Format(Strings.Plugins_WriteFailed, ex.Message));
        }
    });

    /// <summary>
    /// When no plug-in is enabled any more (SEP itself is being removed from the PC): deletes SEP.uic and its
    /// DesignCustomization.xml entry, so E3D does not show an empty SEP tab whose "open SEP" button points nowhere.
    /// </summary>
    public bool RemoveRibbonIfUnused()
    {
        if (ReadEnabled().Count > 0) return false;
        string installDir = SepPaths.Normalize(_catalog.Paths.InstallDir);
        if (installDir.Length == 0 || !Directory.Exists(installDir)) return false;
        string uic = Path.Combine(installDir, "SEP.uic");
        if (File.Exists(uic)) File.Delete(uic);
        RemovePanelAddin(installDir);
        string xmlPath = Path.Combine(installDir, "DesignCustomization.xml");
        if (File.Exists(xmlPath))
        {
            string text = File.ReadAllText(xmlPath, Encoding.UTF8);
            string cleaned = Regex.Replace(text, @"\s*<CustomizationFile\s+Name=""SEP""[^>]*/>", string.Empty, RegexOptions.IgnoreCase);
            if (cleaned != text) File.WriteAllText(xmlPath, cleaned, new UTF8Encoding(false));
        }
        return true;
    }

    /// <summary>Rewrites the plug-ins block; the projects block is kept last, as e3d_plugin.write_plugins_block does.</summary>
    private void WriteBlock(List<string> enabledNames)
    {
        string localDir = _catalog.LocalProjectsDir;
        Directory.CreateDirectory(localDir);
        string custom = CustomEvarsPath;
        string text; Encoding enc;
        bool existed = File.Exists(custom);
        if (existed) (text, enc) = SepPaths.ReadTextSmart(custom);
        else (text, enc) = ("@echo off\r\n", SepPaths.Gbk);

        text = BlockRe.Replace(text, string.Empty);
        string block = BuildBlock(enabledNames);

        var pm = ProjectsBlockRe.Match(text);
        if (pm.Success)
        {
            string projectsBlock = pm.Value.Trim();
            string before = ProjectsBlockRe.Replace(text, string.Empty).TrimEnd('\r', '\n');
            text = before + "\r\n\r\n" + block + "\r\n\r\n" + projectsBlock + "\r\n";
        }
        else
        {
            text = text.TrimEnd('\r', '\n') + "\r\n\r\n" + block + "\r\n";
        }

        string bak = custom + ".sep.bak";
        if (existed && !File.Exists(bak)) File.Copy(custom, bak);
        File.WriteAllText(custom, text, enc);
    }

    public string BuildBlock(List<string> enabledNames, IReadOnlyDictionary<string, string>? customPluginPaths = null)
    {
        var lines = new List<string> { BlockStart };
        string root = PluginsDir;
        var extDirs = DiscoverPluginDirsFromCustomEvars()
            .DistinctBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(d => Path.GetFileName(d), d => d, StringComparer.OrdinalIgnoreCase);

        foreach (var name in enabledNames)
        {
            string? dir = null;
            if (customPluginPaths != null && customPluginPaths.TryGetValue(name, out var cp) && Directory.Exists(cp))
                dir = cp;
            else if (Directory.Exists(Path.Combine(root, name)))
                dir = Path.Combine(root, name);
            else if (extDirs.TryGetValue(name, out var ep) && Directory.Exists(ep))
                dir = ep;

            if (dir == null || !Directory.Exists(dir)) continue;
            var info = Inspect(dir, _catalog.Paths.InstallDir, _catalog.Paths.E3dVersion);
            lines.Add($"rem --- E3D Plugin: {name} ---");
            if (info.PmlLibPath != null)
            {
                var pmlDirs = new List<string> { info.PmlLibPath };
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(info.PmlLibPath))
                    {
                        if (Directory.EnumerateFiles(sub, "*.*", SearchOption.AllDirectories)
                            .Any(f => PmlExts.Contains(Path.GetExtension(f)) || f.EndsWith(".mac", StringComparison.OrdinalIgnoreCase)))
                        {
                            pmlDirs.Add(sub);
                        }
                    }
                }
                catch { }

                string pmlJoined = string.Join(";", pmlDirs.Distinct(StringComparer.OrdinalIgnoreCase));
                lines.Add($"if exist \"{info.PmlLibPath}\" set PMLLIB={pmlJoined};%PMLLIB%");
            }

            if (info.ResolvedVersionDir != null && !info.ResolvedVersionDir.Equals(info.PmlLibPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (Directory.EnumerateFiles(info.ResolvedVersionDir, "*.*")
                        .Any(f => PmlExts.Contains(Path.GetExtension(f)) || f.EndsWith(".mac", StringComparison.OrdinalIgnoreCase)))
                    {
                        lines.Add($"if exist \"{info.ResolvedVersionDir}\" set PMLLIB={info.ResolvedVersionDir};%PMLLIB%");
                    }
                }
                catch { }
            }

            if (info.PmlUiPath != null)
            {
                lines.Add($"if exist \"{info.PmlUiPath}\" set PMLUI={info.PmlUiPath};%PMLUI%");
                lines.Add($"if exist \"{info.PmlUiPath}\" set PDMSUI={info.PmlUiPath};%PDMSUI%");
            }
            if (info.PmlNetPath != null)
            {
                lines.Add($"if exist \"{info.PmlNetPath}\" set PMLNET={info.PmlNetPath};%PMLNET%");
                lines.Add($"if exist \"{info.PmlNetPath}\" set CAF_ADDINS_PATH={info.PmlNetPath};%CAF_ADDINS_PATH%");
            }
            if (info.DfltsPath != null) lines.Add($"if exist \"{info.DfltsPath}\" set AVEVA_DESIGN_DFLTS={info.DfltsPath};%AVEVA_DESIGN_DFLTS%");
        }
        lines.Add(BlockEnd);
        return string.Join("\r\n", lines);
    }

    /// <summary>
    /// Scans custom_evars.bat for hand-written plugin and project configurations outside the SEP managed blocks,
    /// backs up the original file, safely comments out the unmanaged lines, and migrates them into standard managed blocks.
    /// </summary>
    public AdoptionReport AdoptLegacyConfigs(bool force = false)
    {
        string custom = CustomEvarsPath;
        if (!File.Exists(custom))
        {
            return new AdoptionReport(false, 0, 0, new(), new(), null, "custom_evars.bat not found");
        }

        string text;
        Encoding enc;
        try { (text, enc) = SepPaths.ReadTextSmart(custom); }
        catch (Exception ex)
        {
            return new AdoptionReport(false, 0, 0, new(), new(), null, $"Failed to read custom_evars.bat: {ex.Message}");
        }

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var adoptedPluginNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var adoptedProjectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modifiedLines = new List<string>();

        bool inPluginsBlock = false;
        bool inProjectsBlock = false;
        bool hasUnmanaged = false;

        // First pass: detect unmanaged lines
        for (int i = 0; i < lines.Count; i++)
        {
            string raw = lines[i].Trim();
            if (raw.Contains(BlockStart)) { inPluginsBlock = true; continue; }
            if (raw.Contains(BlockEnd)) { inPluginsBlock = false; continue; }
            if (raw.Contains(ProjectsBlockStart)) { inProjectsBlock = true; continue; }
            if (raw.Contains(ProjectsBlockEnd)) { inProjectsBlock = false; continue; }

            if (inPluginsBlock || inProjectsBlock) continue;
            if (raw.StartsWith("rem", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("::", StringComparison.Ordinal)) continue;

            // Check if unmanaged plugin line
            var mp = Regex.Match(raw, @"^(?:if\s+exist\s+""[^""]*""\s+)?set\s+(?:PMLLIB|PMLNET|CAF_ADDINS_PATH|PMLUI|AVEVA_DESIGN_DFLTS)=(.+)$", RegexOptions.IgnoreCase);
            if (mp.Success)
            {
                hasUnmanaged = true;
                foreach (var part in mp.Groups[1].Value.Split(';'))
                {
                    string p = part.Trim().Trim('"').Trim();
                    if (p.Length == 0 || p.StartsWith('%')) continue;
                    string name = ExtractPluginNameFromPath(p);
                    if (name.Length > 0) adoptedPluginNames.Add(name);
                }
                continue;
            }

            // Check if unmanaged project call line
            var mc = Regex.Match(raw, @"^\s*(?:if\s+(?:not\s+)?exist\s+[^\r\n]+?\s+)?call\s+(?:""([^""]+)""|([^\s\r\n]+))", RegexOptions.IgnoreCase);
            if (mc.Success)
            {
                string target = (mc.Groups[1].Success ? mc.Groups[1].Value : mc.Groups[2].Value).Trim().Trim('"').Trim();
                string fn = Path.GetFileName(target).ToLowerInvariant();
                if (fn.Contains("projects.bat") || fn.Contains("custom_evars.bat") || fn.Contains("custom_evar.bat") || fn.Contains("evars.bat"))
                    continue;
                if (fn.EndsWith(".bat", StringComparison.Ordinal))
                {
                    hasUnmanaged = true;
                    string pName = LibraryScanner.ProjectName(target);
                    adoptedProjectNames.Add(pName);
                }
            }
        }

        if (!hasUnmanaged && !force)
        {
            return new AdoptionReport(false, 0, 0, new(), new(), null, Strings.Tools_CheckAdoptClean);
        }

        // Timestamped backup before modifying
        string backupPath = $"{custom}.adopt_bak_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
        try
        {
            File.Copy(custom, backupPath, overwrite: true);
        }
        catch (Exception ex)
        {
            return new AdoptionReport(false, 0, 0, new(), new(), null, $"Failed to create backup: {ex.Message}");
        }

        var existingEnabled = new HashSet<string>(ReadEnabled(), StringComparer.OrdinalIgnoreCase);
        bool inManagedBlock = false;

        foreach (var line in lines)
        {
            string raw = line.Trim();
            if (raw.StartsWith(BlockStart, StringComparison.OrdinalIgnoreCase) || raw.StartsWith(ProjectsBlockStart, StringComparison.OrdinalIgnoreCase))
            {
                inManagedBlock = true;
                modifiedLines.Add(line);
                continue;
            }
            if (raw.StartsWith(BlockEnd, StringComparison.OrdinalIgnoreCase) || raw.StartsWith(ProjectsBlockEnd, StringComparison.OrdinalIgnoreCase))
            {
                inManagedBlock = false;
                modifiedLines.Add(line);
                continue;
            }
            if (inManagedBlock || raw.Length == 0 || raw.StartsWith("rem", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("::", StringComparison.Ordinal))
            {
                modifiedLines.Add(line);
                continue;
            }

            // Check if unmanaged plugin line
            var mp = Regex.Match(raw, @"^(?:if\s+exist\s+""[^""]*""\s+)?set\s+(?:PMLLIB|PMLNET|CAF_ADDINS_PATH|PMLUI|AVEVA_DESIGN_DFLTS)=(.+)$", RegexOptions.IgnoreCase);
            if (mp.Success)
            {
                string tag = string.Empty;
                foreach (var part in mp.Groups[1].Value.Split(';'))
                {
                    string p = part.Trim().Trim('"').Trim();
                    if (p.Length == 0 || p.StartsWith('%')) continue;
                    string name = ExtractPluginNameFromPath(p);
                    if (name.Length > 0)
                    {
                        existingEnabled.Add(name);
                        adoptedPluginNames.Add(name);
                    }
                }
                foreach (var part in mp.Groups[1].Value.Split(';'))
                {
                    string p = part.Trim().Trim('"').Trim();
                    if (p.Length == 0 || p.StartsWith('%')) continue;
                    string name = ExtractPluginNameFromPath(p);
                    if (name.Length > 0) { tag = name; break; }
                }
                if (tag.Length == 0) tag = "legacy";
                modifiedLines.Add($"rem [SEP ADOPTED PLUGINS: {tag}] {line}");
                continue;
            }

            // Check if unmanaged project call line
            var mc = Regex.Match(raw, @"^\s*(?:if\s+(?:not\s+)?exist\s+[^\r\n]+?\s+)?call\s+(?:""([^""]+)""|([^\s\r\n]+))", RegexOptions.IgnoreCase);
            if (mc.Success)
            {
                string target = (mc.Groups[1].Success ? mc.Groups[1].Value : mc.Groups[2].Value).Trim().Trim('"').Trim();
                string fn = Path.GetFileName(target).ToLowerInvariant();
                if (fn.Contains("projects.bat") || fn.Contains("custom_evars.bat") || fn.Contains("custom_evar.bat") || fn.Contains("evars.bat"))
                {
                    modifiedLines.Add(line);
                    continue;
                }
                if (fn.EndsWith(".bat", StringComparison.Ordinal))
                {
                    string pName = LibraryScanner.ProjectName(target);
                    adoptedProjectNames.Add(pName);
                    modifiedLines.Add($"rem [SEP ADOPTED PROJECT: {pName}] {line}");
                    continue;
                }
            }

            modifiedLines.Add(line);
        }

        if (adoptedPluginNames.Count == 0 && adoptedProjectNames.Count == 0 && !force)
        {
            return new AdoptionReport(false, 0, 0, new(), new(), null, Strings.Tools_CheckAdoptClean);
        }

        string newText = string.Join("\r\n", modifiedLines);

        // Regenerate the SEP MANAGED PLUGINS block with all enabled plugins
        newText = BlockRe.Replace(newText, string.Empty);
        string newPluginBlock = BuildBlock(existingEnabled.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());

        var pjm = ProjectsBlockRe.Match(newText);
        if (pjm.Success)
        {
            string projBlock = pjm.Value.Trim();
            string before = ProjectsBlockRe.Replace(newText, string.Empty).TrimEnd('\r', '\n');
            newText = before + "\r\n\r\n" + newPluginBlock + "\r\n\r\n" + projBlock + "\r\n";
        }
        else
        {
            newText = newText.TrimEnd('\r', '\n') + "\r\n\r\n" + newPluginBlock + "\r\n";
        }

        try
        {
            File.WriteAllText(custom, newText, enc);
            SyncE3dRibbon(existingEnabled);
        }
        catch (Exception ex)
        {
            try { File.Copy(backupPath, custom, overwrite: true); } catch { }
            return new AdoptionReport(false, 0, 0, new(), new(), backupPath, $"Failed to write adopted custom_evars: {ex.Message}");
        }

        string msg = string.Format(Strings.Plugins_AdoptedBody, adoptedPluginNames.Count, adoptedProjectNames.Count, Path.GetFileName(backupPath));
        return new AdoptionReport(
            true,
            adoptedPluginNames.Count,
            adoptedProjectNames.Count,
            adoptedPluginNames.OrderBy(n => n).ToList(),
            adoptedProjectNames.OrderBy(n => n).ToList(),
            backupPath,
            msg
        );
    }

    // ── pml.index ────────────────────────────────────────────────────────────────

    public (bool Ok, string Message) RebuildIndex(string pmllib)
    {
        if (!Directory.Exists(pmllib)) return (false, Strings.Plugins_IndexNoDir);
        var groups = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumerateFiles(pmllib))
        {
            string fname = Path.GetFileName(file);
            string low = fname.ToLowerInvariant();
            if (!PmlExts.Contains(Path.GetExtension(low)) || low.EndsWith(".bak", StringComparison.Ordinal) || low.EndsWith(".old", StringComparison.Ordinal) || low.EndsWith(".invalid", StringComparison.Ordinal) || low.Contains(".bak")) continue;
            string rel = Path.GetRelativePath(pmllib, Path.GetDirectoryName(file)!).Replace('\\', '/');
            string key = rel == "." ? "/" : "/" + rel.Trim('/') + "/";
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<string>();
            list.Add(fname);
        }
        if (groups.Count == 0)
        {
            string idxPath = Path.Combine(pmllib, "pml.index");
            if (File.Exists(idxPath))
            {
                try { File.Delete(idxPath); } catch { }
            }
            return (true, Strings.Plugins_IndexNoFiles);
        }

        var lines = new List<string>();
        var keys = groups.Keys.Where(k => k != "/").ToList();
        if (groups.ContainsKey("/")) keys.Add("/");
        int total = 0;
        foreach (var k in keys)
        {
            lines.Add(k);
            foreach (var f in groups[k].OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) { lines.Add(f); total++; }
        }
        try
        {
            // E3D reads the index in the ANSI code page; written as ASCII, a Chinese file name became "?" and the
            // index counted as outdated (and was rebuilt) on every scan
            File.WriteAllText(Path.Combine(pmllib, "pml.index"), string.Join("\r\n", lines) + "\r\n", SepPaths.Gbk);
            return (true, string.Format(Strings.Plugins_IndexRebuilt, total));
        }
        catch (Exception ex)
        {
            return (false, string.Format(Strings.Plugins_IndexWriteFailed, ex.Message));
        }
    }

    public Task<ToolResult> RebuildAllIndexesAsync(IEnumerable<PluginInfo> plugins) => Task.Run(() =>
    {
        var output = new List<string>();
        int ok = 0;
        foreach (var p in plugins.Where(p => p.HasPmlLib && p.PmlFileCount > 0))
        {
            var (success, msg) = RebuildIndex(p.PmlLibPath!);
            if (success) ok++;
            output.Add($"{p.Name}: {msg}");
        }
        return ToolResult.Success(string.Format(Strings.Plugins_IndexAllDone, ok), output);
    });

    // ── hot-load macro / conflicts / chain ───────────────────────────────────────

    public (string Path, string Content) GenerateHotloadMacro(IEnumerable<PluginInfo> plugins)
    {
        var enabled = plugins.Where(p => p.Enabled).ToList();
        string path = Path.Combine(PluginsDir, "load_all_plugins.mac");
        var lines = new List<string>
        {
            "-- ========================================================",
            "-- AVEVA E3D Plugin Dynamic Hot-Load Macro",
            "-- Auto-generated by SEP (Smart E3D Project Launcher)",
            "-- Usage in E3D: $m " + path,
            "-- ========================================================",
            "-- 1. Rehash all PML definitions into memory",
            "pml rehash all",
            "",
            "-- 2. Import PML.NET Assemblies",
        };
        foreach (var a in enabled.SelectMany(p => p.Assemblies))
        {
            if (a.Kind != "addin" && !string.IsNullOrWhiteSpace(a.CallCommand))
            {
                string asmPathNoExt = Path.Combine(Path.GetDirectoryName(a.Path) ?? "", Path.GetFileNameWithoutExtension(a.File)).Replace('\\', '/');
                lines.Add($"import '{a.Name}'");
                lines.Add("handle any");
                lines.Add($"  import '{asmPathNoExt}'");
                lines.Add("  handle any");
                lines.Add("  endhandle");
                lines.Add("endhandle");
            }
        }
        lines.Add("");
        lines.Add("-- 3. Register Plugin Commands & Synonyms");
        foreach (var p in enabled)
        {
            string loadMac = Path.Combine(p.Path, "load.pmlmac");
            if (File.Exists(loadMac))
            {
                lines.Add($"$m {loadMac.Replace('\\', '/')}");
            }
        }
        lines.Add("");
        lines.Add("$P ========================================================");
        lines.Add($"$P [SEP] {enabled.Count} E3D plugins successfully hot-loaded!");
        lines.Add("$P Available Entry Commands:");
        foreach (var p in enabled)
            lines.Add($"$P   * {p.Name}: {(p.EntryCommands.Count > 0 ? string.Join(", ", p.EntryCommands) : "No direct form")}");
        lines.Add("$P ========================================================");
        string content = string.Join("\r\n", lines) + "\r\n";
        try
        {
            Directory.CreateDirectory(PluginsDir);
            if (!File.Exists(path) || File.ReadAllText(path, Encoding.UTF8) != content)
                File.WriteAllText(path, content, new UTF8Encoding(false));
            SyncDesInitMac(path);
        }
        catch (Exception ex)
        {
            App.Log($"hotload macro: {ex.Message}");
        }
        return (path, content);
    }

    public void SyncDesInitMac(string hotloadMacroPath)
    {
        try
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string install = SepPaths.Normalize(_catalog.Paths.InstallDir);
            if (!string.IsNullOrEmpty(install))
            {
                string drive = Path.GetPathRoot(install) ?? "D:\\";
                string stdDflts = Path.Combine(drive, "AVEVA", "Everything3D", "Data", "DFLTS3.1", "des-init-mac");
                if (File.Exists(stdDflts)) candidates.Add(stdDflts);
                string dataRoot = Path.Combine(drive, "AVEVA", "Everything3D", "Data");
                if (Directory.Exists(dataRoot))
                {
                    foreach (var d in Directory.EnumerateDirectories(dataRoot, "DFLTS*"))
                    {
                        string f = Path.Combine(d, "des-init-mac");
                        if (File.Exists(f)) candidates.Add(f);
                    }
                }
            }

            string block = $"{HotloadStart}\r\n!sepHotloadMac = '{hotloadMacroPath.Replace('\\', '/')}'\r\n!sepHotloadFile = object FILE(!sepHotloadMac)\r\nif (!sepHotloadFile.exists()) then\r\n  $M \"$!<sepHotloadMac>\"\r\n  handle ANY\r\n  endhandle\r\nendif\r\n{HotloadEnd}";
            foreach (var file in candidates)
            {
                // The file keeps its own encoding: read and written as ASCII, every GBK comment in E3D's init macro
                // turned into "?" and was written back that way on each refresh.
                var (text, enc) = SepPaths.ReadTextSmart(file);
                string body = HotloadBlockRe.Replace(text, string.Empty).TrimEnd();
                string updated = string.IsNullOrWhiteSpace(body)
                    ? block + "\r\n"
                    : body + "\r\n\r\n" + block + "\r\n";
                if (updated == text) continue;   // E3D's init macro is not touched while nothing changed
                File.WriteAllText(file, updated, enc);
            }
        }
        catch (Exception ex)
        {
            App.Log($"SyncDesInitMac: {ex.Message}");
        }
    }

    private const string HotloadStart = "-- >>> SEP MANAGED HOTLOAD (do not edit) >>>";
    private const string HotloadEnd = "-- <<< SEP MANAGED HOTLOAD <<<";
    private static readonly Regex HotloadBlockRe = new(
        @"(?ms)^[ \t]*" + Regex.Escape(HotloadStart) + @".*?" + Regex.Escape(HotloadEnd) + @"[ \t]*\r?\n?", RegexOptions.Compiled);

    public static List<PluginConflict> DetectConflicts(IEnumerable<PluginInfo> plugins)
    {
        var map = new Dictionary<string, (string Kind, List<string> Plugins)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in plugins.Where(p => p.Enabled))
        {
            foreach (var s in p.Forms) Add($"!!{s.Name}", "form", p.Name);
            foreach (var s in p.Objects) Add(s.Name, "object", p.Name);
            foreach (var s in p.Functions) Add($"!!{s.Name}()", "function", p.Name);
            foreach (var s in p.Assemblies) Add(s.Name + ".dll", "assembly", p.Name);
        }
        return map.Where(kv => kv.Value.Plugins.Count > 1)
            .Select(kv => new PluginConflict(kv.Key, kv.Value.Kind, kv.Value.Plugins))
            .OrderBy(c => c.Symbol, StringComparer.OrdinalIgnoreCase).ToList();

        void Add(string symbol, string kind, string plugin)
        {
            string key = kind + ":" + symbol;
            if (!map.TryGetValue(key, out var entry)) map[key] = entry = (kind, new List<string>());
            if (!entry.Plugins.Contains(plugin)) entry.Plugins.Add(plugin);
        }
    }

    /// <summary>The PMLLIB / PMLUI / PMLNET / DFLTS entries E3D ends up with, in order: enabled plug-ins (prepended priority) first, then install defaults.</summary>
    public List<(string Variable, string Source, string Path)> ResolutionChain(IEnumerable<PluginInfo> plugins)
    {
        var chain = new List<(string, string, string)>();

        // 1. Enabled plugins (highest priority, prepended)
        foreach (var p in plugins.Where(p => p.Enabled))
        {
            if (p.PmlLibPath != null) chain.Add(("PMLLIB", p.Name, p.PmlLibPath));
            if (p.PmlUiPath != null) chain.Add(("PMLUI", p.Name, p.PmlUiPath));
            if (p.PmlNetPath != null) chain.Add(("PMLNET", p.Name, p.PmlNetPath));
            if (p.DfltsPath != null) chain.Add(("AVEVA_DESIGN_DFLTS", p.Name, p.DfltsPath));
        }

        // 2. Hand-written entries of custom_evars.bat outside the managed blocks
        string custom = CustomEvarsPath;
        if (File.Exists(custom))
        {
            try
            {
                string text = SepPaths.ReadTextSmart(custom).Text;
                text = BlockRe.Replace(text, string.Empty);
                text = ProjectsBlockRe.Replace(text, string.Empty);
                foreach (var line in text.Split('\n'))
                {
                    var m = Regex.Match(line.Trim(), @"^(?:if\s+exist\s+""[^""]*""\s+)?set\s+(PMLLIB|PMLUI|PMLNET|CAF_ADDINS_PATH|AVEVA_DESIGN_DFLTS)=(.+)$", RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    foreach (var part in m.Groups[2].Value.Split(';'))
                    {
                        string p = part.Trim();
                        if (p.Length == 0 || p.StartsWith('%')) continue;
                        chain.Add((m.Groups[1].Value.ToUpperInvariant(), "custom_evars.bat", p));
                    }
                }
            }
            catch { }
        }

        // 3. E3D base installation defaults (fallback)
        string install = SepPaths.Normalize(_catalog.Paths.InstallDir);
        if (install.Length > 0)
        {
            chain.Add(("PMLLIB", "E3D", Path.Combine(install, "pmllib")));
            chain.Add(("PMLUI", "E3D", Path.Combine(install, "PMLUI")));
        }

        return chain;
    }

    // ── create / import / open ───────────────────────────────────────────────────

    public Task<(bool Ok, string Message, string? Path)> CreateSkeletonAsync(string name, bool pmllib, bool pmlnet, bool pmlui) => Task.Run(() =>
    {
        string safe = Regex.Replace(name.Trim(), @"[^a-zA-Z0-9_\-]", string.Empty);
        if (safe.Length == 0) return (false, Strings.Plugins_NameInvalid, (string?)null);
        string target = Path.Combine(PluginsDir, safe);
        if (Directory.Exists(target)) return (false, string.Format(Strings.Plugins_AlreadyExists, safe), null);
        try
        {
            Directory.CreateDirectory(target);
            if (pmllib)
            {
                string lib = Path.Combine(target, "pmllib");
                Directory.CreateDirectory(Path.Combine(lib, "objects"));
                Directory.CreateDirectory(Path.Combine(lib, "forms"));
                Directory.CreateDirectory(Path.Combine(lib, "functions"));
                string fnc = Path.Combine(lib, "functions", $"{safe.ToLowerInvariant()}_hello.pmlfnc");
                File.WriteAllText(fnc, $"define function !!{safe.ToLowerInvariant()}_hello()\r\n  $P Hello from {safe} plugin!\r\nendfunction\r\n", new UTF8Encoding(false));
                RebuildIndex(lib);
            }
            if (pmlnet) Directory.CreateDirectory(Path.Combine(target, "bin"));
            if (pmlui) Directory.CreateDirectory(Path.Combine(target, "pdmsui"));
            File.WriteAllText(Path.Combine(target, "README.md"), $"# {safe}\r\n\r\nCreated by SEP plug-in manager.\r\n", new UTF8Encoding(false));
            return (true, string.Format(Strings.Plugins_Created, safe), target);
        }
        catch (Exception ex)
        {
            return (false, string.Format(Strings.Plugins_CreateFailed, ex.Message), null);
        }
    });

    public Task<(bool Ok, string Message, string? Name)> ImportAsync(string source) => Task.Run(() =>
    {
        string src = SepPaths.Normalize(source);
        if (!File.Exists(src) && !Directory.Exists(src)) return (false, string.Format(Strings.Plugins_ImportMissing, src), (string?)null);
        string root = PluginsDir;
        try
        {
            Directory.CreateDirectory(root);
            string baseName = Path.GetFileNameWithoutExtension(src.TrimEnd('\\'));
            string safe = Regex.Replace(baseName, @"[^a-zA-Z0-9_\-\u4e00-\u9fa5]", "_").Trim('_');
            if (safe.Length == 0) safe = "Plugin_" + Guid.NewGuid().ToString("N")[..6];
            string target = Path.Combine(root, safe);

            if (Directory.Exists(src))
            {
                if (Directory.Exists(target)) target = Path.Combine(root, $"{safe}_{DateTime.Now:yyyyMMddHHmmss}");
                CopyDirectory(src, target);
            }
            else if (src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(target);
                ZipFile.ExtractToDirectory(src, target, overwriteFiles: true);
                var items = Directory.EnumerateFileSystemEntries(target).Where(e => !Path.GetFileName(e).StartsWith('.')).ToList();
                if (items.Count == 1 && Directory.Exists(items[0]))
                {
                    // MyPlugin.zip that wraps a single MyPlugin/ folder: unwrap it
                    foreach (var inner in Directory.EnumerateFileSystemEntries(items[0]).ToList())
                    {
                        string dest = Path.Combine(target, Path.GetFileName(inner));
                        if (Directory.Exists(inner)) Directory.Move(inner, dest); else File.Move(inner, dest, overwrite: true);
                    }
                    Directory.Delete(items[0]);
                }
            }
            else
            {
                Directory.CreateDirectory(target);
                File.Copy(src, Path.Combine(target, Path.GetFileName(src)), overwrite: true);
            }

            var info = Inspect(target);
            if (info.HasPmlLib) RebuildIndex(info.PmlLibPath!);
            return (true, string.Format(Strings.Plugins_Imported, Path.GetFileName(target)), Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            return (false, string.Format(Strings.Plugins_ImportFailed, ex.Message), null);
        }
    });

    /// <summary>
    /// Safely and completely uninstalls a plugin:
    ///  1. Disables plugin and removes it from custom_evars.bat.
    ///  2. Withdraws deployed Addin assemblies from E3D install directory and DesignAddins.xml.
    ///  3. Removes Ribbon tools from SEP.uic.
    ///  4. Cleans metadata from settings.
    ///  5. Moves the plugin directory to _recycle (or permanently deletes it).
    /// </summary>
    public Task<ToolResult> UninstallPluginAsync(string name, bool permanentDelete = false) => Task.Run(async () =>
    {
        try
        {
            string root = PluginsDir;
            string pluginDir = Path.Combine(root, name);
            if (!Directory.Exists(pluginDir))
            {
                var extDirs = DiscoverPluginDirsFromCustomEvars();
                var matched = extDirs.FirstOrDefault(d => Path.GetFileName(d).Equals(name, StringComparison.OrdinalIgnoreCase));
                if (matched != null && Directory.Exists(matched))
                {
                    pluginDir = matched;
                }
                else
                {
                    return ToolResult.Failure(string.Format(Strings.Plugins_UninstallDirMissing, name));
                }
            }

            // 1. Safely disable plugin first (cleans evars, syncs UIC and deployed addins)
            await SetEnabledAsync(name, false);

            // 2. Extra safety: explicitly withdraw any deployed addins matching this plugin
            string installDir = !string.IsNullOrEmpty(_catalog.Paths.InstallDir) && Directory.Exists(_catalog.Paths.InstallDir)
                ? SepPaths.Normalize(_catalog.Paths.InstallDir)
                : (E3dLocator.InstallDir ?? string.Empty);

            if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
            {
                WithdrawAddinsForPlugin(installDir, name, pluginDir);
            }

            // 3. Clear custom metadata
            _catalog.SetPluginDisplayName(name, null);

            // 4. Remove physical folder (move to recycle backup or delete)
            if (permanentDelete)
            {
                Directory.Delete(pluginDir, recursive: true);
            }
            else
            {
                string recycleBase = Path.Combine(root, RecycleDirName);
                Directory.CreateDirectory(recycleBase);
                string recycleDir = Path.Combine(recycleBase, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}");
                Directory.Move(pluginDir, recycleDir);
            }

            // 5. Trigger resync of Ribbon
            SyncE3dRibbon();

            return ToolResult.Success(string.Format(Strings.Plugins_UninstallSuccess, name));
        }
        catch (Exception ex)
        {
            return ToolResult.Failure(string.Format(Strings.Plugins_UninstallFailed, ex.Message));
        }
    });

    /// <summary>
    /// Withdraws the add-ins this plug-in put into the E3D folder, and nothing else. A plug-in's bin often carries
    /// libraries E3D ships too (System.Memory, System.Text.Json, ...): deleting every same-named DLL from the E3D
    /// folder broke E3D itself. Only these go: add-ins SEP recorded deploying from this folder
    /// (.sep_managed_addins.json), and add-in assemblies of the plug-in whose copy in the E3D folder is the same file
    /// size (a hard link or copy of the plug-in's own DLL). Framework and AVEVA names are never touched.
    /// </summary>
    private static void WithdrawAddinsForPlugin(string installDir, string pluginName, string pluginDir)
    {
        try
        {
            string xmlPath = Path.Combine(installDir, "DesignAddins.xml");
            string root = Path.GetFullPath(pluginDir).TrimEnd('\\') + "\\";
            var candidateDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string trackingPath = Path.Combine(installDir, ManagedAddinsFile);
            var tracked = new List<DeployedAddinRecord>();
            if (File.Exists(trackingPath))
            {
                try { tracked = System.Text.Json.JsonSerializer.Deserialize<List<DeployedAddinRecord>>(File.ReadAllText(trackingPath)) ?? new(); } catch { }
            }
            var ours = tracked.Where(r => r.SourceDll.StartsWith(root, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var r in ours) candidateDlls.Add(r.AddinName);

            foreach (var dll in Directory.EnumerateFiles(pluginDir, "*.dll", SearchOption.AllDirectories))
            {
                string asm = Path.GetFileNameWithoutExtension(dll);
                string target = Path.Combine(installDir, asm + ".dll");
                if (!File.Exists(target) || new FileInfo(target).Length != new FileInfo(dll).Length) continue;
                if (ClassifyAssembly(dll, installDir).IsAddin) candidateDlls.Add(asm);
            }
            candidateDlls.RemoveWhere(n => n.StartsWith("System.", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("Aveva.", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Newtonsoft.", StringComparison.OrdinalIgnoreCase) || n.Equals("mscorlib", StringComparison.OrdinalIgnoreCase));

            if (ours.Count > 0)
            {
                try
                {
                    var rest = tracked.Except(ours).ToList();
                    File.WriteAllText(trackingPath, System.Text.Json.JsonSerializer.Serialize(rest, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                }
                catch { }
            }

            if (candidateDlls.Count == 0) return;

            foreach (var asm in candidateDlls)
            {
                string targetDll = Path.Combine(installDir, asm + ".dll");
                string targetPdb = Path.Combine(installDir, asm + ".pdb");
                try { if (File.Exists(targetDll)) File.Delete(targetDll); } catch { }
                try { if (File.Exists(targetPdb)) File.Delete(targetPdb); } catch { }
            }

            if (File.Exists(xmlPath))
            {
                string text = File.ReadAllText(xmlPath, Encoding.UTF8);
                bool changed = false;
                foreach (var asm in candidateDlls)
                {
                    if (!string.IsNullOrEmpty(asm) && text.Contains($"<string>{asm}</string>", StringComparison.OrdinalIgnoreCase))
                    {
                        text = Regex.Replace(text, $@"\s*<string>{Regex.Escape(asm)}<\/string>", string.Empty, RegexOptions.IgnoreCase);
                        changed = true;
                    }
                }
                if (changed)
                {
                    File.WriteAllText(xmlPath, text, new UTF8Encoding(false));
                }
            }
        }
        catch { }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (var d in Directory.EnumerateDirectories(src)) CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    public void OpenFolder(string? path = null)
    {
        string dir = path ?? PluginsDir;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Log($"open folder: {ex.Message}");
        }
    }

    // ── Unified E3D Ribbon & UI Customization Engine ─────────────────────────────

    /// <summary>
    /// Synchronizes the unified E3D 【SEP】 Ribbon tab and cleanly unregisters all legacy scattered UI entries.
    /// Only plugins that are currently enabled in SEP will have their groups and buttons appear under 【SEP】.
    /// Blocking (a full plug-in scan and writes into the E3D folder): call <see cref="SyncE3dRibbonAsync"/> from the
    /// UI. Returns the scanned plug-ins, so a caller that needs them does not scan again; null when nothing was done.
    /// </summary>
    public List<PluginInfo>? SyncE3dRibbon(IEnumerable<string>? enabledNames = null)
    {
        try
        {
            lock (_writeGate)
            {
                var enabled = new HashSet<string>(enabledNames ?? ReadEnabled(), StringComparer.OrdinalIgnoreCase);
                string installDir = !string.IsNullOrEmpty(_catalog.Paths.InstallDir) && Directory.Exists(_catalog.Paths.InstallDir)
                    ? SepPaths.Normalize(_catalog.Paths.InstallDir)
                    : (E3dLocator.InstallDir ?? string.Empty);

                if (string.IsNullOrEmpty(installDir) || !Directory.Exists(installDir)) return null;

                var allPlugins = Scan(autoHeal: false);

                // 1. Generate the unified SEP.uic
                GenerateSepUic(installDir, enabled, allPlugins);

                // 2. Sync DesignCustomization.xml (registers SEP.uic, unregisters legacy NozzleMgr.uic)
                SyncDesignCustomizationXml(installDir);

                // 3. Clean legacy scattered injection files in E3D core directory
                CleanCoreUicFiles(installDir);

                // 4. Clean user profile UIC duplicates
                CleanUserDesignUic();

                // 5. Generic Sync DesignAddins.xml and deploy/link Add-in binaries
                SyncDesignAddins(installDir, allPlugins);
                return allPlugins;
            }
        }
        catch (Exception ex)
        {
            App.Log($"SyncE3dRibbon error: {ex.Message}");
            return null;
        }
    }

    private static void CleanCoreUicFiles(string installDir)
    {
        try
        {
            // 1. Clean AVEVA.Design.piping.uic of rogue Custom.Piping.PipelineAid
            string pipingUic = Path.Combine(installDir, "AVEVA.Design.piping.uic");
            if (File.Exists(pipingUic))
            {
                string text = File.ReadAllText(pipingUic, Encoding.UTF8);
                if (text.Contains("Custom.Piping.PipelineAid", StringComparison.OrdinalIgnoreCase))
                {
                    string bak = pipingUic + ".sep.bak";
                    if (!File.Exists(bak)) File.Copy(pipingUic, bak);

                    // Remove Tool element from Groups
                    text = Regex.Replace(text, @"\s*<Tool\s+Name=""Custom\.Piping\.PipelineAid""[^>]*\/>", string.Empty, RegexOptions.IgnoreCase);
                    // Remove ButtonTool element from Tools
                    text = Regex.Replace(text, @"\s*<ButtonTool\s+Name=""Custom\.Piping\.PipelineAid"">[\s\S]*?<\/ButtonTool>", string.Empty, RegexOptions.IgnoreCase);

                    File.WriteAllText(pipingUic, text, new UTF8Encoding(false));
                }
            }

            // 2. Backup and retire rogue NozzleMgr.uic in installDir (since it is now in SEP.uic)
            string nozzleUic = Path.Combine(installDir, "NozzleMgr.uic");
            if (File.Exists(nozzleUic))
            {
                string bak = nozzleUic + ".sep.bak";
                if (!File.Exists(bak)) File.Copy(nozzleUic, bak, true);
                try { File.Delete(nozzleUic); } catch { }
            }

            // 3. Backup and retire rogue PMLLIB\toolkit in installDir (served from Pipline_Aid plugin)
            string coreToolkit = Path.Combine(installDir, "PMLLIB", "toolkit");
            if (Directory.Exists(coreToolkit))
            {
                string bak = Path.Combine(installDir, "PMLLIB", "toolkit.sep.bak");
                if (!Directory.Exists(bak)) Directory.Move(coreToolkit, bak);
                else try { Directory.Delete(coreToolkit, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            App.Log($"CleanCoreUicFiles error: {ex.Message}");
        }
    }

    private static void SyncDesignCustomizationXml(string installDir)
    {
        string xmlPath = Path.Combine(installDir, "DesignCustomization.xml");
        if (!File.Exists(xmlPath)) return;
        try
        {
            string text = File.ReadAllText(xmlPath, Encoding.UTF8);
            bool changed = false;

            // Remove legacy NozzleMgr.uic entry if present
            if (text.Contains("<CustomizationFile Name=\"NozzleMgr\"", StringComparison.OrdinalIgnoreCase))
            {
                text = Regex.Replace(text, @"\s*<CustomizationFile\s+Name=""NozzleMgr""\s+Path=""NozzleMgr\.uic""\s*\/>", string.Empty, RegexOptions.IgnoreCase);
                changed = true;
            }

            // Ensure SEP.uic is registered
            if (!text.Contains("<CustomizationFile Name=\"SEP\"", StringComparison.OrdinalIgnoreCase))
            {
                int closeIdx = text.IndexOf("</UICustomizationFiles>", StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    string entry = "    <CustomizationFile Name=\"SEP\" Path=\"SEP.uic\" />\r\n  ";
                    text = text.Insert(closeIdx, entry);
                    changed = true;
                }
            }

            if (changed)
            {
                string bak = xmlPath + ".sep.bak";
                if (!File.Exists(bak)) File.Copy(xmlPath, bak);
                File.WriteAllText(xmlPath, text, new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            App.Log($"SyncDesignCustomizationXml error: {ex.Message}");
        }
    }

    private static void CleanUserDesignUic()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userUic = Path.Combine(appData, @"Aveva\AVEVA E3D Design\3.1\UserDesign.uic");
            if (!File.Exists(userUic)) return;

            string text = File.ReadAllText(userUic, Encoding.UTF8);
            if (text.Contains("Cad2E3D", StringComparison.OrdinalIgnoreCase))
            {
                string bak = userUic + ".sep.bak";
                if (!File.Exists(bak)) File.Copy(userUic, bak);

                string cleanUic = @"<?xml version=""1.0"" encoding=""utf-8""?>
<UserInterfaceCustomization xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" xmlns=""www.aveva.com"">
  <Version>1.0</Version>
  <FormsMetaData />
  <Tools />
  <InstanceTools />
  <MenuBar />
  <CommandBars />
  <TaskPanes />
  <ContextMenus />
  <AreaLeftTools />
  <AreaRightTools />
  <FooterTools />
  <NavigationMenuTools />
  <QATTools />
  <ContextualTabGroups />
  <TabToolbarTools />
  <Tabs />
  <MiniToolbarTools />
</UserInterfaceCustomization>";
                File.WriteAllText(userUic, cleanUic, new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            App.Log($"CleanUserDesignUic error: {ex.Message}");
        }
    }

    private const string ManagedAddinsFile = ".sep_managed_addins.json";

    private sealed class DeployedAddinRecord
    {
        public string AddinName { get; set; } = string.Empty;
        public string SourceDll { get; set; } = string.Empty;
        public string TargetDll { get; set; } = string.Empty;
        public string? TargetPdb { get; set; }
        public DateTime DeployedAt { get; set; }
    }

    /// <summary>
    /// Synchronizes DesignAddins.xml and dynamically deploys/links required Add-in binaries
    /// directly to the active E3D installation root, cleanly withdrawing them when disabled.
    /// ZERO HARDCODING: works for any third-party Add-in (e.g. TrueColor, etc.).
    /// </summary>
    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    internal static void SyncDesignAddins(string installDir, IReadOnlyList<PluginInfo> allPlugins)
    {
        if (string.IsNullOrEmpty(installDir) || !Directory.Exists(installDir)) return;
        string xmlPath = Path.Combine(installDir, "DesignAddins.xml");
        string trackingPath = Path.Combine(installDir, ManagedAddinsFile);

        try
        {
            var previouslyDeployed = new List<DeployedAddinRecord>();
            if (File.Exists(trackingPath))
            {
                try
                {
                    string json = File.ReadAllText(trackingPath);
                    previouslyDeployed = System.Text.Json.JsonSerializer.Deserialize<List<DeployedAddinRecord>>(json) ?? new();
                }
                catch { }
            }

            var enabledAddins = new List<(string AddinName, PluginAssembly Assembly)>();
            foreach (var p in allPlugins.Where(p => p.Enabled))
            {
                foreach (var asm in p.AddinAssemblies)
                {
                    enabledAddins.Add((asm.Name, asm));
                }
            }

            var enabledAddinNames = new HashSet<string>(enabledAddins.Select(a => a.AddinName), StringComparer.OrdinalIgnoreCase);

            // Clean up disabled addins
            var stillDeployed = new List<DeployedAddinRecord>();
            foreach (var rec in previouslyDeployed)
            {
                if (!enabledAddinNames.Contains(rec.AddinName))
                {
                    try
                    {
                        if (File.Exists(rec.TargetDll)) File.Delete(rec.TargetDll);
                        if (!string.IsNullOrEmpty(rec.TargetPdb) && File.Exists(rec.TargetPdb)) File.Delete(rec.TargetPdb);
                    }
                    catch (Exception ex)
                    {
                        App.Log($"Error withdrawing addin {rec.AddinName}: {ex.Message}");
                    }
                }
                else
                {
                    stillDeployed.Add(rec);
                }
            }

            // Deploy enabled addins
            foreach (var (addinName, asm) in enabledAddins)
            {
                string targetDll = Path.Combine(installDir, addinName + ".dll");
                string targetPdb = Path.Combine(installDir, addinName + ".pdb");
                bool needsDeploy = false;

                var tracked = stillDeployed.FirstOrDefault(d => d.AddinName.Equals(addinName, StringComparison.OrdinalIgnoreCase));
                if (!File.Exists(targetDll))
                {
                    needsDeploy = true;
                }
                else if (tracked != null && !SamePath(tracked.SourceDll, asm.FullPath))
                {
                    // deployed from another copy (e.g. src\obj\Release before the source rules): relink from the chosen
                    // one even when size and time happen to match, so the recorded source is always the allowed one
                    needsDeploy = true;
                    AddinLog($"Add-in {addinName}: relinking {targetDll} from {asm.FullPath} (was {tracked.SourceDll}).");
                    var oldVersion = AddinSourcePolicy.AssemblyVersion(targetDll);
                    var newVersion = AddinSourcePolicy.AssemblyVersion(asm.FullPath);
                    if ((oldVersion != null && newVersion != null && newVersion < oldVersion) ||
                        (oldVersion == newVersion && File.GetLastWriteTimeUtc(asm.FullPath) < File.GetLastWriteTimeUtc(targetDll).AddSeconds(-2)))
                    {
                        // the disallowed copy was the newer build: say so, the plug-in needs a release in bin\
                        AddinLog($"WARNING Add-in {addinName}: the replaced build ({oldVersion}, {File.GetLastWriteTime(targetDll):yyyy-MM-dd HH:mm}) is newer than " +
                                 $"the allowed copy ({newVersion}, {File.GetLastWriteTime(asm.FullPath):yyyy-MM-dd HH:mm}); publish the current build to the plug-in's bin\\ folder.");
                    }
                }
                else
                {
                    var srcFi = new FileInfo(asm.FullPath);
                    var tgtFi = new FileInfo(targetDll);
                    if (srcFi.Length != tgtFi.Length || Math.Abs((srcFi.LastWriteTimeUtc - tgtFi.LastWriteTimeUtc).TotalSeconds) > 2)
                    {
                        needsDeploy = true;
                    }
                }

                if (needsDeploy)
                {
                    try
                    {
                        if (File.Exists(targetDll)) File.Delete(targetDll);
                        bool linked = CreateHardLink(targetDll, asm.FullPath, IntPtr.Zero);
                        if (!linked)
                        {
                            File.Copy(asm.FullPath, targetDll, true);
                        }

                        if (!string.IsNullOrEmpty(asm.PdbPath) && File.Exists(asm.PdbPath))
                        {
                            if (File.Exists(targetPdb)) File.Delete(targetPdb);
                            bool pdbLinked = CreateHardLink(targetPdb, asm.PdbPath, IntPtr.Zero);
                            if (!pdbLinked)
                            {
                                File.Copy(asm.PdbPath, targetPdb, true);
                            }
                        }
                        else if (tracked?.TargetPdb != null && File.Exists(tracked.TargetPdb))
                        {
                            File.Delete(tracked.TargetPdb);   // symbols of the replaced build would not match the new DLL
                        }

                        stillDeployed.RemoveAll(d => d.AddinName.Equals(addinName, StringComparison.OrdinalIgnoreCase));
                        stillDeployed.Add(new DeployedAddinRecord
                        {
                            AddinName = addinName,
                            SourceDll = asm.FullPath,
                            TargetDll = targetDll,
                            TargetPdb = !string.IsNullOrEmpty(asm.PdbPath) && File.Exists(targetPdb) ? targetPdb : null,
                            DeployedAt = DateTime.UtcNow
                        });
                    }
                    catch (Exception ex)
                    {
                        App.Log($"Error deploying addin {addinName}: {ex.Message}");
                    }
                }
            }

            try
            {
                string newJson = System.Text.Json.JsonSerializer.Serialize(stillDeployed, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(trackingPath, newJson, new UTF8Encoding(false));
            }
            catch { }

            // Sync DesignAddins.xml
            if (File.Exists(xmlPath))
            {
                string text = File.ReadAllText(xmlPath, Encoding.UTF8);
                bool changed = false;

                foreach (var name in enabledAddinNames)
                {
                    if (!text.Contains($"<string>{name}</string>", StringComparison.OrdinalIgnoreCase))
                    {
                        int closeIdx = text.IndexOf("</ArrayOfString>", StringComparison.OrdinalIgnoreCase);
                        if (closeIdx >= 0)
                        {
                            text = text.Insert(closeIdx, $"  <string>{name}</string>\r\n");
                            changed = true;
                        }
                    }
                }

                foreach (var rec in previouslyDeployed)
                {
                    if (!enabledAddinNames.Contains(rec.AddinName))
                    {
                        if (text.Contains($"<string>{rec.AddinName}</string>", StringComparison.OrdinalIgnoreCase))
                        {
                            text = Regex.Replace(text, $@"\s*<string>{Regex.Escape(rec.AddinName)}<\/string>", string.Empty, RegexOptions.IgnoreCase);
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    string bak = xmlPath + ".sep.bak";
                    if (!File.Exists(bak)) File.Copy(xmlPath, bak);
                    File.WriteAllText(xmlPath, text, new UTF8Encoding(false));
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"SyncDesignAddins error: {ex.Message}");
        }
    }
}
