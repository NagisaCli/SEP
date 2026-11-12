using System.Text.Json;
using System.IO;
using E3dAdmin.Models;
using E3dAdmin.Services;
using SEP.App.Models;
using SEP.App.Services;

int checks = 0;
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
if (args.Contains("--validate-launch"))
{
    string fixture = Path.GetFullPath(args.FirstOrDefault(argument => argument.StartsWith("--fixture="))?["--fixture=".Length..]
        ?? "SEP.App/bin/Release/net10.0-windows");
    using var catalog = new ProjectCatalog(new SepDataStore(fixture));
    string permitted = Path.GetFullPath("dist/validation") + Path.DirectorySeparatorChar;
    if (!Path.GetFullPath(catalog.LocalProjectsDir).StartsWith(permitted, StringComparison.OrdinalIgnoreCase)
        || !Path.GetFullPath(catalog.Paths.InstallDir!).StartsWith(permitted, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Launch validation requires isolated configuration paths.");
    using var sessions = new SessionService(catalog);
    var launcher = new E3dLauncherService(catalog, sessions);
    foreach (var (code, expected) in new[] { ("DPH", "BZT,ACP,MFL,DPH"), ("SEA", "BAS,SEA") })
    {
        var project = catalog.Projects.Single(p => p.Code == code && p.IsUnc);
        var result = await launcher.SwitchAsync(project);
        True(result.Success, "prepare " + code + ": " + result.Message);
        string custom = Path.Combine(catalog.LocalProjectsDir, "custom_evars.bat");
        string content = File.ReadAllText(custom);
        var calls = System.Text.RegularExpressions.Regex.Matches(content, "(?im)^if exist \"[^\"]+\" call \"([^\"]+)\"")
            .Select(m => catalog.Projects.Single(p => p.BatPath.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).Code);
        Equal(string.Join(",", expected.Split(',').OrderBy(value => value)), string.Join(",", calls.OrderBy(value => value)), "actual managed launch list for " + code);
        Equal(code, calls.Last(), "primary project follows its dependencies");
        File.WriteAllText("dist/validation/" + code.ToLowerInvariant() + "-launch-output.bat", content);
        Console.WriteLine("LAUNCH " + code + ": " + string.Join(",", calls));
    }
    var dphProject = catalog.Projects.Single(p => p.Code == "DPH" && p.IsUnc);
    var previousReferences = catalog.Data.ProjectMeta[dphProject.Id].References;
    string currentCustom = Path.Combine(catalog.LocalProjectsDir, "custom_evars.bat");
    byte[] before = File.ReadAllBytes(currentCustom);
    try
    {
        catalog.Data.ProjectMeta[dphProject.Id].References = new() { new() { Code = "UNRESOLVED" } };
        var failure = await launcher.SwitchAsync(dphProject);
        True(!failure.Success && failure.Message.Contains("Unresolved library"), "unresolved reference rejected before launch");
        True(before.SequenceEqual(File.ReadAllBytes(currentCustom)), "failed preflight preserves existing environment");
    }
    finally { catalog.Data.ProjectMeta[dphProject.Id].References = previousReferences; }
    Console.WriteLine($"PASS: {checks} isolated launch integration checks; no E3D process started.");
    return;
}
if (args.Contains("--native-scan"))
{
    using var catalog = new ProjectCatalog(new SepDataStore());
    var bridge = new E3dAdminBridge(new AdminCredentialStore(new SepDataStore()), catalog);
    var results = new List<object>();
    foreach (string code in args.Skip(1))
    {
        var project = catalog.Projects.Single(p => p.Code == code && p.IsUnc);
        try
        {
            var databases = await bridge.GetProjectDatabasesAsync(project);
            var owner = catalog.Data.AllProjectsCache.Single(p => p.Id == project.Id);
            var nativeScan = ProjectDependencyDiscovery.BuildResult(owner, databases, catalog.Data.AllProjectsCache);
            results.Add(new { project.Id, project.Code, project.BatPath, Scan = nativeScan, Databases = databases });
            Console.WriteLine($"NATIVE {code}: {databases.Count} databases; role={nativeScan.DetectedRole}; references={string.Join(",", nativeScan.References.Select(r => r.Code))}");
        }
        catch (Exception ex)
        {
            results.Add(new { project.Id, project.Code, Error = ex.Message });
            Console.WriteLine($"NATIVE {code}: {ex.Message}");
        }
    }
    string output = Path.GetFullPath("dist/validation/project-reference-scan.json");
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllText(output, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    return;
}

var data = new SepData();
ProjectRecord Add(string code, string root, string? name = null)
{
    string bat = root + "\\" + (name ?? code) + "\\evars" + (name ?? code) + ".bat";
    var project = new ProjectRecord { Id = Guid.NewGuid().ToString("N"), Name = name ?? code, Code = code, BatPath = bat, LibPath = root };
    data.AllProjectsCache.Add(project);
    return project;
}
void Link(ProjectRecord owner, params ProjectRecord[] references) => data.ProjectMeta[owner.Id] = new()
{
    References = references.Select(p => new ProjectReferenceRecord { Code = p.Code!, BatPath = p.BatPath }).ToList()
};
var dph = Add("DPH", @"\\server\share");
var sea = Add("SEA", @"\\server\share");
var mfl = Add("MFL", @"\\server\share");
var bzt = Add("BZT", @"\\server\share");
var acp = Add("ACP", @"\\server\share", "AvevaCatalogue");
var localMfl = Add("MFL", @"C:\LocalLibrary");
Link(dph, mfl, bzt); Link(bzt, acp); Link(sea, mfl);
var one = ProjectDependencyResolver.Resolve(data, new[] { dph.BatPath });
Equal("MFL,ACP,BZT,DPH", string.Join(",", one.Select(p => p.Code)), "transitive dependency order");
var group = ProjectDependencyResolver.Resolve(data, new[] { dph.BatPath, sea.BatPath });
Equal(5, group.Count, "group union");
Equal(1, group.Count(p => p.Code == "MFL"), "shared reference loads once");
Equal(mfl, ProjectDependencyResolver.MatchSource(dph, "MFL", data.AllProjectsCache), "same collection source preference");
Link(acp, dph);
Equal(4, ProjectDependencyResolver.Resolve(data, new[] { dph.BatPath }).Count, "circular references terminate");
data.ProjectMeta.Remove(acp.Id);
Throws(() => ProjectDependencyResolver.Resolve(data, new[] { dph.BatPath, localMfl.BatPath }), "Conflicting sources", "same code different source conflict");
data.ProjectMeta[sea.Id].References = new() { new() { Code = "MISSING" } };
Throws(() => ProjectDependencyResolver.Resolve(data, new[] { sea.BatPath }), "Unresolved library", "unresolved reference blocks launch");
data.ProjectMeta[sea.Id].References[0].BatPath = @"C:\Removed\evarsMISSING.bat";
Throws(() => ProjectDependencyResolver.Resolve(data, new[] { sea.BatPath }), "no longer registered", "removed source blocks launch");
data.ProjectMeta[sea.Id].References = new() { new() { Code = "BAD", BatPath = mfl.BatPath } };
Throws(() => ProjectDependencyResolver.Resolve(data, new[] { sea.BatPath }), "now points", "source project code changed");
data.ProjectMeta.Remove(sea.Id);
Equal(1, ProjectDependencyResolver.Resolve(data, new[] { sea.BatPath }).Count, "legacy project without references");
var ambiguous = Add("MFL", @"\\server\share", "OtherMFL");
Equal<ProjectRecord?>(null, ProjectDependencyResolver.MatchSource(dph, "MFL", data.AllProjectsCache), "ambiguous same-collection sources stay unresolved");
data.AllProjectsCache.Remove(ambiguous);

var inventory = new List<ProjectDatabaseInfo>
{
    new("/PIPING/DESIGN", "DESI", false, "/%DPH000%/dph2000_0001"),
    new("/CAT/MFL", "CATA", true, "/%MFL000%/mfl0001_0001"),
    new("/DICT/MFL", "DICT", true, "/%MFL000%/mfl0002_0001"),
    new("/CAT/ACP", "CATA", true, "/%ACP000%/acp0001_0001")
};
var scan = ProjectDependencyDiscovery.BuildResult(dph, inventory, data.AllProjectsCache);
Equal("project", scan.DetectedRole, "model database remains a project");
Equal(2, scan.References.Count, "foreign databases grouped by project");
Equal(2, scan.References.Single(r => r.Code == "MFL").Databases.Count, "native database evidence retained");
Equal(mfl.BatPath, scan.References.Single(r => r.Code == "MFL").BatPath, "native references bind an exact source");
var libraryScan = ProjectDependencyDiscovery.BuildResult(mfl, new[] { new ProjectDatabaseInfo("/CATA", "CATA", false, "/%MFL000%/mfl0001_0001") }, data.AllProjectsCache);
Equal("library", libraryScan.DetectedRole, "catalogue-only project classification");
var unknown = new[] { new ProjectDatabaseInfo("/CATA", "CATA", true, "/unrecognized/file") };
Throws(() => ProjectDependencyDiscovery.BuildResult(dph, unknown, data.AllProjectsCache), "do not identify", "unrecognized native filename is not silently discarded");
var missingScan = ProjectDependencyDiscovery.BuildResult(dph, new[] { new ProjectDatabaseInfo("/CAT", "CATA", true, "/%ZZZ000%/zzz0001_0001") }, data.AllProjectsCache);
Equal<string?>(null, missingScan.References.Single().BatPath, "missing discovered source remains unresolved");
data.ProjectMeta[dph.Id].Role = "project";
data.ProjectMeta[dph.Id].References = scan.References;
var roundTrip = JsonSerializer.Deserialize<SepData>(JsonSerializer.Serialize(data))!;
Equal(mfl.BatPath, roundTrip.ProjectMeta[dph.Id].References.Single(r => r.Code == "MFL").BatPath, "reference persistence round trip");
var copy = scan.References[0].Copy(); copy.Databases.Clear();
True(scan.References[0].Databases.Count > 0, "editing a reference does not mutate saved evidence");
data.ProjectMeta[acp.Id] = new() { References = new() { new() { Code = "APS", Source = "native" } } };
Equal(3, ProjectDependencyResolver.Resolve(data, new[] { dph.BatPath }).Count, "a native source does not pull unrelated sample MDB dependencies");
Throws(() => ProjectDependencyResolver.Resolve(data, new[] { dph.BatPath, acp.BatPath }), "Unresolved library", "explicitly launching the source checks its own native dependencies");
data.ProjectMeta.Remove(acp.Id);

var runner = new FakeRunner("SEP_DB|CATA|FOREIGN|/%MFL000%/mfl0001_0001|/CAT/MFL\nSEP_DB_END\n");
var native = await new AvevaAdminService(runner).ListProjectDatabasesAsync(new AdminContext { Project = "DPH" });
Equal("CATA", native.Single().Type, "native inventory output parsing");
True(native.Single().IsForeign, "native foreign flag parsing");
True(!System.Text.RegularExpressions.Regex.IsMatch(runner.Macro, "(?im)^\\s*(SAVEWORK|INCLUDE|DELETE|NEW|EXCLUDE)\\b"), "inventory macro is read-only");
bool failed = false;
try { await new AvevaAdminService(new FakeRunner("(2,109) Undefined name\nSEP_DB_END\n")).ListProjectDatabasesAsync(new AdminContext { Project = "DPH" }); }
catch (AvevaAdminException) { failed = true; }
True(failed, "native query errors cannot become an empty successful scan");
Console.WriteLine($"PASS: {checks} project reference checks.");

void True(bool condition, string message) { if (!condition) throw new InvalidOperationException("FAIL: " + message); checks++; }
void Equal<T>(T expected, T actual, string message) => True(EqualityComparer<T>.Default.Equals(expected, actual), message);
void Throws(Action action, string fragment, string message)
{
    try { action(); }
    catch (InvalidOperationException ex) { True(ex.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase), message); return; }
    throw new InvalidOperationException("FAIL: " + message);
}

sealed class FakeRunner(string output) : IAvevaProcessRunner
{
    public string Macro { get; private set; } = "";
    public Task<ProcessRunResult> RunMacroAsync(AdminContext context, string macroContent, int timeoutSeconds = 0)
    { Macro = macroContent; return Task.FromResult(new ProcessRunResult(0, output, "")); }
    public string Sanitize(string input, params string?[] sensitiveTokens) => input;
}
