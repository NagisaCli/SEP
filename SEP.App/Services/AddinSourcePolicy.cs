using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SEP.App.Services;

/// <summary>Where a DLL sits inside a plug-in folder, best source first.</summary>
public enum DllSourceKind
{
    /// <summary>bin\ (or pmlnet\, lib\) of the plug-in root or of its active E3D version folder: the installed release.</summary>
    Bin = 0,
    /// <summary>Directly in the active E3D version folder (e.g. E3D3.1\).</summary>
    VersionFolder = 1,
    /// <summary>Directly in the plug-in root.</summary>
    PluginRoot = 2,
    /// <summary>Any other folder of the plug-in (e.g. legacy\E3D3.1\): used only when no deployed copy exists.</summary>
    Other = 3,
    /// <summary>Under src\ or source\: a developer build, used for an add-in only as a last resort, never imported.</summary>
    SourceTree = 4,
}

/// <summary>One copy of a DLL a plug-in folder holds, with where it sits and its AssemblyVersion.</summary>
public sealed record DllCandidate(string Path, string RelativePath, DllSourceKind Kind, Version? Version);

/// <summary>
/// Picks the copy of each DLL that SEP registers as an add-in or imports into E3D. A plug-in folder often holds
/// several copies of its own assembly: the release in bin\, compiler intermediates in src\...\obj\, recovery
/// copies in artifacts\, older versions in legacy\. The first copy the folder walk met used to win, which took
/// TrueColor from src\obj\Release (2.0.1) and silently replaced the installed 2.0.2 at the next E3D start.
/// Rules: obj\ and artifacts\ copies are never used; the rest rank bin\ first, then the version folder, the
/// plug-in root, other folders and finally the source tree; within a rank the highest AssemblyVersion wins, then
/// the newest file, then the shortest relative path, so the choice never depends on the order the file system
/// lists folders in.
/// </summary>
public static class AddinSourcePolicy
{
    private static readonly string[] BinDirNames = { "bin", "pmlnet", "lib" };
    private static readonly string[] SourceDirNames = { "src", "source" };

    /// <summary>
    /// Why a DLL at this place must never be registered as an add-in or imported (null = it may be): compiler
    /// intermediates (obj\) and artifacts\ (build outputs, baselines, recovery copies) are never a release.
    /// </summary>
    public static string? ExclusionReason(string dllPath, string pluginRoot)
    {
        foreach (string dir in RelativeDirs(dllPath, pluginRoot))
        {
            if (dir.Equals("obj", StringComparison.OrdinalIgnoreCase)) return "build intermediate (obj)";
            if (dir.Equals("artifacts", StringComparison.OrdinalIgnoreCase)) return "artifacts folder";
        }
        return null;
    }

    /// <summary>Where the DLL sits relative to the plug-in root and its active E3D version folder.</summary>
    public static DllSourceKind Classify(string dllPath, string pluginRoot, string? versionDir = null)
    {
        var rootDirs = RelativeDirs(dllPath, pluginRoot).ToList();
        if (rootDirs.Any(d => SourceDirNames.Contains(d, StringComparer.OrdinalIgnoreCase))) return DllSourceKind.SourceTree;

        if (versionDir != null && IsUnder(dllPath, versionDir))
        {
            var versionDirs = RelativeDirs(dllPath, versionDir).ToList();
            if (versionDirs.Count == 0) return DllSourceKind.VersionFolder;
            if (versionDirs.Count == 1 && BinDirNames.Contains(versionDirs[0], StringComparer.OrdinalIgnoreCase)) return DllSourceKind.Bin;
            return DllSourceKind.Other;
        }

        if (!IsUnder(dllPath, pluginRoot)) return DllSourceKind.Other;
        if (rootDirs.Count == 0) return DllSourceKind.PluginRoot;
        if (rootDirs.Count == 1 && BinDirNames.Contains(rootDirs[0], StringComparer.OrdinalIgnoreCase)) return DllSourceKind.Bin;
        return DllSourceKind.Other;
    }

    /// <summary>The copies in preference order (see the class summary). Excluded copies must be removed first.</summary>
    public static IReadOnlyList<DllCandidate> Rank(IEnumerable<string> dllPaths, string pluginRoot, string? versionDir = null) =>
        dllPaths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => new DllCandidate(p, Relative(p, pluginRoot), Classify(p, pluginRoot, versionDir), AssemblyVersion(p)))
            .OrderBy(c => c.Kind)
            .ThenByDescending(c => c.Version ?? new Version(0, 0))
            .ThenByDescending(c => LastWrite(c.Path))
            .ThenBy(c => c.RelativePath.Length)
            .ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The AssemblyVersion from the DLL's metadata (read without loading it), or null for a native DLL.</summary>
    public static Version? AssemblyVersion(string dllPath) => ReadDefinition(dllPath, (md, def) => def.Version);

    /// <summary>The assembly's own name from its metadata, or null for a native DLL.</summary>
    public static string? AssemblyIdentityName(string dllPath) => ReadDefinition(dllPath, (md, def) => md.GetString(def.Name));

    /// <summary>The path relative to the plug-in root, for logs and diagnostics.</summary>
    public static string Relative(string path, string root)
    {
        try
        {
            string rel = System.IO.Path.GetRelativePath(root, path);
            return rel.StartsWith("..", StringComparison.Ordinal) ? path : rel;
        }
        catch { return path; }
    }

    public static string Describe(DllCandidate c) => $"{c.RelativePath} ({c.Version?.ToString() ?? "no version"})";

    private static T? ReadDefinition<T>(string dllPath, Func<MetadataReader, AssemblyDefinition, T> read)
    {
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return default;
            var md = pe.GetMetadataReader();
            if (!md.IsAssembly) return default;
            return read(md, md.GetAssemblyDefinition());
        }
        catch { return default; }
    }

    private static DateTime LastWrite(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static bool IsUnder(string path, string dir)
    {
        string full = System.IO.Path.GetFullPath(dir).TrimEnd('\\', '/') + "\\";
        return System.IO.Path.GetFullPath(path).StartsWith(full, StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<string> RelativeDirs(string path, string root)
    {
        string rel;
        try { rel = System.IO.Path.GetRelativePath(root, System.IO.Path.GetDirectoryName(path) ?? root); }
        catch { yield break; }
        if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal)) yield break;
        foreach (string part in rel.Split(new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            yield return part;
    }
}
