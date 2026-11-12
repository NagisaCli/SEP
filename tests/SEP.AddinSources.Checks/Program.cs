// Checks how SEP picks the source DLL of each E3D add-in in a plug-in folder (AddinSourcePolicy,
// PluginService.SelectAssemblies) and how it relinks deployments from a copy that is no longer allowed
// (PluginService.SyncDesignAddins). Everything runs in a temporary folder: no E3D folder is touched.
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using SEP.App.Models;
using SEP.App.Services;

if (args.Length == 2 && args[0] == "--report")
{
    // read-only: what SEP would register and import for a real plug-in folder (nothing is written)
    string folder = Path.GetFullPath(args[1]);
    var dlls = Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories)
        .Where(f => !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.') || p.Contains("bak", StringComparison.OrdinalIgnoreCase) || p.Contains("backup", StringComparison.OrdinalIgnoreCase)))
        .ToList();
    PluginService.AddinLog = _ => { };
    var report = PluginService.SelectAssemblies(Path.GetFileName(folder), dlls, folder, null, null);
    foreach (var a in report.Addins) Console.WriteLine($"add-in  {a.Name} <- {AddinSourcePolicy.Relative(a.FullPath, folder)} ({AddinSourcePolicy.AssemblyVersion(a.FullPath)})");
    foreach (var s in report.Symbols.Where(s => s.Kind == "assembly")) Console.WriteLine($"import  {s.Name} <- {AddinSourcePolicy.Relative(s.Path, folder)}");
    foreach (var d in report.Diagnostics) Console.WriteLine("note    " + d);
    Console.WriteLine($"skipped {report.Skipped} DLL(s)");
    return 0;
}

string temp = Path.Combine(Path.GetTempPath(), "SEP.AddinSources.Checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
var log = new List<string>();
PluginService.AddinLog = log.Add;
int checks = 0;
try
{
    // ── the TrueColor layout of 2026-11-12 ───────────────────────────────────────────────
    string root = Path.Combine(temp, "Plugins", "TrueColor");
    string bin = Emit(root, @"bin\TrueColor.dll", "TrueColor", "2.0.2", addin: true);
    string obj = Emit(root, @"src\TrueColor\obj\Release\TrueColor.dll", "TrueColor", "2.0.1", addin: true);
    string legacy = Emit(root, @"legacy\E3D3.1\TrueColor.dll", "TrueColor", "1.0.0", addin: true);
    Emit(root, @"artifacts\superseded\hardlink-object-before-detach.dll", "TrueColor", "2.0.1", addin: true);
    Emit(root, @"artifacts\ui\TrueColor.dll", "TrueColor", "2.0.9", addin: true);   // newer, still never used
    Emit(root, @"artifacts\SEA\SeaColourProbe.dll", "SeaColourProbe", "1.0.0", addin: false);
    Emit(root, @"TrueColor-recovered.dll", "TrueColor", "2.0.2", addin: true);       // renamed copy outside artifacts
    string helper = Emit(root, @"bin\TrueColor.Interop.dll", "TrueColor.Interop", "1.0.0", addin: false);
    Emit(root, @"src\Tools\bin\Release\ColourTool.dll", "ColourTool", "1.0.0", addin: false);
    Emit(root, @"tests\TrueColor.Tests\bin\TrueColor.Tests.dll", "TrueColor.Tests", "1.0.0", addin: false);

    var files = Directory.EnumerateFiles(root, "*.dll", SearchOption.AllDirectories).ToList();
    var forward = PluginService.SelectAssemblies("TrueColor", files, root, null, null);
    // the scan used to depend on the order folders were listed in: the result must not
    var backward = PluginService.SelectAssemblies("TrueColor", Enumerable.Reverse(files).ToList(), root, null, null);
    foreach (var (selection, order) in new[] { (forward, "listed order"), (backward, "reverse order") })
    {
        Equal(1, selection.Addins.Count, "one TrueColor add-in, " + order);
        Equal(bin, selection.Addins[0].FullPath, "bin\\TrueColor.dll 2.0.2 wins over src\\obj 2.0.1 and legacy 1.0.0, " + order);
        Equal("TrueColor.Interop", string.Join(",", selection.Symbols.Where(s => s.Kind == "assembly").Select(s => s.Name)), "only the bin library is imported, " + order);
        Equal(helper, selection.Symbols.Single(s => s.Kind == "assembly").Path, "import path, " + order);
        True(selection.Symbols.All(s => !s.Path.Contains(@"\artifacts\", StringComparison.OrdinalIgnoreCase) && !s.Path.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase)),
            "nothing under artifacts\\ or obj\\ is registered or imported, " + order);
        True(selection.Symbols.All(s => s.Name != "hardlink-object-before-detach" && s.Name != "TrueColor-recovered"), "renamed copies are never registered, " + order);
        Equal(2, selection.Diagnostics.Count, "diagnostics for the duplicated add-in and the renamed copy, " + order);
        string d = selection.Diagnostics.Single(x => x.StartsWith("Add-in TrueColor:", StringComparison.Ordinal));
        Contains(d, @"using bin\TrueColor.dll (2.0.2.0)", "diagnostic names the chosen copy");
        Contains(d, @"legacy\E3D3.1\TrueColor.dll (1.0.0.0), lower-priority location", "diagnostic names the legacy copy");
        Contains(selection.Diagnostics.Single(x => x != d), "TrueColor-recovered.dll (2.0.2.0), a renamed copy of TrueColor", "diagnostic names the renamed copy");
        Contains(d, "copy(ies) under obj", "diagnostic counts the never-used copies");
    }
    True(forward.Skipped >= 6, "obj, artifacts, test, source-tree and renamed copies are counted as not imported (" + forward.Skipped + ")");
    Equal(1, log.Count, "the choice is logged once while it does not change");
    Contains(log[0], @"src\TrueColor\obj\Release\TrueColor.dll (build intermediate (obj))", "log names the obj copy");
    Contains(log[0], @"artifacts\ui\TrueColor.dll (artifacts folder)", "log names the artifacts copy");

    // ── policy details ───────────────────────────────────────────────────────────────────
    Equal(DllSourceKind.Bin, AddinSourcePolicy.Classify(bin, root), "bin\\ is the deployed location");
    Equal(DllSourceKind.SourceTree, AddinSourcePolicy.Classify(obj, root), "src\\ is the source tree");
    Equal(DllSourceKind.Other, AddinSourcePolicy.Classify(legacy, root), "legacy\\E3D3.1 is not the active version folder");
    Equal("build intermediate (obj)", AddinSourcePolicy.ExclusionReason(obj, root), "obj\\ is excluded");
    Equal(new Version(2, 0, 2, 0), AddinSourcePolicy.AssemblyVersion(bin), "AssemblyVersion from metadata");

    string multi = Path.Combine(temp, "Plugins", "Multi");
    string versionDir = Path.Combine(multi, "E3D3.1");
    string vBin = Emit(multi, @"E3D3.1\bin\Multi.dll", "Multi", "1.5.0", addin: true);
    string rBin = Emit(multi, @"bin\Multi.dll", "Multi", "1.4.0", addin: true);
    string vRoot = Emit(multi, @"E3D3.1\Multi.dll", "Multi", "9.0.0", addin: true);
    Emit(multi, @"Multi.dll", "Multi", "9.9.0", addin: true);
    var ranked = AddinSourcePolicy.Rank(Directory.EnumerateFiles(multi, "*.dll", SearchOption.AllDirectories), multi, versionDir);
    Equal(vBin + "|" + rBin + "|" + vRoot, string.Join("|", ranked.Take(3).Select(c => c.Path)), "bin first (highest version), then the version folder, then the root");
    Equal(DllSourceKind.PluginRoot, ranked[3].Kind, "the plug-in root comes after the version folder");

    string dev = Path.Combine(temp, "Plugins", "DevOnly");
    string devBuild = Emit(dev, @"src\DevOnly\bin\Release\DevOnly.dll", "DevOnly", "0.1.0", addin: true);
    Emit(dev, @"src\DevOnly\obj\Release\DevOnly.dll", "DevOnly", "0.1.0", addin: true);
    var devSel = PluginService.SelectAssemblies("DevOnly", Directory.EnumerateFiles(dev, "*.dll", SearchOption.AllDirectories), dev, null, null);
    Equal(devBuild, devSel.Addins.Single().FullPath, "an add-in with no deployed copy still comes from its source-tree bin, never obj");
    Contains(devSel.Diagnostics.Single(), "from the source tree", "source-tree fallback is reported");

    // ── relink of an existing deployment from a copy that is no longer allowed ────────────
    string install = Path.Combine(temp, "Everything3D3.1");
    Directory.CreateDirectory(install);
    string target = Path.Combine(install, "TrueColor.dll");
    string strayTarget = Path.Combine(install, "hardlink-object-before-detach.dll");
    File.Copy(obj, target);
    File.Copy(obj, strayTarget);
    // same size and time as bin: the old size/time test alone would keep the stale 2.0.1 in place
    Equal(new FileInfo(bin).Length, new FileInfo(obj).Length, "fixture copies have the same size");
    File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(bin));
    File.SetLastWriteTimeUtc(obj, File.GetLastWriteTimeUtc(bin));
    string trackingPath = Path.Combine(install, ".sep_managed_addins.json");
    File.WriteAllText(trackingPath, JsonSerializer.Serialize(new[]
    {
        new { AddinName = "TrueColor", SourceDll = obj, TargetDll = target, TargetPdb = (string?)null, DeployedAt = DateTime.UtcNow },
        new { AddinName = "hardlink-object-before-detach", SourceDll = Path.Combine(root, @"artifacts\superseded\hardlink-object-before-detach.dll"), TargetDll = strayTarget, TargetPdb = (string?)null, DeployedAt = DateTime.UtcNow },
    }));
    string xmlPath = Path.Combine(install, "DesignAddins.xml");
    File.WriteAllText(xmlPath, "<?xml version=\"1.0\"?>\r\n<ArrayOfString>\r\n  <string>Aveva.Core.Addin</string>\r\n  <string>TrueColor</string>\r\n  <string>hardlink-object-before-detach</string>\r\n</ArrayOfString>\r\n");

    var plugin = new PluginInfo { Name = "TrueColor", Path = root, AddinAssemblies = forward.Addins, Enabled = true };
    PluginService.SyncDesignAddins(install, new[] { plugin });

    Equal(new Version(2, 0, 2, 0), AddinSourcePolicy.AssemblyVersion(target), "E3D folder now holds TrueColor 2.0.2");
    using (var tracking = JsonDocument.Parse(File.ReadAllText(trackingPath)))
    {
        var records = tracking.RootElement.EnumerateArray().ToList();
        Equal(1, records.Count, "one tracked add-in after the sync");
        Equal(bin, records[0].GetProperty("SourceDll").GetString(), "tracked source is bin\\TrueColor.dll");
    }
    True(!File.Exists(strayTarget), "the artifacts recovery copy is withdrawn from the E3D folder");
    string xml = File.ReadAllText(xmlPath);
    True(xml.Contains("<string>TrueColor</string>") && !xml.Contains("hardlink-object-before-detach") && xml.Contains("Aveva.Core.Addin"),
        "DesignAddins.xml keeps TrueColor and AVEVA entries and drops the recovery copy");
    True(log.Any(l => l.Contains("relinking") && l.Contains(@"bin\TrueColor.dll")), "the relink is logged");

    int before = log.Count;
    PluginService.SyncDesignAddins(install, new[] { plugin });
    Equal(before, log.Count, "a second sync with the allowed source in place changes nothing");

    // ── EEXP on 2026-11-12: deployed from an obj build newer than every allowed copy ──────
    string eexp = Path.Combine(temp, "Plugins", "EEXP");
    string runtime = Emit(eexp, @"deploy\runtime\EEXP.Addin.dll", "EEXP.Addin", "0.1.0", addin: true);
    string eexpObj = Emit(eexp, @"src\EEXP.E3D\obj\Release\net472\EEXP.Addin.dll", "EEXP.Addin", "0.1.0", addin: true);
    File.SetLastWriteTimeUtc(runtime, new DateTime(2026, 9, 29, 13, 45, 0, DateTimeKind.Utc));
    string eexpTarget = Path.Combine(install, "EEXP.Addin.dll");
    string eexpPdb = Path.Combine(install, "EEXP.Addin.pdb");
    File.Copy(eexpObj, eexpTarget);
    File.WriteAllText(eexpPdb, "symbols of the obj build");
    File.SetLastWriteTimeUtc(eexpTarget, new DateTime(2026, 11, 4, 11, 23, 0, DateTimeKind.Utc));
    var trackedNow = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(trackingPath))!.AsArray();
    trackedNow.Add(new System.Text.Json.Nodes.JsonObject
    {
        ["AddinName"] = "EEXP.Addin", ["SourceDll"] = eexpObj, ["TargetDll"] = eexpTarget, ["TargetPdb"] = eexpPdb, ["DeployedAt"] = DateTime.UtcNow,
    });
    File.WriteAllText(trackingPath, trackedNow.ToJsonString());
    var eexpSel = PluginService.SelectAssemblies("EEXP", Directory.EnumerateFiles(eexp, "*.dll", SearchOption.AllDirectories), eexp, null, null);
    Equal(runtime, eexpSel.Addins.Single().FullPath, "the obj build is never used; deploy\\runtime is the allowed copy");
    var eexpPlugin = new PluginInfo { Name = "EEXP", Path = eexp, AddinAssemblies = eexpSel.Addins, Enabled = true };
    PluginService.SyncDesignAddins(install, new[] { plugin, eexpPlugin });
    Equal(File.GetLastWriteTimeUtc(runtime), File.GetLastWriteTimeUtc(eexpTarget), "EEXP relinked from deploy\\runtime");
    True(log.Any(l => l.StartsWith("WARNING Add-in EEXP.Addin", StringComparison.Ordinal) && l.Contains("newer than the allowed copy")),
        "replacing a newer build is logged as a warning");
    True(!File.Exists(eexpPdb), "symbols of the replaced build are removed");
    True(log.All(l => !l.StartsWith("WARNING Add-in TrueColor", StringComparison.Ordinal)), "no warning when the allowed copy is the newer build");

    Console.WriteLine($"SEP add-in source checks passed: {checks}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("FAILED: " + ex.Message);
    return 1;
}
finally
{
    try { Directory.Delete(temp, recursive: true); } catch { }
}

void True(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException(what);
    checks++;
}

void Equal<T>(T expected, T actual, string what) =>
    True(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected [{expected}], got [{actual}]");

void Contains(string text, string part, string what) =>
    True(text.Contains(part, StringComparison.OrdinalIgnoreCase), $"{what}: [{part}] not in [{text}]");

// Writes a minimal .NET Framework assembly with the given identity. An add-in references Aveva.ApplicationFramework
// and defines an add-in type, which is what PluginService.ClassifyAssembly looks for; nothing is ever loaded or run.
static string Emit(string root, string relative, string assemblyName, string version, bool addin)
{
    string path = Path.Combine(root, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var md = new MetadataBuilder();
    md.AddModule(0, md.GetOrAddString(Path.GetFileName(path)), md.GetOrAddGuid(Guid.NewGuid()), default, default);
    md.AddAssembly(md.GetOrAddString(assemblyName), new Version(version + ".0"), default, default, 0, AssemblyHashAlgorithm.Sha1);
    var mscorlib = md.AddAssemblyReference(md.GetOrAddString("mscorlib"), new Version(4, 0, 0, 0), default,
        md.GetOrAddBlob(ImmutableArray.Create<byte>(0xB7, 0x7A, 0x5C, 0x56, 0x19, 0x34, 0xE0, 0x89)), 0, default);
    var objectType = md.AddTypeReference(mscorlib, md.GetOrAddString("System"), md.GetOrAddString("Object"));
    var firstField = MetadataTokens.FieldDefinitionHandle(1);
    var firstMethod = MetadataTokens.MethodDefinitionHandle(1);
    md.AddTypeDefinition(default, default, md.GetOrAddString("<Module>"), default, firstField, firstMethod);
    var framework = md.AddAssemblyReference(md.GetOrAddString(addin ? "Aveva.ApplicationFramework" : "PMLNet"), new Version(4, 0, 0, 0), default, default, 0, default);
    var contract = md.AddTypeReference(framework, md.GetOrAddString(addin ? "Aveva.ApplicationFramework" : "Aveva.PDMS.PMLNet"),
        md.GetOrAddString(addin ? "IAddin" : "PMLNetCallable"));
    var type = md.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
        md.GetOrAddString("Fixture"), md.GetOrAddString(addin ? "FixtureAddin" : "FixtureLibrary"), objectType, firstField, firstMethod);
    if (addin) md.AddInterfaceImplementation(type, contract);
    var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(md), new BlobBuilder());
    var blob = new BlobBuilder();
    pe.Serialize(blob);
    File.WriteAllBytes(path, blob.ToArray());
    return path;
}
