using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SEP.App.Services;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
string temp = Path.Combine(Path.GetTempPath(), "SEP.Environment.Checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
int checks = 0;
try
{
    string libraryA = Path.Combine(temp, "Library A");
    string libraryB = Path.Combine(temp, "Library B");
    string mfl = Script(libraryA, "MFL", "SET MFL000=%projects_dir%MFL\\mfl000\r\nSET MFLDFLTS=%projects_dir%MFL\\mfldflts\r\nSET MFLDATA=%MFLDFLTS%\\data\r\n");
    string acp = Script(libraryB, "AvevaCatalogue", "set ACP000=%projects_dir%\\AvevaCatalogue\\acp000\r\nset MASKED_PROJECTS=%MASKED_PROJECTS%;ACP\r\n");
    string dphDatabase = Path.Combine(libraryA, "DPH", "dph000");
    string dph = Script(libraryB, "DPH", "set DPH000=" + dphDatabase + "\r\n");
    string expectedMfl = Path.Combine(libraryA, "MFL", "mfl000");
    string expectedAcp = Path.Combine(libraryB, "AvevaCatalogue", "acp000");
    foreach (var (directory, code) in new[] { (expectedMfl, "mfl"), (expectedAcp, "acp"), (dphDatabase, "dph") })
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, code + "sys"), code);
    }

    foreach (string token in new[] { "%projects_dir%", "%projects_dir%\\", "%PrOjEcTs_DiR%/" })
    {
        File.WriteAllText(mfl, "set MFL000=" + token + "MFL\\mfl000\r\n");
        Equal(expectedMfl, ProjectEvars.Parse(mfl, libraryA).Variables["MFL000"], "library token: " + token);
    }
    foreach (string token in new[] { "%~dp0", "%~DP0\\", "%~dp0/" })
    {
        File.WriteAllText(mfl, "@SET \"MFL000=" + token + "mfl000\"\r\n");
        var parsed = ProjectEvars.Parse(mfl, libraryA);
        Equal("MFL", parsed.Code, "quoted SET code");
        Equal(expectedMfl, parsed.Variables["MFL000"], "script token: " + token);
    }

    File.WriteAllText(mfl, "SET MFL000=%projects_dir%MFL\\mfl000\r\nSET MFLDFLTS=%projects_dir%MFL\\mfldflts\r\nSET MFLDATA=%MFLDFLTS%\\data\r\n");
    Equal(Path.Combine(libraryA, "MFL", "mfldflts", "data"), ProjectEvars.Parse(mfl, libraryA).Variables["MFLDATA"], "earlier variable reference");
    Equal(expectedMfl, ProjectEvars.Parse(mfl).Variables["MFL000"], "standalone project parent");
    Equal(expectedMfl, ProjectEvars.Parse(mfl, Path.Combine(libraryA, "custom_evars.bat")).Variables["MFL000"], "collection registered by script");
    File.WriteAllText(mfl, "set MFL000=%projects_dir%MFL\\mfl000\r\n");
    Equal(@"\\server\share\MFL\mfl000", ProjectEvars.Parse(mfl, @"\\server\share\").Variables["MFL000"], "UNC share separator");
    Equal(expectedAcp, ProjectEvars.Parse(acp, libraryB).Variables["ACP000"], "ACP explicit separator");
    Equal(dphDatabase, ProjectEvars.Parse(dph, libraryB).Variables["DPH000"], "absolute DPH directory");
    File.WriteAllText(mfl, "set MFL000=%projects_dir%MFL\\mfl000\r\n", new UTF8Encoding(true));
    Equal(expectedMfl, ProjectEvars.Parse(mfl, libraryA).Variables["MFL000"], "UTF-8 BOM on the first assignment");
    File.WriteAllText(mfl, "set MFL000=%projects_dir%MFL\\mfl000\r\n", new UTF8Encoding(false));

    var projects = new (string BatPath, string? LibraryPath)[] { (mfl, libraryA), (acp, libraryB), (dph, libraryB) };
    string prefix = "rem User configuration\r\nset KEEP_THIS=yes\r\n:: >>> SEP MANAGED PLUGINS (do not edit) >>>\r\nset PMLLIB=example\r\n:: <<< SEP MANAGED PLUGINS <<<\r\n";
    string original = prefix + "\r\n" + ProjectEnvironment.ManagedStart + "\r\ncall \"old.bat\"\r\n" + ProjectEnvironment.ManagedEnd + "\r\n";
    string rewritten = ProjectEnvironment.RewriteManagedBlock(original, projects);
    True(rewritten.StartsWith(prefix, StringComparison.Ordinal), "preserve user and plugin configuration");
    True(!rewritten.Contains("old.bat"), "replace old selection");
    Equal(rewritten, ProjectEnvironment.RewriteManagedBlock(rewritten, projects), "idempotent rewrite");
    Equal(1, Regex.Matches(rewritten, Regex.Escape(ProjectEnvironment.ManagedStart)).Count, "one managed block");
    True(!rewritten.Contains("setlocal", StringComparison.OrdinalIgnoreCase), "project variables survive calls");
    True(!Regex.IsMatch(rewritten, "(?im)^set\\s+\""), "native-compatible unquoted SET");

    foreach (var selection in new[] { projects, projects.Reverse().ToArray() })
    {
        foreach (string? initialRoot in new string?[] { @"C:\Original Library\", null })
        {
            string wrapper = Path.Combine(temp, "run.bat");
            string content = "@echo off\r\n" + ProjectEnvironment.BuildManagedBlock(selection)
                + "echo RESULT_ROOT=[%projects_dir%]\r\necho RESULT_MFL=%MFL000%\r\necho RESULT_ACP=%ACP000%\r\necho RESULT_DPH=%DPH000%\r\necho RESULT_MASK=%MASKED_PROJECTS%\r\necho RESULT_SAVED=[%SEP_PREVIOUS_PROJECTS_DIR%]\r\n";
            File.WriteAllText(wrapper, content, Encoding.ASCII);
            string output = await Run(wrapper, initialRoot);
            Contains(output, "RESULT_ROOT=[" + initialRoot + "]", "restore initial library root");
            DatabasePath(output, "RESULT_MFL", expectedMfl, "mfl");
            DatabasePath(output, "RESULT_ACP", expectedAcp, "acp");
            DatabasePath(output, "RESULT_DPH", dphDatabase, "dph");
            Contains(output, "RESULT_MASK=;ACP", "preserve catalogue masking");
            Contains(output, "RESULT_SAVED=[]", "remove temporary context variable");
        }
    }

    string absent = Path.Combine(libraryA, "Absent", "evarsAbsent.bat");
    string guarded = Path.Combine(temp, "guarded.bat");
    File.WriteAllText(guarded, "@echo off\r\n" + ProjectEnvironment.BuildManagedBlock(new[] { (absent, (string?)libraryA), (mfl, (string?)libraryA) })
        + "echo RESULT_MFL=%MFL000%\r\necho RESULT_ROOT=[%projects_dir%]\r\n");
    string guardedOutput = await Run(guarded, @"C:\Original Library\");
    Contains(guardedOutput, "RESULT_MFL=" + expectedMfl, "missing script does not suppress next project");
    Contains(guardedOutput, "RESULT_ROOT=[C:\\Original Library\\]", "restore root after missing script");

    foreach (var bad in new[] { ("C:\\bad&command.bat", (string?)libraryA), (mfl, (string?)"C:\\bad%PATH%") })
    {
        bool rejected = false;
        try { ProjectEnvironment.BuildManagedBlock(new[] { bad }); }
        catch (ArgumentException) { rejected = true; }
        True(rejected, "reject batch metacharacters");
    }
    Console.WriteLine($"PASS: {checks} project environment checks, including real cmd.exe execution.");
}
finally
{
    string full = Path.GetFullPath(temp);
    string parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
    if (Path.GetDirectoryName(full) == parent && Path.GetFileName(full).StartsWith("SEP.Environment.Checks-", StringComparison.Ordinal))
        Directory.Delete(full, recursive: true);
}

string Script(string library, string folder, string content)
{
    string directory = Path.Combine(library, folder);
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, "evars" + folder + ".bat");
    File.WriteAllText(path, content);
    return path;
}

void True(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    checks++;
}

void Equal<T>(T expected, T actual, string description) => True(EqualityComparer<T>.Default.Equals(expected, actual), description + $"; expected [{expected}], actual [{actual}]");
void Contains(string text, string value, string description) => True(text.Split('\n').Any(line => line.TrimEnd('\r') == value), description + "; output: " + text);

void DatabasePath(string output, string key, string expected, string code)
{
    string actual = output.Split('\n').Single(line => line.StartsWith(key + "=", StringComparison.Ordinal)).TrimEnd('\r')[(key.Length + 1)..];
    // Legacy scripts sometimes add a separator to a root that already has one. Windows resolves both forms.
    Equal(Path.GetFullPath(expected), Path.GetFullPath(actual), "cmd database directory: " + code);
    Equal(code, File.ReadAllText(Path.Combine(actual, code + "sys")), "cmd resolves the selected system database: " + code);
}

static async Task<string> Run(string script, string? initialRoot)
{
    var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
    };
    start.ArgumentList.Add("/d");
    start.ArgumentList.Add("/c");
    start.ArgumentList.Add(script);
    foreach (string variable in new[] { "projects_dir", "MFL000", "ACP000", "DPH000", "MASKED_PROJECTS", "SEP_PREVIOUS_PROJECTS_DIR" })
        start.Environment.Remove(variable);
    if (initialRoot != null) start.Environment["projects_dir"] = initialRoot;
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start cmd.exe.");
    Task<string> output = process.StandardOutput.ReadToEndAsync();
    Task<string> error = process.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await process.WaitForExitAsync(timeout.Token);
    string stderr = await error;
    if (process.ExitCode != 0 || stderr.Length > 0) throw new InvalidOperationException("Batch execution failed: " + stderr);
    return await output;
}
