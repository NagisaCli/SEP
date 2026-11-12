using System;
using System.IO;
using System.Reflection;

internal static class Program
{
    private static string _log;
    public static string Expand(string value) => Environment.ExpandEnvironmentVariables(value);
    public static void Set(string key, string value) => Environment.SetEnvironmentVariable(key,
        key.Equals("AVEVA_ECHOFILE", StringComparison.OrdinalIgnoreCase) ? _log : value);
    private static int Main(string[] args)
    {
        try
        {
            string root = args[0], file = Path.GetFullPath(args[1]);
            bool expectedError = args.Length > 2 && args[2] == "--expect-error";
            _log = file + ".native.log";
            // Keep the installed entry's own TEMP-based log inside this isolated check folder.
            Environment.SetEnvironmentVariable("TEMP", Path.GetDirectoryName(file));
            Environment.SetEnvironmentVariable("TMP", Path.GetDirectoryName(file));
            Environment.SetEnvironmentVariable("AVEVA_ECHOFILE", _log);
            AppDomain.CurrentDomain.AssemblyResolve += (_, eventArgs) =>
            {
                string path = Path.Combine(root, new AssemblyName(eventArgs.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };
            var assembly = Assembly.LoadFrom(Path.Combine(root, "Startup.dll"));
            var type = assembly.GetType("Aveva.Core.Shared.StartUp.VariableInitialisationManager", true);
            type.GetMethod("CreateLog", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { _log });
            foreach (var binding in new[] { new[] { "ExpandEnvironmentVariables", "Expand" }, new[] { "SetEnvironmentVariable", "Set" } })
            {
                var field = type.GetField(binding[0], BindingFlags.Public | BindingFlags.Static);
                field.SetValue(null, Delegate.CreateDelegate(field.FieldType, typeof(Program).GetMethod(binding[1], BindingFlags.Public | BindingFlags.Static)));
            }
            var output = Console.Out; bool ok;
            try
            {
                Console.SetOut(TextWriter.Null);
                ok = (bool)type.GetMethod("InitialiseVariables", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { file, false });
            }
            finally { Console.SetOut(output); }
            string error = (string)type.GetProperty("ErrorMessage", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).GetValue(null, null) ?? "";
            string installed = Environment.GetEnvironmentVariable("AVEVA_DESIGN_INSTALLED_DIR") ?? "";
            string executable = Environment.GetEnvironmentVariable("AVEVA_DESIGN_EXE") ?? "";
            bool validRoot = !installed.Contains(".init") && Directory.Exists(installed.TrimEnd(';', '\\'));
            File.WriteAllText(file + ".native-result.txt", "Success=" + ok + Environment.NewLine + "InstalledDirectory=" + installed
                + Environment.NewLine + "ExecutableDirectory=" + executable + Environment.NewLine + "Error=" + error);
            if (expectedError)
            {
                if (ok || !File.ReadAllText(_log).Contains("Invalid file path")) throw new InvalidOperationException("The reported nested CALL failure was not reproduced.");
                Console.WriteLine("PASS: reported nested-CALL initialization error reproduced by the installed native interpreter.");
            }
            else
            {
                if (!ok || !validRoot) throw new InvalidOperationException("Native initialization failed; see the result file.");
                string assignments = Path.Combine(Path.GetDirectoryName(file), "custom_evars.bat");
                int variables = 0;
                if (File.Exists(assignments))
                    foreach (string line in File.ReadAllLines(assignments, System.Text.Encoding.GetEncoding(936)))
                    {
                        if (!line.StartsWith("set ", StringComparison.OrdinalIgnoreCase)) continue;
                        int equals = line.IndexOf('=');
                        if (equals < 5) continue;
                        string key = line.Substring(4, equals - 4), value = line.Substring(equals + 1);
                        if (Environment.GetEnvironmentVariable(key) != value) throw new InvalidOperationException("Native project-variable mismatch: " + key);
                        variables++;
                    }
                File.AppendAllText(file + ".native-result.txt", Environment.NewLine + "ProjectVariablesVerified=" + variables);
                Console.WriteLine("PASS: installed native initializer accepted the file; installation directory is a folder, not an init filename.");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("Native initialization check failed: " + ex.GetType().Name + ": " + ex.Message); return 1; }
    }
}
