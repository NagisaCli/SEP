using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SEP.App.Models;

namespace SEP.App.Services;

/// <summary>Exact script/module bindings; saved passwords belong only to the current Windows user.</summary>
public sealed class LaunchProfileStore
{
    private readonly string _path;
    private readonly LaunchProfiles _data;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SEP.LaunchCredentials.v1");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string ScriptKey(string script) => Path.GetFullPath(script).TrimEnd('\\').ToUpperInvariant();
    private static string Key(string script, string module) => ScriptKey(script) + "|" + module.ToLowerInvariant();

    public LaunchProfileStore(SepDataStore store)
    {
        _path = Path.Combine(store.DataDir, "sep_launch_profiles.json");
        _data = File.Exists(_path) ? JsonSerializer.Deserialize<LaunchProfiles>(File.ReadAllText(_path))
            ?? throw new InvalidDataException("Invalid launch profiles.") : new();
        _data.PreferredModules = new(_data.PreferredModules, StringComparer.OrdinalIgnoreCase);
        _data.SignIns = new(_data.SignIns, StringComparer.OrdinalIgnoreCase);
    }

    public string PreferredModule(string script) => _data.PreferredModules.GetValueOrDefault(ScriptKey(script)) ?? "monitor";
    public string? SavedPreferredModule(string script) => _data.PreferredModules.GetValueOrDefault(ScriptKey(script));
    public bool HasSignIn(string script, string module) => _data.SignIns.ContainsKey(Key(script, module));
    public LaunchSignIn? Get(string script, string module)
    {
        if (!_data.SignIns.TryGetValue(Key(script, module), out var entry)) return null;
        string password = "";
        if (entry.PasswordDpapi != null)
        {
            try { password = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(entry.PasswordDpapi), Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }
            catch (FormatException) { return null; }
        }
        return new() { User = entry.User, Password = password, Mdb = entry.Mdb, Automatic = entry.Automatic };
    }

    public void Save(string script, string module, LaunchSignIn signIn, bool remember)
    {
        _data.PreferredModules[ScriptKey(script)] = module;
        string key = Key(script, module);
        if (remember)
        {
            string protectedPassword = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(signIn.Password), Entropy, DataProtectionScope.CurrentUser));
            _data.SignIns[key] = new() { User = signIn.User, Mdb = signIn.Mdb, Automatic = signIn.Automatic, PasswordDpapi = protectedPassword };
        }
        else _data.SignIns.Remove(key);
        Write();
    }

    public void Forget(string script, string module)
    {
        _data.SignIns.Remove(Key(script, module));
        Write();
    }
    private void Write()
    {
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_data, JsonOptions));
        File.Move(_path + ".tmp", _path, true);
    }
}
