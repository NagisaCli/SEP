using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SEP.App.Models;

public sealed record ProductDefinition(string Id, string Label, string ProductCode, string Initializer);
public sealed record ModuleDefinition(string Id, string ProductId, string Label, string Executable,
    int Number, string NativeName, bool RequiresMdb = true);

public sealed record ModuleRoute(ProductDefinition Product, ModuleDefinition Module, string Root)
{
    public string ExecutablePath => Path.Combine(Root, Module.Executable);
    public string InitializerPath => Path.Combine(Root, Product.Initializer);
    // UI bindings must never probe a disk or network path.
    public bool IsAvailable => !string.IsNullOrWhiteSpace(Root);
    public string Display => Product.Label + " / " + Module.Label;
    public string Detail => ExecutablePath + Environment.NewLine + InitializerPath;
    public override string ToString() => Display;
}

/// <summary>In-memory sign-in only. Deliberately has no generated record ToString containing a password.</summary>
public sealed class LaunchSignIn
{
    public string User { get; init; } = "";
    public string Password { get; init; } = "";
    public string Mdb { get; init; } = "";
    public bool Automatic { get; init; }
    public override string ToString() => "Launch sign-in (redacted)";
}

public sealed class SavedLaunchProfile
{
    public string User { get; set; } = "";
    public string Mdb { get; set; } = "";
    public bool Automatic { get; set; }
    public string? PasswordDpapi { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class ModuleConfiguration
{
    public int Version { get; set; } = 1;
    public Dictionary<string, string> ProductRoots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class LaunchProfiles
{
    public int Version { get; set; } = 1;
    public Dictionary<string, string> PreferredModules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SavedLaunchProfile> SignIns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}
