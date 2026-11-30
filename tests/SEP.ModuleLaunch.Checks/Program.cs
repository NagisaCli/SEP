using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SEP.App.Models;
using SEP.App.Services;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
int checks = 0;
if (args.Contains("--native-fixture"))
{
    string root = Path.GetFullPath("dist/validation/native-init-3.2.2/Product with spaces");
    string fixedFile = Path.GetFullPath("dist/validation/native-init-3.2.2/fixed.init");
    File.WriteAllText(fixedFile, ModuleInitialization.BindInitializer(File.ReadAllText(Path.Combine(root, "launch.init")), root));
    Console.WriteLine(fixedFile);
    return;
}
if (args.Contains("--smoke-monitor"))
{
    var actualStore = new SepDataStore();
    using var actualCatalog = new ProjectCatalog(actualStore);
    using var actualSessions = new SessionService(actualCatalog);
    var nativeModules = new ModuleCatalog(actualCatalog, actualStore);
    var nativeService = new ModuleLaunchService(actualCatalog, new ProjectEnvironmentService(actualCatalog),
        new LaunchProfileStore(actualStore), actualStore, actualSessions);
    var result = await nativeService.OpenModuleAsync(nativeModules.Route("monitor"));
    if (!result.Success) throw new InvalidOperationException(result.Message);
    int pid = int.Parse(System.Text.RegularExpressions.Regex.Match(result.Message, @"PID (\d+)").Groups[1].Value);
    using var process = System.Diagnostics.Process.GetProcessById(pid);
    await Task.Delay(8000);
    process.Refresh();
    bool ready = !process.HasExited && process.Responding;
    var observation = new { Mode = "module-only", ProcessId = pid, Alive = !process.HasExited,
        HasWindow = !process.HasExited && process.MainWindowHandle != IntPtr.Zero, Responding = !process.HasExited && process.Responding,
        Title = !process.HasExited ? process.MainWindowTitle : "", NoProjectOrCredentialsSupplied = true,
        OriginalInitializer = nativeModules.Route("monitor").InitializerPath,
        NeedsDesktopWindowVerification = process.MainWindowHandle == IntPtr.Zero };
    File.WriteAllText("dist/validation/native-monitor-smoke-3.2.1.json", JsonSerializer.Serialize(observation, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(observation));
    if (!ready) throw new InvalidOperationException("Monitor exited or stopped responding; native startup is not accepted.");
    return;
}
if (args.Contains("--installed"))
{
    using var actual = new ProjectCatalog(new SepDataStore());
    var installed = new ModuleCatalog(actual, new SepDataStore());
    var project = actual.Projects.Single(item => item.Code == "DPH" && item.IsUnc);
    var environment = await new ProjectEnvironmentService(actual).ResolveAsync(project);
    if (!environment.Sources.Select(source => source.Code).ToHashSet().SetEquals(new[] { "DPH", "BZT", "ACP", "MFL" }))
        throw new InvalidOperationException("Unexpected DPH reference set.");
    var sourceFiles = installed.Routes().SelectMany(route => new[] { route.InitializerPath, Path.Combine(route.Root, "evars.init") }).Distinct().ToArray();
    var original = sourceFiles.ToDictionary(path => path, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    var evidence = new List<object>();
    foreach (var route in installed.Routes())
    {
        if (!route.IsAvailable) throw new InvalidOperationException("Installed route unavailable: " + route.Module.Id);
        var prepared = ModuleInitialization.Prepare(Path.GetFullPath("dist/validation/installed-module-launch"), route, environment);
        evidence.Add(new { Module = route.Module.Id, Product = route.Product.Id, route.ExecutablePath, prepared.InitializerPath, environment.SourceHashes });
        checks += 2;
    }
    if (!original.All(pair => pair.Value == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pair.Key)))))
        throw new InvalidOperationException("An installed initializer changed during validation.");
    checks += 2;
    File.WriteAllText("dist/validation/module-launch-installed.json", JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"PASS: {checks} installed-route and DPH environment checks; no native module process started.");
    return;
}
string fixture = Path.GetFullPath("dist/validation/module-launch-checks");
Directory.CreateDirectory(fixture);
string run = Path.Combine(fixture, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(run);
void True(bool value, string message) { checks++; if (!value) throw new InvalidOperationException(message); }
void Throws(Action action, string message) { bool failed = false; try { action(); } catch { failed = true; } True(failed, message); }
string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
var roots = ModuleCatalog.Products.ToDictionary(product => product.Id, product => Path.Combine(run, product.Id));
foreach (var product in ModuleCatalog.Products)
{
    Directory.CreateDirectory(roots[product.Id]);
    File.WriteAllText(Path.Combine(roots[product.Id], product.Initializer), "set AVEVA_PRODUCT=" + product.ProductCode
        + "\r\nset aveva_design_installed_dir=%0\\\r\ncall \"%aveva_design_installed_dir%evars.init\"\r\n");
    File.WriteAllText(Path.Combine(roots[product.Id], "evars.init"), "set PMLUI=%aveva_design_installed_dir%PMLUI\\\r\nset projects_dir=C:\\OLD\\\r\nif exist \"%projects_dir%custom_evars.bat\" call \"%projects_dir%custom_evars.bat\"\r\n");
    File.WriteAllText(Path.Combine(roots[product.Id], "evars.bat"), "set projects_dir=C:\\OLD\\\r\n");
}
foreach (var module in ModuleCatalog.Modules) File.WriteAllText(Path.Combine(roots[module.ProductId], module.Executable), "fixture, never executed");
var before = Directory.EnumerateFiles(run, "*.init", SearchOption.AllDirectories).ToDictionary(path => path, Hash);
var store = new SepDataStore(run);
var data = new SepData();
string library = Path.Combine(run, "projects");
Directory.CreateDirectory(library);
data.Libraries.Add(new() { Id = "fixture", Path = library, Type = "collection", Name = "Fixture" });
ProjectRecord Add(string code)
{
    string directory = Path.Combine(library, code);
    string database = Path.Combine(directory, code + "000");
    Directory.CreateDirectory(database);
    File.WriteAllText(Path.Combine(database, code.ToLowerInvariant() + "sys"), "fixture");
    string script = Path.Combine(directory, "evars" + code + ".bat");
    File.WriteAllText(script, $"set {code}000=%projects_dir%{code}\\{code}000\\\r\nset {code}DFLTS=%~dp0defaults\\\r\nset PMLUI=C:\\WRONG_PRODUCT\\\r\n");
    var result = new ProjectRecord { Id = code, Name = code, Code = code, BatPath = script, LibPath = library };
    data.AllProjectsCache.Add(result);
    return result;
}
var primary = Add("DPH"); var provider = Add("MFL");
data.ProjectMeta[primary.Id] = new() { References = new() { new() { Code = "MFL", BatPath = provider.BatPath } } };
store.SaveData(data);
store.SavePaths(new() { InstallDir = roots["e3d"], EvarsBat = Path.Combine(roots["e3d"], "evars.bat"), EvarsInit = Path.Combine(roots["e3d"], "evars.init"), ProjectsDir = library });
using var catalog = new ProjectCatalog(store);
var item = catalog.Projects.Single(project => project.Code == "DPH");
var modules = new ModuleCatalog(catalog, store);
modules.SaveRoots(roots);
True(ModuleCatalog.Products.Count == 4 && ModuleCatalog.Modules.Count == 18, "four products and 18 module routes");
True(!ModuleCatalog.Modules.Any(module => module.Id.Contains("pdms")), "PDMS excluded");
True(modules.Routes().All(route => route.IsAvailable), "all fixture routes detected");
Throws(() => modules.Route("pdms"), "unknown route rejected");
Throws(() => modules.SaveRoots(new Dictionary<string, string> { ["pdms"] = run }), "PDMS product override rejected");
var environments = new ProjectEnvironmentService(catalog);
var plan = environments.Resolve(item);
True(plan.Sources.Select(source => source.Code).SequenceEqual(new[] { "MFL", "DPH" }), "references before primary");
True(plan.Variables.Count == 4 && plan.Variables["DPH000"].Contains("DPH000"), "project registrations resolved");
True(plan.ProductOwnedVariables.Contains("PMLUI") && !plan.Variables.ContainsKey("PMLUI"), "product runtime not copied from project script");
True(plan.SourceHashes.Count == 2, "exact source hashes captured");
var providerItem = catalog.Projects.Single(project => project.Code == "MFL");
var groupPlan = environments.Resolve(providerItem, projectSet: new[] { item, providerItem });
True(groupPlan.PrimaryCode == "MFL" && groupPlan.Sources.Last().BatPath == providerItem.BatPath, "project set keeps the chosen primary last");
True(groupPlan.SelectedScripts.Count == 2 && groupPlan.Variables.Count == 4, "project set unifies registrations and deduplicates references");
True(groupPlan.Summary.Contains("Project set:") && groupPlan.Summary.Contains("Libraries: None"), "project-set preview distinguishes selected projects from libraries");
const string syntheticPassword = "Synthetic secret with spaces & quotes \" (not a credential)";
var signIn = new LaunchSignIn { User = "SYNTHETIC", Password = syntheticPassword, Mdb = "ALL", Automatic = true };
True(!signIn.ToString().Contains(syntheticPassword), "sign-in ToString is redacted");
var nativeCases = new List<object>();
string sharedCustom = Path.Combine(library, "custom_evars.bat");
string userCustom = "rem User settings\r\nset KEEP_THIS=yes\r\nset CUSTOM_ROOT=%projects_dir%\r\n" + PluginService.BlockStart
    + "\r\nset PMLNET=C:\\Plugins;%PMLNET%\r\n" + PluginService.BlockEnd + "\r\n";
File.WriteAllText(sharedCustom, userCustom + ProjectEnvironment.BuildManagedBlock(new[] { ("C:\\OLD\\evarsOLD.bat", (string?)"C:\\OLD") }));
foreach (var route in modules.Routes())
{
    var prepared = ModuleInitialization.Prepare(Path.Combine(run, "sessions"), route, plan, sharedCustomPath: sharedCustom);
    var psi = ModuleInitialization.StartInfo(prepared, signIn, run);
    True(!psi.UseShellExecute && psi.FileName == route.ExecutablePath, route.Module.Id + " exact executable without shell");
    True(psi.ArgumentList.Contains("PROD") && psi.ArgumentList.Contains(route.Product.ProductCode) && psi.ArgumentList.Contains("-module=" + route.Module.Number)
        && psi.ArgumentList.Contains("GRAPHICS"), route.Module.Id + " standard graphical routing");
    True(psi.ArgumentList.Contains("-username=SYNTHETIC") && psi.ArgumentList.Contains("-mdb=/ALL"), route.Module.Id + " direct sign-in fields");
    string custom = File.ReadAllText(Path.Combine(prepared.Directory, "custom_evars.bat"), SepPaths.Gbk);
    string sharedSnapshot = File.ReadAllText(sharedCustom);
    True(custom.Contains("set DPH000=") && custom.Contains("set MFL000="), route.Module.Id + " shared project environment");
    True(sharedSnapshot.StartsWith(userCustom) && !sharedSnapshot.Contains("evarsOLD.bat"),
        route.Module.Id + " shared CUSTOM preserves user and E3D plugin settings");
    if (string.Equals(route.Product.Id, "e3d", StringComparison.OrdinalIgnoreCase))
    {
        True(custom == sharedSnapshot && custom.StartsWith(userCustom) && !custom.Contains("evarsOLD.bat"),
            route.Module.Id + " E3D session CUSTOM matches shared snapshot and preserves user and plugin settings");
    }
    else
    {
        True(custom.Contains("set KEEP_THIS=yes") && !custom.Contains(PluginService.BlockStart) && !custom.Contains("C:\\Plugins") && !custom.Contains("evarsOLD.bat"),
            route.Module.Id + " non-E3D session CUSTOM preserves user settings and strips E3D-only managed plugins");
    }
    string boundEvars = File.ReadAllText(Path.Combine(prepared.Directory, "evars.init"));
    True(boundEvars.Contains("call \"" + Path.Combine(prepared.Directory, "custom_evars.bat") + "\"")
        && !boundEvars.Contains("call \"%projects_dir%custom_evars.bat\""), route.Module.Id + " native hook reads the matching CUSTOM snapshot");
    True(!custom.Contains("PMLLIB", StringComparison.OrdinalIgnoreCase), route.Module.Id + " startup leaves plugin setup to the original product");
    True(Directory.EnumerateFiles(prepared.Directory).All(path => !File.ReadAllText(path).Contains(syntheticPassword)), route.Module.Id + " no password in launch files");
    string entry = File.ReadAllText(prepared.InitializerPath);
    True(entry.Contains("set aveva_design_installed_dir=" + route.Root + "\\")
        && !entry.Contains("%0") && !entry.Contains(route.InitializerPath)
        && entry.Contains("call \"" + Path.Combine(prepared.Directory, "evars.init") + "\""),
        route.Module.Id + " entry binds product folder and environment snapshot without nested CALL launch.init");
    var native = ModuleInitialization.StartInfo(prepared, new LaunchSignIn(), run);
    True(!native.ArgumentList.Any(argument => argument.StartsWith("-username=") || argument.StartsWith("-password=")), route.Module.Id + " native login fallback has no credentials");
    nativeCases.Add(new { ModuleId = route.Module.Id, ProductId = route.Product.Id, Arguments = psi.ArgumentList.ToArray() });
}
True(before.All(pair => Hash(pair.Key) == pair.Value), "installed initializers remain byte-for-byte unchanged");
var first = ModuleInitialization.Prepare(Path.Combine(run, "sessions"), modules.Route("design"), plan);
var second = ModuleInitialization.Prepare(Path.Combine(run, "sessions"), modules.Route("draw"), plan);
True(first.Directory != second.Directory, "concurrent launch snapshots are independent");
var seaPlan = new ProjectEnvironmentPlan("SEA", Array.Empty<ProjectRecord>(),
    new Dictionary<string, string> { ["SEA000"] = "C:\\SEA\\sea000\\" }, new Dictionary<string, string>(), Array.Empty<string>(), Array.Empty<string>());
var seaLaunch = ModuleInitialization.Prepare(Path.Combine(run, "sessions"), modules.Route("design"), seaPlan, sharedCustomPath: sharedCustom);
True(!File.ReadAllText(sharedCustom).Contains("DPH000") && !File.ReadAllText(sharedCustom).Contains("MFL000")
    && File.ReadAllText(sharedCustom).Contains("SEA000") && File.Exists(sharedCustom + ".sep-launch.bak"), "switch to SEA replaces DPH and references with backup");
True(File.ReadAllText(Path.Combine(first.Directory, "custom_evars.bat")).Contains("DPH000"), "later selection preserves earlier module-switch snapshot");
string cmdWrapper = Path.Combine(run, "verify-custom.bat");
// cmd.exe opens .init files through their association; execute equivalent .bat copies instead.
string cmdEntry = Path.Combine(seaLaunch.Directory, "launch-check.bat");
string cmdEvars = Path.Combine(seaLaunch.Directory, "evars-check.bat");
File.Copy(Path.Combine(seaLaunch.Directory, "evars.init"), cmdEvars);
File.WriteAllText(cmdEntry, File.ReadAllText(seaLaunch.InitializerPath).Replace(Path.Combine(seaLaunch.Directory, "evars.init"), cmdEvars));
File.WriteAllText(cmdWrapper, "@echo off\r\nset DPH000=\r\nset MFL000=\r\ncall \"" + cmdEntry
    + "\"\r\necho RESULT_SEA=[%SEA000%]\r\necho RESULT_DPH=[%DPH000%]\r\necho RESULT_MFL=[%MFL000%]\r\necho RESULT_KEEP=[%KEEP_THIS%]\r\necho RESULT_ROOT=[%CUSTOM_ROOT%]\r\n");
var cmdStart = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true };
cmdStart.ArgumentList.Add("/d"); cmdStart.ArgumentList.Add("/c"); cmdStart.ArgumentList.Add(cmdWrapper);
using (var cmd = System.Diagnostics.Process.Start(cmdStart)!)
{
    string output = await cmd.StandardOutput.ReadToEndAsync(); await cmd.WaitForExitAsync();
    True(cmd.ExitCode == 0 && output.Contains("RESULT_SEA=[C:\\SEA\\sea000\\]") && output.Contains("RESULT_DPH=[]")
        && output.Contains("RESULT_MFL=[]") && output.Contains("RESULT_KEEP=[yes]") && output.Contains("RESULT_ROOT=[" + library + "\\]"),
        "actual initializer chain loads SEA without stale DPH and preserves CUSTOM settings and relative root");
}
var moduleOnly = ModuleInitialization.PrepareModuleOnly(Path.Combine(run, "sessions"), modules.Route("monitor"));
var moduleOnlyStart = ModuleInitialization.StartInfo(moduleOnly, new(), run);
True(moduleOnly.InitializerPath != modules.Route("monitor").InitializerPath && moduleOnly.Environment.Sources.Count == 0
    && !File.ReadAllText(moduleOnly.InitializerPath).Contains("%0"),
    "module-only binds the original entry to its product folder without project resolution");
True(!moduleOnlyStart.ArgumentList.Any(argument => argument.StartsWith("-project=") || argument.StartsWith("-username=") || argument.StartsWith("-password=")), "module-only does not attach a project or account");
True(moduleOnlyStart.UseShellExecute && !moduleOnlyStart.ArgumentList.Any(argument => argument.StartsWith("-module=")),
    "standalone Monitor matches the installed native shell shortcut contract");
string temporaryScript = primary.BatPath + ".cache-check";
File.Move(primary.BatPath, temporaryScript);
try
{
    var cached = await environments.ResolveAsync(item);
    True(cached.SourceHashes[primary.BatPath] == plan.SourceHashes[primary.BatPath], "cached launch avoids rereading selected network scripts");
    bool refreshFailed = false;
    try { await environments.ResolveAsync(item, refresh: true); } catch (FileNotFoundException) { refreshFailed = true; }
    True(refreshFailed, "explicit refresh rereads the selected source");
}
finally { File.Move(temporaryScript, primary.BatPath); }
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel(); bool stopped = false;
    try { await environments.ResolveAsync(item, cancellationToken: cancelled.Token); } catch (OperationCanceledException) { stopped = true; }
    True(stopped, "launch preparation can be cancelled");
}
string? inherited = Environment.GetEnvironmentVariable("OLD000");
try
{
    Environment.SetEnvironmentVariable("OLD000", "old-project");
    Environment.SetEnvironmentVariable("OLDDFlTS", "old-defaults");
    var psi = ModuleInitialization.StartInfo(first, signIn, run);
    True(!psi.Environment.ContainsKey("OLD000") && !psi.Environment.ContainsKey("OLDDFlTS"), "inherited registrations removed from child only");
    True(Environment.GetEnvironmentVariable("OLD000") == "old-project", "parent environment unchanged");
}
finally { Environment.SetEnvironmentVariable("OLD000", inherited); Environment.SetEnvironmentVariable("OLDDFlTS", null); }
Throws(() => ModuleInitialization.ValidateSignIn(modules.Route("draw"), new() { User = "U", Password = "P", Automatic = true }), "data module requires MDB for direct sign-in");
ModuleInitialization.ValidateSignIn(modules.Route("admin"), new() { User = "U", Password = "P", Automatic = true });
True(true, "ADMIN can sign in without MDB");
Throws(() => ModuleInitialization.ValidateSignIn(modules.Route("design"), new() { User = "U", Password = "P\n", Mdb = "ALL", Automatic = true }), "control characters rejected");
var profiles = new LaunchProfileStore(store);
profiles.Save(primary.BatPath, "design", signIn, true);
True(!File.ReadAllText(Path.Combine(run, "sep_launch_profiles.json")).Contains(syntheticPassword), "saved password is encrypted");
True(new LaunchProfileStore(store).Get(primary.BatPath, "design")?.Password == syntheticPassword, "DPAPI round-trip");
True(profiles.Get(provider.BatPath, "design") == null && profiles.Get(primary.BatPath, "admin") == null, "credential source/module isolation");
True(profiles.PreferredModule(primary.BatPath) == "design", "per-project default module");
True(profiles.Get(Path.Combine(run, "another-source", "evarsDPH.bat"), "design") == null, "same-code different-source credentials remain separate");
profiles.Save(primary.BatPath, "design", signIn, false);
True(!profiles.HasSignIn(primary.BatPath, "design"), "unchecked remember removes saved sign-in");
profiles.Save(primary.BatPath, "draw", signIn, true); profiles.Forget(primary.BatPath, "draw");
True(profiles.Get(primary.BatPath, "draw") == null, "explicit forget");
profiles.Save(primary.BatPath, "admin", signIn, true);
var adminCredentials = new AdminCredentialStore(store);
adminCredentials.Set("DPH", "LEGACY", "Synthetic legacy password");
var adminBridge = new E3dAdminBridge(adminCredentials, catalog, environments, modules, profiles);
var contextMethod = typeof(E3dAdminBridge).GetMethod("Context", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
var adminContext = (E3dAdmin.Models.AdminContext)contextMethod.Invoke(adminBridge, new object?[] { item, null, true })!;
True(adminContext.AdminUser == signIn.User && adminContext.AdminPassword == signIn.Password, "ADMIN batch uses the exact-source saved ADMIN sign-in");
True(adminContext.AdminDirectory == roots["admin"] && plan.Variables.All(pair => adminContext.Environment.GetValueOrDefault(pair.Key) == pair.Value), "ADMIN batch shares product root and complete project environment");
var overrideContext = (E3dAdmin.Models.AdminContext)contextMethod.Invoke(adminBridge, new object?[] { item, new AdminCredential("OVERRIDE", "Synthetic override"), true })!;
True(overrideContext.AdminUser == "OVERRIDE", "explicit ADMIN verification credential wins over saved profiles");
profiles.Forget(primary.BatPath, "admin");
using (var sessions = new SessionService(catalog))
{
    var service = new ModuleLaunchService(catalog, environments, profiles, store, sessions);
    var failed = await service.LaunchAsync(item, modules.Route("design"), signIn, true);
    True(!failed.Success && !failed.Message.Contains(syntheticPassword), "failed process creation does not expose sign-in");
    True(!profiles.HasSignIn(primary.BatPath, "design"), "failed process creation does not save credentials");
    string fixtureExecutable = Directory.EnumerateFiles(Path.GetFullPath("tests/SEP.StartupExit.Fixture/bin"), "SEP.StartupExit.Fixture.exe", SearchOption.AllDirectories)
        .OrderByDescending(File.GetLastWriteTimeUtc).First();
    var exitRoute = modules.Route("admin") with { Module = new("exit-fixture", "admin", "Startup exit fixture", fixtureExecutable, 1, "Admin", false) };
    var ended = await service.LaunchAsync(item, exitRoute, signIn, false);
    True(!ended.Success && ended.Message.Contains("17"), "an early native exit is reported as startup failure rather than success");
}
File.Delete(Path.Combine(library, "MFL", "MFL000", "mflsys"));
Throws(() => environments.Resolve(item), "missing referenced database fails preflight");
True((await environments.ResolveAsync(item)).Variables.ContainsKey("MFL000"), "quick launch leaves database connection checks to the native module");
True(before.All(pair => Hash(pair.Key) == pair.Value), "failed preflight preserves installed configuration");
File.WriteAllText(Path.Combine(run, "native-parser-cases.json"), JsonSerializer.Serialize(nativeCases));
if (args.Contains("--render"))
{
    DialogRendering.Run(catalog, modules, profiles, environments, run);
    True(File.Exists(Path.Combine(run, "launch-dialog.png")) && File.Exists(Path.Combine(run, "module-paths.png")), "launch and module-path dialogs render");
}
Console.WriteLine($"PASS: {checks} module-launch checks; no AVEVA module process started.");
Console.WriteLine("Fixture: " + run);
