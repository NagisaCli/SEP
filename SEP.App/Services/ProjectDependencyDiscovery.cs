using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SEP.App.Models;
using E3dAdmin.Models;

namespace SEP.App.Services;

public sealed record DependencyScanResult(List<ProjectReferenceRecord> References, string DetectedRole, string Message);

public sealed class ProjectDependencyDiscovery
{
    private readonly IProjectCatalog _catalog;
    private readonly IE3dAdminBridge _admin;
    private static readonly Regex ProjectToken = new(@"%([A-Za-z][A-Za-z0-9]{1,4})000%", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> LibraryTypes = new(new[] { "CATA", "CATALOGUE", "DICT", "DICTIONARY", "PROP", "PROPERTIES", "APPL", "APPLICATION", "CONF", "NSEQ" }, StringComparer.OrdinalIgnoreCase);

    public ProjectDependencyDiscovery(IProjectCatalog catalog, IE3dAdminBridge admin) { _catalog = catalog; _admin = admin; }

    public async Task<DependencyScanResult> ScanAsync(ProjectItem project)
    {
        var databases = await Task.Run(() => _admin.GetProjectDatabasesAsync(project));
        var owner = _catalog.Data.AllProjectsCache.First(p => p.Id == project.Id);
        return BuildResult(owner, databases, _catalog.Data.AllProjectsCache);
    }

    public static DependencyScanResult BuildResult(ProjectRecord owner, IReadOnlyList<ProjectDatabaseInfo> databases, IEnumerable<ProjectRecord> candidates)
    {
        var references = new List<ProjectReferenceRecord>();
        var foreign = databases.Where(db => db.IsForeign).ToList();
        int unknown = 0;
        foreach (var db in foreign)
        {
            var match = ProjectToken.Match(db.Filename);
            if (!match.Success) { unknown++; continue; }
            string code = match.Groups[1].Value.ToUpperInvariant();
            if (string.Equals(code, owner.Code, StringComparison.OrdinalIgnoreCase)) continue;
            var reference = references.FirstOrDefault(r => r.Code == code);
            if (reference == null)
            {
                var target = ProjectDependencyResolver.MatchSource(owner, code, candidates);
                reference = new ProjectReferenceRecord { Code = code, BatPath = target?.BatPath, Source = "native" };
                references.Add(reference);
            }
            reference.Databases.Add(db.Type + ": " + db.Name + " | " + db.Filename);
        }
        string role = databases.Any(db => db.Type is "CATA" or "DICT" or "PROP") && databases.All(db => LibraryTypes.Contains(db.Type)) ? "library" : "project";
        string message = $"Scanned {databases.Count} databases; found {references.Count} referenced libraries.";
        int unresolved = references.Count(r => string.IsNullOrEmpty(r.BatPath));
        if (unresolved > 0) message += $" Select a source for {unresolved} unresolved reference(s).";
        if (unknown > 0) throw new InvalidOperationException($"{unknown} foreign database filename(s) do not identify a source project. Existing references were retained; inspect the native ADMIN database list.");
        return new(references, role, message);
    }
}
