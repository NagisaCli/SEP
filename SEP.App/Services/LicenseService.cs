using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SEP.App.Models;

namespace SEP.App.Services;

/// <summary>
/// Queries AVEVA Licensing System (ALS) / Sentinel RMS servers through the embedded 32-bit
/// <c>SEP.LicenseProbe.exe</c> + <c>lsapiw32.dll</c> pair, so 64-bit SEP never needs PowerShell or GUI tools.
/// </summary>
public sealed class LicenseService
{
    private const string ProbeExeResource = "SEP.LicenseProbe.exe";
    private const string ProbeDllResource = "lsapiw32.dll";
    private static readonly object ExtractGate = new();
    private string? _probeExePath;

    public (string Server, int Port) GetDefaultServer()
    {
        string server = "192.168.2.250";
        int port = 4545;

        string? list = ReadEnvValue("AVEVA_LICENSE_SERVER_LIST");
        if (!string.IsNullOrWhiteSpace(list))
        {
            string first = list.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            int at = first.IndexOf('@');
            if (at > 0 && at < first.Length - 1)
            {
                if (int.TryParse(first[..at].Trim(), out int p) && p > 0) port = p;
                server = first[(at + 1)..].Trim();
            }
            else if (!string.IsNullOrWhiteSpace(first))
            {
                server = first;
            }
        }

        return (server, port);
    }

    public List<LicenseEnvItem> ReadLocalEnvironment()
    {
        string[] names =
        {
            "AVEVA_LICENSE_SERVER_LIST",
            "AVEVA_LICENSE_FILE",
            "CADCENTRE_LICENSE_FILE",
            "LSHOST",
            "LSFORCEHOST",
        };

        var items = new List<LicenseEnvItem>(names.Length);
        foreach (string name in names)
        {
            string? procVal = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process);
            string? userVal = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
            string? machVal = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);

            string scope = !string.IsNullOrWhiteSpace(userVal) ? "User"
                : !string.IsNullOrWhiteSpace(machVal) ? "Machine"
                : !string.IsNullOrWhiteSpace(procVal) ? "Process"
                : "Unset";

            string val = !string.IsNullOrWhiteSpace(procVal) ? procVal
                : !string.IsNullOrWhiteSpace(userVal) ? userVal
                : machVal ?? string.Empty;

            items.Add(new LicenseEnvItem
            {
                Name = name,
                Value = val,
                Scope = scope,
            });
        }
        return items;
    }

    public async Task<LicenseSnapshot> QueryAsync(string server, int port, int timeoutSeconds = 5, bool includeClients = true, CancellationToken ct = default)
    {
        string exePath = EnsureProbeExtracted();

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--server \"{server}\" --port {port} --timeout {timeoutSeconds} {(includeClients ? "--clients" : "--no-clients")}",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SEP.LicenseProbe.exe.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, timeoutSeconds + 8)));

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        string stderr = (await stderrTask.ConfigureAwait(false)).Trim();

        if (string.IsNullOrWhiteSpace(stdout))
        {
            return new LicenseSnapshot
            {
                Ok = false,
                Server = server,
                Port = port,
                RulesPort = port + 1,
                Error = string.IsNullOrWhiteSpace(stderr) ? $"Probe exited with code {proc.ExitCode} and no output." : stderr,
                QueriedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK"),
            };
        }

        var snapshot = JsonSerializer.Deserialize<LicenseSnapshot>(stdout) ?? new LicenseSnapshot
        {
            Ok = false,
            Server = server,
            Port = port,
            RulesPort = port + 1,
            Error = "Failed to parse license probe response.",
        };

        foreach (var feat in snapshot.Features)
        {
            foreach (var client in feat.Clients)
                client.FeatureName = feat.Feature;
        }

        return snapshot;
    }

    private string EnsureProbeExtracted()
    {
        if (_probeExePath != null && File.Exists(_probeExePath))
            return _probeExePath;

        lock (ExtractGate)
        {
            if (_probeExePath != null && File.Exists(_probeExePath))
                return _probeExePath;

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SEP",
                "license-probe");
            Directory.CreateDirectory(dir);

            string exeTarget = Path.Combine(dir, "SEP.LicenseProbe.exe");
            string dllTarget = Path.Combine(dir, "lsapiw32.dll");

            ExtractResourceIfChanged(ProbeExeResource, exeTarget);
            ExtractResourceIfChanged(ProbeDllResource, dllTarget);

            _probeExePath = exeTarget;
            return exeTarget;
        }
    }

    private static void ExtractResourceIfChanged(string resourceName, string targetPath)
    {
        var asm = typeof(LicenseService).Assembly;
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            // Dev fallback when running unpacked without embedded resources
            string? fallback = FindDevFallback(resourceName);
            if (fallback != null && File.Exists(fallback))
            {
                CopyIfSizeDiffers(fallback, targetPath);
                return;
            }
            throw new FileNotFoundException($"Embedded resource '{resourceName}' is missing from SEP.");
        }

        if (File.Exists(targetPath) && new FileInfo(targetPath).Length == stream.Length)
            return;

        string tmp = targetPath + ".tmp";
        using (var fs = File.Create(tmp))
            stream.CopyTo(fs);
        File.Move(tmp, targetPath, overwrite: true);
    }

    private static void CopyIfSizeDiffers(string source, string target)
    {
        var srcInfo = new FileInfo(source);
        if (File.Exists(target) && new FileInfo(target).Length == srcInfo.Length)
            return;
        File.Copy(source, target, overwrite: true);
    }

    private static string? FindDevFallback(string fileName)
    {
        string baseDir = AppContext.BaseDirectory;
        string candidate1 = Path.Combine(baseDir, fileName);
        if (File.Exists(candidate1)) return candidate1;
        string candidate2 = Path.Combine(baseDir, "license-probe", fileName);
        if (File.Exists(candidate2)) return candidate2;
        return null;
    }

    private static string? ReadEnvValue(string name)
    {
        return Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process)
            ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)
            ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
    }
}
