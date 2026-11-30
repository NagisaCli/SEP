using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SEP.App.Services;

/// <summary>Project script context shared by startup, configuration repair and administrator checks.</summary>
public static class ProjectEnvironment
{
    public const string ManagedStart = ":: >>> SEP MANAGED PROJECTS (do not edit) >>>";
    public const string ManagedEnd = ":: <<< SEP MANAGED PROJECTS <<<";
    internal static readonly char[] DangerousBatChars = { '"', '\r', '\n', '\0', '&', '|', '<', '>', '^', '%' };
    private static readonly Regex ManagedBlockRe = new(
        @"(?ms)^[ \t]*" + Regex.Escape(ManagedStart) + @".*?" + Regex.Escape(ManagedEnd) + @"[ \t]*\r?\n?", RegexOptions.Compiled);

    /// <summary>A collection supplies its root; a standalone project defaults to its parent folder.</summary>
    public static string LibraryDirectory(string batPath, string? libraryPath = null)
    {
        string projectDir = Path.GetDirectoryName(batPath) ?? string.Empty;
        string root = string.IsNullOrWhiteSpace(libraryPath)
            ? Path.GetDirectoryName(projectDir) ?? projectDir
            : libraryPath;
        // A collection can be registered through its custom_evars.bat instead of its folder.
        if (Path.GetExtension(root).Equals(".bat", StringComparison.OrdinalIgnoreCase))
            root = Path.GetDirectoryName(root) ?? root;
        return root.TrimEnd('\\', '/') + "\\";
    }

    /// <summary>Use only the simple SET/CALL syntax supported by both cmd.exe and native AVEVA initialization.</summary>
    public static string BuildManagedBlock(IEnumerable<(string BatPath, string? LibraryPath)> projects)
    {
        var lines = new List<string> { ManagedStart, "set SEP_PREVIOUS_PROJECTS_DIR=%projects_dir%" };
        foreach (var (bat, library) in projects)
        {
            string root = LibraryDirectory(bat, library);
            if (bat.IndexOfAny(DangerousBatChars) >= 0 || root.IndexOfAny(DangerousBatChars) >= 0)
                throw new ArgumentException("The project script or library path contains characters interpreted by the batch processor.");
            lines.Add("set projects_dir=" + root);
            lines.Add($"if exist \"{bat}\" call \"{bat}\"");
            lines.Add("set projects_dir=%SEP_PREVIOUS_PROJECTS_DIR%");
        }
        lines.Add("set SEP_PREVIOUS_PROJECTS_DIR=");
        lines.Add(ManagedEnd);
        return string.Join("\r\n", lines) + "\r\n";
    }

    public static string RewriteManagedBlock(string text, IEnumerable<(string BatPath, string? LibraryPath)> projects)
    {
        string block = BuildManagedBlock(projects);
        text = ManagedBlockRe.Replace(text, string.Empty);
        return text.Trim().Length > 0
            ? text.TrimEnd('\r', '\n') + "\r\n\r\n" + block
            : "@echo off\r\n\r\n" + block;
    }

    public static string RewriteResolvedBlock(string text, IReadOnlyDictionary<string, string> variables)
    {
        var lines = new List<string> { ManagedStart };
        foreach (var (key, value) in variables)
        {
            if (!Regex.IsMatch(key, @"^[A-Za-z0-9_]+$") || value.IndexOfAny(DangerousBatChars) >= 0)
                throw new ArgumentException("The project environment contains unsupported initialization syntax.");
            lines.Add("set " + key + "=" + value);
        }
        lines.Add(ManagedEnd);
        text = ManagedBlockRe.Replace(text, string.Empty);
        return text.TrimEnd('\r', '\n') + "\r\n\r\n" + string.Join("\r\n", lines) + "\r\n";
    }

    public static string CustomPath(string directory) => new[] { "custom_evars.bat", "custom_evar.bat" }
        .Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists)
        ?? Path.Combine(directory, "custom_evars.bat");
}
