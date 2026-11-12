using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SEP.App.Models;

namespace SEP.App.Services;

public sealed record ProjectEnvironmentPlan(string PrimaryCode, IReadOnlyList<ProjectRecord> Sources,
    IReadOnlyDictionary<string, string> Variables, IReadOnlyDictionary<string, string> SourceHashes,
    IReadOnlyList<string> ProductOwnedVariables, IReadOnlyList<string> SelectedScripts)
{
    public string Summary => "Primary project: " + PrimaryCode
        + (SelectedScripts.Count > 1 ? Environment.NewLine + "Project set: " + string.Join(", ", Sources.Where(source => SelectedScripts.Contains(source.BatPath, StringComparer.OrdinalIgnoreCase)).Select(source => source.Code ?? source.Name)) : "")
        + Environment.NewLine + "Libraries: "
        + (Sources.Any(source => !SelectedScripts.Contains(source.BatPath, StringComparer.OrdinalIgnoreCase))
            ? string.Join(", ", Sources.Where(source => !SelectedScripts.Contains(source.BatPath, StringComparer.OrdinalIgnoreCase)).Select(source => source.Code ?? source.Name)) : "None")
        + Environment.NewLine + "Project variables: " + Variables.Count;
}

/// <summary>One source-qualified project registration plan for interactive products and ADMIN batch tasks.</summary>
public sealed class ProjectEnvironmentService
{
    private readonly IProjectCatalog _catalog;
    private sealed record CachedScript(string? Code, Dictionary<string, string> Variables, string Hash);
    private readonly Dictionary<string, CachedScript> _scripts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheGate = new();
    public ProjectEnvironmentService(IProjectCatalog catalog) => _catalog = catalog;
    public async Task<ProjectEnvironmentPlan> ResolveAsync(ProjectItem project, IReadOnlyList<ProjectItem>? projectSet = null,
        CancellationToken cancellationToken = default, bool refresh = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            return await Task.Run(() => Resolve(project, verifyDatabases: false, projectSet, preferCache: !refresh, budget.Token), budget.Token)
                .WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Project scripts did not respond within four seconds. You can open the module without a project or refresh its variables."); }
    }

    public ProjectEnvironmentPlan Resolve(ProjectItem project, bool verifyDatabases = true, IReadOnlyList<ProjectItem>? projectSet = null,
        bool preferCache = false, CancellationToken cancellationToken = default)
    {
        var selected = (projectSet ?? new[] { project }).Select(item => item.BatPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        selected.RemoveAll(path => path.Equals(project.BatPath, StringComparison.OrdinalIgnoreCase));
        selected.Add(project.BatPath);
        var sources = ProjectDependencyResolver.Resolve(_catalog.Data, selected);
        var primary = sources.Single(source => source.BatPath.Equals(project.BatPath, StringComparison.OrdinalIgnoreCase));
        sources.Remove(primary); sources.Add(primary);
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var productOwned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes = sources.Select(source => source.Code ?? source.Name).ToList();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string code = source.Code ?? source.Name;
            string cacheKey = source.BatPath + "|" + source.LibPath;
            CachedScript? parsed;
            lock (_cacheGate) parsed = preferCache ? _scripts.GetValueOrDefault(cacheKey) : null;
            if (parsed == null)
            {
                byte[] bytes = File.ReadAllBytes(source.BatPath);
                cancellationToken.ThrowIfCancellationRequested();
                var values = ProjectEvars.ParseText(SepPaths.DetectEncoding(bytes).GetString(bytes), source.BatPath, source.LibPath);
                parsed = new(values.Code, values.Variables, Convert.ToHexString(SHA256.HashData(bytes)));
            }
            if (!string.Equals(parsed.Code, code, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The source for {code} now registers a different project code. Refresh its source.");
            foreach (var (key, raw) in parsed.Variables)
            {
                if (key.Equals("projects_dir", StringComparison.OrdinalIgnoreCase)) continue;
                if (!codes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) { productOwned.Add(key); continue; }
                string value = Regex.Replace(raw, @"%([A-Za-z0-9_]+)%", match => variables.GetValueOrDefault(match.Groups[1].Value)
                    ?? Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? match.Value);
                if (value.IndexOfAny(ProjectEnvironment.DangerousBatChars) >= 0)
                    throw new InvalidOperationException($"Project variable {key} has an unresolved token or unsupported initialization characters. Review {source.BatPath}.");
                if (variables.TryGetValue(key, out var previous) && !string.Equals(previous, value, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Conflicting assignments for project variable {key}. Review its library sources.");
                variables[key] = value;
            }
            if (!variables.TryGetValue(code + "000", out var directory) || string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException($"The source for {code} does not define a project database directory.");
            if (verifyDatabases && !File.Exists(Path.Combine(directory, code.ToLowerInvariant() + "sys")))
                throw new InvalidOperationException($"The system database for {code} is unavailable: {directory}");
            cancellationToken.ThrowIfCancellationRequested();
            lock (_cacheGate) _scripts[cacheKey] = parsed;
            hashes[source.BatPath] = parsed.Hash;
        }
        return new(project.Code ?? project.Name, sources, variables, hashes, productOwned.OrderBy(value => value).ToArray(), selected);
    }
}
