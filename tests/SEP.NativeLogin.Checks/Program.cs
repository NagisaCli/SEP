using System;
using System.IO;
using System.Reflection;

internal static class Program
{
    // Only CoreOptions is instantiated. No StartCoreModule, native login or database API is called.
    private static int Main(string[] args)
    {
        try
        {
            string root = args[0];
            string product = args[1];
            AppDomain.CurrentDomain.AssemblyResolve += (_, eventArgs) =>
            {
                string path = Path.Combine(root, new AssemblyName(eventArgs.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };
            var assembly = Assembly.LoadFrom(Path.Combine(root, "Startup.dll"));
            var type = assembly.GetType("Aveva.Core.Shared.StartUp.CoreOptions", true);
            string secret = "Synthetic secret with spaces & quotes \" (not a credential)";
            string[] options = { "GRAPHICS", "NOCONSOLE", "PROD", product, "INIT", "C:\\synthetic path\\launch.init", "-project=DPH",
                "-username=SYNTHETIC", "-password=" + secret, "-mdb=/ALL", "-module=78", "-modulename=Design" };
            object parsed = Activator.CreateInstance(type, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object[] { options }, null);
            string[] fields = { "product", "initfile", "project", "username", "password", "mdb", "module", "modulename", "graphics", "tty", "batch", "noconsole" };
            object[] expected = { product, "C:\\synthetic path\\launch.init", "DPH", "SYNTHETIC", secret, "/ALL", 78, "Design", true, false, false, true };
            for (int i = 0; i < fields.Length; i++)
            {
                object actual = type.GetField(fields[i], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(parsed);
                if (!Equals(expected[i], actual)) throw new InvalidOperationException("Native parser mismatch: " + fields[i]);
            }
            Console.WriteLine("PASS: 12 installed native startup-parser checks for " + product + "; no module or login started.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("Native parser validation failed: " + ex.GetType().Name); return 1; }
    }
}
