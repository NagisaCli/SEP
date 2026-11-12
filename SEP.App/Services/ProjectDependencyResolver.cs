using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SEP.App.Models;

namespace SEP.App.Services;

/// <summary>Resolves saved source bindings without network access. Native database inclusion is never modified.</summary>
public static class ProjectDependencyResolver
{
    public static List<ProjectRecord> Resolve(SepData data, IEnumerable<string> selectedBatPaths)
    {
        var byPath = data.AllProjectsCache.GroupBy(p => p.BatPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ProjectRecord>();
        void Visit(string bat, bool includeNativeReferences)
        {
            if (!byPath.TryGetValue(bat, out var project))
                throw new InvalidOperationException($"Referenced source is no longer registered: {bat}. Open References to select a source.");
            if (!visited.Add(bat + (includeNativeReferences ? "|full" : "|source"))) return;
            if (!string.IsNullOrEmpty(project.Code))
            {
                if (codes.TryGetValue(project.Code, out var other) && !string.Equals(other, bat, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Conflicting sources for {project.Code}:\n{other}\n{bat}\nSelect one source in References.");
                codes[project.Code] = bat;
            }
            if (data.ProjectMeta.TryGetValue(project.Id, out var meta))
                foreach (var reference in meta.References ?? new())
                {
                    // A native filename identifies the actual originating project. Loading that source does not
                    // require unrelated DBs registered in its other MDBs (for example ACP's APS sample DBs).
                    if (!includeNativeReferences && reference.Source == "native") continue;
                    if (string.IsNullOrWhiteSpace(reference.BatPath))
                        throw new InvalidOperationException($"Unresolved library {reference.Code} required by {project.Name}. Open References to select its source.");
                    if (byPath.TryGetValue(reference.BatPath, out var target) && !string.IsNullOrEmpty(target.Code)
                        && !string.Equals(reference.Code, target.Code, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Library {reference.Code} now points to project {target.Code}. Update References for {project.Name}.");
                    Visit(reference.BatPath, reference.Source != "native");
                }
            if (added.Add(bat)) result.Add(project);
        }
        foreach (string bat in selectedBatPaths) Visit(bat, true);
        return result;
    }

    /// <summary>Prefer the same registered collection; ambiguous sources remain unbound for review.</summary>
    public static ProjectRecord? MatchSource(ProjectRecord owner, string code, IEnumerable<ProjectRecord> projects)
    {
        var candidates = projects.Where(p => string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(p.BatPath, owner.BatPath, StringComparison.OrdinalIgnoreCase)).ToList();
        var sameLibrary = candidates.Where(p => string.Equals(p.LibPath, owner.LibPath, StringComparison.OrdinalIgnoreCase)).ToList();
        return sameLibrary.Count == 1 ? sameLibrary[0] : candidates.Count == 1 ? candidates[0] : null;
    }
}
