using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using SEP.App.Models;

namespace SEP.App.Services;

public sealed record PreparedModuleLaunch(ModuleRoute Route, ProjectEnvironmentPlan Environment,
    string Directory, string InitializerPath, string? NativeWorkingDirectory = null);

/// <summary>Binds product initialization to the current shared CUSTOM configuration and a stable session copy.</summary>
public static class ModuleInitialization
{
    private static readonly Regex InstalledDirectory = new(@"(?im)^[ \t]*set[ \t]+aveva_design_installed_dir[ \t]*=[ \t]*%0[\\/]*[ \t]*(?=\r?$)", RegexOptions.Compiled);

    public static string BindInitializer(string text, string productRoot)
    {
        string root = Path.GetFullPath(productRoot).TrimEnd('\\', '/') + "\\";
        if (root.IndexOfAny(ProjectEnvironment.DangerousBatChars) >= 0)
            throw new InvalidOperationException("The product directory contains unsupported initialization characters.");
        if (InstalledDirectory.Matches(text).Count != 1)
            throw new InvalidOperationException("The product initializer has an unsupported installation-directory binding.");
        // Native CALL binds %0 to the called file token, not the executable folder.
        // Inline the entry file and bind its product directory explicitly instead of nesting CALL launch.init.
        return InstalledDirectory.Replace(text, _ => "set aveva_design_installed_dir=" + root);
    }

    public static PreparedModuleLaunch Prepare(string sessionRoot, ModuleRoute route, ProjectEnvironmentPlan environment,
        CancellationToken cancellationToken = default, string? sharedCustomPath = null)
    {
        CheckFiles(route);
        string directory = Path.Combine(sessionRoot, Guid.NewGuid().ToString("N"));
        if (directory.IndexOfAny(ProjectEnvironment.DangerousBatChars) >= 0)
            throw new InvalidOperationException("The SEP launch-data path contains unsupported initialization characters.");
        string initializer = Path.Combine(directory, "launch.init");
        var original = SepPaths.ReadTextSmart(route.InitializerPath);
        string entry = BindInitializer(original.Text, route.Root);
        string working = WorkingDirectory(route, directory);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        try
        {
            var (custom, customEncoding) = sharedCustomPath != null && File.Exists(sharedCustomPath)
                ? SepPaths.ReadTextSmart(sharedCustomPath) : (string.Empty, SepPaths.Gbk);
            custom = ProjectEnvironment.RewriteResolvedBlock(custom, environment.Variables);
            string privateCustom = Path.Combine(directory, "custom_evars.bat");
            string privateEvars = Path.Combine(directory, "evars.init");
            var evars = SepPaths.ReadTextSmart(Path.Combine(route.Root, "evars.init"));
            var hook = new Regex(@"(?im)^[ \t]*(?:if[ \t]+exist[ \t]+""%projects_dir%custom_evars?\.bat""[ \t]+)?call[ \t]+""%projects_dir%custom_evars?\.bat""[ \t]*(?=\r?$)");
            if (hook.Matches(evars.Text).Count != 1)
                throw new InvalidOperationException("The product environment has an unsupported CUSTOM hook.");
            string customRoot = sharedCustomPath == null ? string.Empty
                : Path.GetFullPath(Path.GetDirectoryName(sharedCustomPath)!).TrimEnd('\\', '/') + "\\";
            if (customRoot.IndexOfAny(ProjectEnvironment.DangerousBatChars) >= 0)
                throw new InvalidOperationException("The CUSTOM directory contains unsupported initialization characters.");
            string boundEvars = hook.Replace(evars.Text, _ => (customRoot.Length == 0 ? "" : "set projects_dir=" + customRoot + "\r\n")
                + "call \"" + privateCustom + "\"");
            var productHook = new Regex(@"(?im)^[ \t]*(?:if[ \t]+exist[ \t]+""%aveva_design_installed_dir%evars\.init""[ \t]+)?call[ \t]+""%aveva_design_installed_dir%evars\.init""[ \t]*(?=\r?$)");
            if (productHook.Matches(entry).Count != 1)
                throw new InvalidOperationException("The product initializer has an unsupported environment hook.");
            entry = productHook.Replace(entry, _ => "call \"" + privateEvars + "\"");
            File.WriteAllText(privateEvars, boundEvars, evars.Encoding);
            File.WriteAllText(initializer, entry, original.Encoding);
            // SEP managed plugins target E3D 3.1 (Aveva.ApplicationFramework 4.0 / Core.Database 1.3);
            // strip them from non-E3D session copies (e.g. Administration 2.1) so each product loads
            // its own compatible add-ins from its installation directory while shared CUSTOM stays intact.
            string sessionCustom = string.Equals(route.Product.Id, "e3d", StringComparison.OrdinalIgnoreCase)
                ? custom
                : PluginService.BlockRe.Replace(custom, string.Empty);
            File.WriteAllText(privateCustom, sessionCustom, customEncoding);
            File.WriteAllText(Path.Combine(directory, "plan.json"), JsonSerializer.Serialize(new
            {
                Module = route.Module.Id, Product = route.Product.Id, environment.PrimaryCode,
                environment.SourceHashes, environment.SelectedScripts, ProjectCodes = environment.Sources.Select(source => source.Code ?? source.Name),
            }, new JsonSerializerOptions { WriteIndented = true }));
            cancellationToken.ThrowIfCancellationRequested();
            if (sharedCustomPath != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sharedCustomPath)!);
                string temporary = sharedCustomPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, custom, customEncoding);
                    if (File.Exists(sharedCustomPath)) File.Replace(temporary, sharedCustomPath, sharedCustomPath + ".sep-launch.bak");
                    else File.Move(temporary, sharedCustomPath);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return new(route, environment, directory, initializer, working);
        }
        catch { RemoveFailed(directory); throw; }
    }

    public static PreparedModuleLaunch PrepareModuleOnly(string sessionRoot, ModuleRoute route, CancellationToken cancellationToken = default)
    {
        CheckFiles(route);
        string directory = Path.Combine(sessionRoot, Guid.NewGuid().ToString("N"));
        if (directory.IndexOfAny(ProjectEnvironment.DangerousBatChars) >= 0)
            throw new InvalidOperationException("The SEP launch-data path contains unsupported initialization characters.");
        var original = SepPaths.ReadTextSmart(route.InitializerPath);
        string entry = BindInitializer(original.Text, route.Root);
        string working = WorkingDirectory(route, directory);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        string initializer = Path.Combine(directory, "launch.init");
        File.WriteAllText(initializer, entry, original.Encoding);
        var environment = new ProjectEnvironmentPlan("", Array.Empty<ProjectRecord>(), new Dictionary<string, string>(),
            new Dictionary<string, string>(), Array.Empty<string>(), Array.Empty<string>());
        File.WriteAllText(Path.Combine(directory, "plan.json"), JsonSerializer.Serialize(new { Mode = "module-only", Module = route.Module.Id, Product = route.Product.Id }));
        return new(route, environment, directory, initializer, working);
    }

    private static void CheckFiles(ModuleRoute route)
    {
        if (!File.Exists(route.ExecutablePath) || !File.Exists(route.InitializerPath) || !File.Exists(Path.Combine(route.Root, "evars.init")))
            throw new InvalidOperationException("The module executable or original initializer is missing. Review Module paths.");
    }

    private static string WorkingDirectory(ModuleRoute route, string fallback)
    {
        string text = SepPaths.ReadTextSmart(Path.Combine(route.Root, "evars.init")).Text;
        var match = Regex.Match(text, @"(?im)^\s*set\s+aveva_design_user=([^\r\n]+)");
        string path = match.Groups[1].Value.Trim().Trim('"');
        return Path.IsPathFullyQualified(path) && !path.Contains('%') && Directory.Exists(path) ? path : fallback;
    }

    public static void ValidateSignIn(ModuleRoute route, LaunchSignIn signIn)
    {
        if (!signIn.Automatic) return;
        if (string.IsNullOrWhiteSpace(signIn.User)) throw new ArgumentException("Enter a username for direct sign-in.");
        if (string.IsNullOrEmpty(signIn.Password)) throw new ArgumentException("Enter a password for direct sign-in.");
        if (new[] { signIn.User, signIn.Password, signIn.Mdb }.Any(value => value.Any(char.IsControl)))
            throw new ArgumentException("Sign-in values must not contain control characters.");
        if (route.Module.RequiresMdb && string.IsNullOrWhiteSpace(signIn.Mdb))
            throw new ArgumentException("Choose an MDB for direct sign-in to this module.");
        if (!string.IsNullOrWhiteSpace(signIn.Mdb) && !Regex.IsMatch(signIn.Mdb, @"^/?[A-Za-z0-9_./-]+$"))
            throw new ArgumentException("Enter an MDB name without spaces or command characters.");
    }

    public static ProcessStartInfo StartInfo(PreparedModuleLaunch plan, LaunchSignIn signIn, string workingDirectory)
    {
        ValidateSignIn(plan.Route, signIn);
        bool moduleOnly = string.IsNullOrEmpty(plan.Environment.PrimaryCode);
        var psi = new ProcessStartInfo(plan.Route.ExecutablePath)
        {
            UseShellExecute = moduleOnly, WorkingDirectory = workingDirectory, WindowStyle = ProcessWindowStyle.Normal,
        };
        // Match the installed AVEVA shortcut contract, with explicit graphical startup.
        psi.ArgumentList.Add("GRAPHICS");
        psi.ArgumentList.Add("NOCONSOLE");
        psi.ArgumentList.Add("PROD");
        psi.ArgumentList.Add(plan.Route.Product.ProductCode);
        psi.ArgumentList.Add("INIT");
        psi.ArgumentList.Add(plan.InitializerPath);
        if (!moduleOnly || plan.Route.Module.Number != 0)
        {
            psi.ArgumentList.Add("-module=" + plan.Route.Module.Number);
            psi.ArgumentList.Add("-modulename=" + plan.Route.Module.NativeName);
        }
        if (!string.IsNullOrEmpty(plan.Environment.PrimaryCode)) psi.ArgumentList.Add("-project=" + plan.Environment.PrimaryCode);
        if (signIn.Automatic)
        {
            psi.ArgumentList.Add("-username=" + signIn.User.Trim());
            psi.ArgumentList.Add("-password=" + signIn.Password);
            if (!string.IsNullOrWhiteSpace(signIn.Mdb)) psi.ArgumentList.Add("-mdb=/" + signIn.Mdb.TrimStart('/'));
        }
        // Module-only launch uses the same ShellExecute contract as the installed native shortcut.
        if (moduleOnly) return psi;
        // Remove inherited registrations, including when SEP was started from an E3D ribbon.
        var prefixes = psi.Environment.Keys.Where(key => Regex.IsMatch(key, @"^[A-Za-z0-9]{2,5}000$"))
            .Select(key => key[..^3]).ToArray();
        foreach (string key in psi.Environment.Keys.ToArray())
            if (prefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) psi.Environment.Remove(key);
        foreach (string key in new[] { "PMLLIB", "PMLUI", "PMLNET", "CAF_ADDINS_PATH", "PDMSLIB", "PDMSUI", "AVEVA_DESIGN_DFLTS", "MASKED_PROJECTS", "AVEVA_DESIGN_EXE", "AVEVA_DESIGN_INSTALLED_DIR" })
            psi.Environment.Remove(key);
        psi.Environment.Remove("projects_dir");
        return psi;
    }

    public static void RemoveFailed(string directory)
    {
        // Only delete our four known files. Successful snapshots remain available for native module switches.
        foreach (string name in new[] { "launch.init", "evars.init", "custom_evars.bat", "plan.json" })
            try { File.Delete(Path.Combine(directory, name)); } catch { }
        try { Directory.Delete(directory); } catch { }
    }
}

public sealed class ModuleLaunchService
{
    private readonly IProjectCatalog _catalog;
    private readonly ProjectEnvironmentService _environments;
    private readonly LaunchProfileStore _profiles;
    private readonly SepDataStore _store;
    private readonly SessionService _sessions;
    public ModuleLaunchService(IProjectCatalog catalog, ProjectEnvironmentService environments, LaunchProfileStore profiles,
        SepDataStore store, SessionService sessions)
    { _catalog = catalog; _environments = environments; _profiles = profiles; _store = store; _sessions = sessions; }

    public async Task<(bool Success, string Message)> LaunchAsync(ProjectItem project, ModuleRoute route, LaunchSignIn signIn, bool remember,
        IReadOnlyList<ProjectItem>? projectSet = null, CancellationToken cancellationToken = default)
    {
        PreparedModuleLaunch? plan = null;
        try
        {
            ModuleInitialization.ValidateSignIn(route, signIn);
            var timer = Stopwatch.StartNew();
            App.Log($"Module request: module={route.Module.Id} project={project.Code ?? project.Name}");
            var environment = await _environments.ResolveAsync(project, projectSet, cancellationToken);
            App.Log($"Module environment ready: module={route.Module.Id} elapsed_ms={timer.ElapsedMilliseconds}");
            plan = await PrepareBounded(token => ModuleInitialization.Prepare(Path.Combine(_store.DataDir, "launch_sessions"), route, environment,
                cancellationToken: token, sharedCustomPath: ProjectEnvironment.CustomPath(_catalog.LocalProjectsDir)), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string working = plan.NativeWorkingDirectory ?? plan.Directory;
            Directory.CreateDirectory(working);
            using var process = Process.Start(ModuleInitialization.StartInfo(plan, signIn, working));
            if (process == null) throw new InvalidOperationException("Windows did not return a process for this launch.");
            int pid = process.Id;
            App.Log($"Module launch: product={route.Product.Id} module={route.Module.Id} project={environment.PrimaryCode} pid={pid}; credentials omitted");
            if (await EndedDuringStartup(process))
                return (false, $"{route.Module.Label} exited during startup (code {process.ExitCode}). Try Open without project under Sign-in and options.");
            string message = $"Started {route.Display} for {environment.PrimaryCode} (PID {pid}).";
            // A settings failure after Start must not invite a duplicate launch.
            try
            {
                _profiles.Save(project.BatPath, route.Module.Id, signIn, remember);
                _catalog.SetLastLaunched(project, "single");
                _sessions.Register(projectSet ?? new[] { project });
            }
            catch { message += " The process started, but SEP could not save its launch preferences."; }
            return (true, message);
        }
        catch (Exception ex)
        {
            if (plan != null) ModuleInitialization.RemoveFailed(plan.Directory);
            // Never log exception text together with ProcessStartInfo or sign-in values.
            string message = ex is OperationCanceledException ? "Launch cancelled before starting the module."
                : ex is TimeoutException ? "Project scripts did not respond in time. Open the module without a project or refresh its variables." : ex.Message;
            if (!string.IsNullOrEmpty(signIn.Password)) message = message.Replace(signIn.Password, "[redacted]", StringComparison.Ordinal);
            return (false, message);
        }
    }

    public async Task<(bool Success, string Message)> OpenModuleAsync(ModuleRoute route, CancellationToken cancellationToken = default)
    {
        try
        {
            var plan = await PrepareBounded(token => ModuleInitialization.PrepareModuleOnly(Path.Combine(_store.DataDir, "launch_sessions"), route, token), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string working = plan.NativeWorkingDirectory ?? plan.Directory;
            Directory.CreateDirectory(working);
            using var process = Process.Start(ModuleInitialization.StartInfo(plan, new LaunchSignIn(), working));
            if (process == null) return (false, "Windows did not return a module process.");
            App.Log($"Module-only launch: module={route.Module.Id} pid={process.Id}; product entry bound to installation folder; no project or credentials supplied");
            if (await EndedDuringStartup(process)) return (false, $"{route.Module.Label} exited during startup (code {process.ExitCode}). Check the native message or license status.");
            return (true, $"Opened {route.Display} (PID {process.Id}).");
        }
        catch (OperationCanceledException) { return (false, "Module launch cancelled."); }
        catch (TimeoutException) { return (false, "The module installation path did not respond within four seconds."); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static async Task<bool> EndedDuringStartup(Process process)
    {
        for (int step = 0; step < 8; step++)
        {
            if (process.HasExited)
            {
                App.Log($"Native module exited during startup: pid={process.Id} exit_code={process.ExitCode}");
                return true;
            }
            await Task.Delay(250);
        }
        return process.HasExited;
    }

    private static async Task<PreparedModuleLaunch> PrepareBounded(Func<CancellationToken, PreparedModuleLaunch> prepare, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try { return await Task.Run(() => prepare(budget.Token), budget.Token).WaitAsync(budget.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("The module installation path did not respond within four seconds."); }
    }
}
