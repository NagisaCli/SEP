using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace SEP.App.Services;

/// <summary>
/// Reads a project's evarsXXX.bat into the environment AVEVA tools need to find that project (XXX000=…,
/// XXXDFLTS=… and friends), with %projects_dir% and %~dp0 resolved — the port of e3d_useradmin.parse_bat_evars.
/// </summary>
public static class ProjectEvars
{
    private static readonly Regex SetLine = new(@"^\s*@?set\s+(?:""(?<key>[A-Za-z0-9_]+)\s*=\s*(?<value>.*)""\s*|(?<key>[A-Za-z0-9_]+)\s*=\s*(?<value>.*))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CodeVar = new(@"^([A-Za-z0-9]{2,5})000$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DirectoryToken = new(@"%projects_dir%[\\/]*|%~dp0[\\/]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VariableToken = new(@"%([A-Za-z0-9_]+)%", RegexOptions.Compiled);

    /// <summary>Environment variables defined by the bat file, plus the AVEVA project code when a XXX000 variable is present.</summary>
    public static (string? Code, Dictionary<string, string> Variables) Parse(string batPath, string? libraryPath = null)
    {
        if (string.IsNullOrWhiteSpace(batPath) || !File.Exists(batPath)) return (null, new(StringComparer.OrdinalIgnoreCase));
        try { return ParseText(SepPaths.ReadTextSmart(batPath).Text, batPath, libraryPath); }
        catch { return (null, new(StringComparer.OrdinalIgnoreCase)); }
    }

    public static (string? Code, Dictionary<string, string> Variables) ParseText(string text, string batPath, string? libraryPath = null)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? code = null;

        string projectDir = Path.GetDirectoryName(batPath) ?? string.Empty;
        string baseDir = ProjectEnvironment.LibraryDirectory(batPath, libraryPath);
        string scriptDir = projectDir.TrimEnd('\\', '/') + "\\";

        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith("rem", StringComparison.OrdinalIgnoreCase) || line.StartsWith("::", StringComparison.Ordinal)) continue;
            var m = SetLine.Match(line);
            if (!m.Success) continue;

            string key = m.Groups["key"].Value.Trim();
            string value = m.Groups["value"].Value.Trim();
            value = DirectoryToken.Replace(value, token => token.Value.StartsWith("%~dp0", StringComparison.OrdinalIgnoreCase)
                ? scriptDir
                : (vars.GetValueOrDefault("projects_dir") ?? baseDir).TrimEnd('\\', '/') + "\\");
            // Resolve variables assigned earlier in this script; leave unknown tokens intact.
            value = VariableToken.Replace(value, token => vars.GetValueOrDefault(token.Groups[1].Value) ?? token.Value);
            vars[key] = value;

            var c = CodeVar.Match(key);
            if (c.Success) code = c.Groups[1].Value.ToUpperInvariant();
        }
        return (code, vars);
    }
}
