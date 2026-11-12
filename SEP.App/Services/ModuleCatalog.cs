using Microsoft.Win32;
using System.IO;
using SEP.App.Models;
using System.Text.Json;

namespace SEP.App.Services;

/// <summary>Product-owned startup routes. PDMS is intentionally outside this registry.</summary>
public sealed class ModuleCatalog
{
    public static readonly IReadOnlyList<ProductDefinition> Products = new ProductDefinition[]
    {
        new("e3d", "E3D 3.1", "E3D", "launch.init"),
        new("admin", "Administration", "ADMIN", "admin.init"),
        new("engineering", "Engineering", "ENGINEERING", "Engineering.init"),
        new("diagrams", "Diagrams", "DIAGRAMS", "diagrams.init"),
    };
    public static readonly IReadOnlyList<ModuleDefinition> Modules = new ModuleDefinition[]
    {
        new("monitor", "e3d", "Monitor", "mon.exe", 0, "Monitor", false),
        new("design", "e3d", "MODEL", "des.exe", 78, "Design"),
        new("draw", "e3d", "DRAW", "draw.exe", 40, "Draw"),
        new("paragon", "e3d", "PARAGON / Catalogue", "cata.exe", 81, "Paragon"),
        new("propcon", "e3d", "PROPCON", "cata.exe", 27, "Propcon"),
        new("specon", "e3d", "SPECON", "spc.exe", 17, "Specon"),
        new("isodraft", "e3d", "ISODRAFT", "iss.exe", 33, "Isodraft"),
        new("spooler", "e3d", "SPOOLER", "des.exe", 83, "Spooler"),
        new("smm", "e3d", "Schematic Model Manager", "smm.exe", 97, "SchematicModelManager"),
        new("admin", "admin", "ADMIN", "adm.exe", 1, "Admin", false),
        new("lexicon", "admin", "LEXICON", "Lex.exe", 68, "Lexicon", false),
        new("engineering", "engineering", "Engineering / Tags", "tags.exe", 99, "Tags"),
        new("engineering-config", "engineering", "Configuration", "engconfig.exe", 107, "Configuration"),
        new("engineering-monitor", "engineering", "Monitor", "mon.exe", 0, "Monitor", false),
        new("engineering-smm", "engineering", "Schematic Model Manager", "smm.exe", 97, "SchematicModelManager"),
        new("diagrams", "diagrams", "Diagrams", "diagrams.exe", 98, "Diagrams"),
        new("diagrams-monitor", "diagrams", "Monitor", "mon.exe", 0, "Monitor", false),
        new("diagrams-smm", "diagrams", "Schematic Model Manager", "smm.exe", 97, "SchematicModelManager"),
    };

    private readonly IProjectCatalog _catalog;
    private readonly string _path;
    private ModuleConfiguration _configuration;
    private readonly Dictionary<string, string> _rootCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ModuleCatalog(IProjectCatalog catalog, SepDataStore store)
    {
        _catalog = catalog;
        _path = Path.Combine(store.DataDir, "e3d_modules.json");
        _configuration = File.Exists(_path)
            ? JsonSerializer.Deserialize<ModuleConfiguration>(File.ReadAllText(_path)) ?? throw new InvalidDataException("Invalid module configuration.")
            : new();
        _configuration.ProductRoots = new(_configuration.ProductRoots, StringComparer.OrdinalIgnoreCase);
    }

    public string Root(string productId)
    {
        if (_rootCache.TryGetValue(productId, out string? cached)) return cached;
        return _rootCache[productId] = DetectRoot(productId);
    }

    private string DetectRoot(string productId)
    {
        if (_configuration.ProductRoots.TryGetValue(productId, out string? configured) && !string.IsNullOrWhiteSpace(configured))
            return configured.Trim().TrimEnd('\\', '/');
        if (productId == "e3d") return E3dLocator.InstallDirOrDefault(_catalog.Paths.InstallDir);
        if (productId == "admin")
        {
            string? environment = Environment.GetEnvironmentVariable("AVEVA_ADMIN_DIR");
            if (!string.IsNullOrWhiteSpace(environment)) return environment;
        }
        string pattern = productId switch { "admin" => "Administration", "engineering" => "Engineering", "diagrams" => "Diagrams", _ => throw new ArgumentException("Unknown product.") };
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var uninstall = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall == null) continue;
            foreach (string key in uninstall.GetSubKeyNames())
            {
                using var entry = uninstall.OpenSubKey(key);
                string name = entry?.GetValue("DisplayName") as string ?? "";
                string location = entry?.GetValue("InstallLocation") as string ?? "";
                if (name.Contains("AVEVA", StringComparison.OrdinalIgnoreCase) && name.Contains(pattern, StringComparison.OrdinalIgnoreCase)
                    && Path.IsPathFullyQualified(location)) return location.TrimEnd('\\', '/');
            }
        }
        return productId switch
        {
            "admin" => Path.Combine(Path.GetPathRoot(Root("e3d")) ?? @"D:\", "AVEVA_ADMIN"),
            "engineering" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"AVEVA\Engineering15.6"),
            _ => E3dLocator.AvevaRoot(Root("e3d")) ?? @"D:\AVEVA",
        };
    }

    public IReadOnlyList<ModuleRoute> Routes()
    {
        var roots = Products.ToDictionary(product => product.Id, product => Root(product.Id));
        return Modules.Select(module => new ModuleRoute(Products.Single(product => product.Id == module.ProductId),
            module, roots[module.ProductId])).ToList();
    }
    public ModuleRoute Route(string id) => Routes().SingleOrDefault(route => route.Module.Id == id)
        ?? throw new InvalidOperationException("The selected module is not managed by SEP.");

    public void SaveRoots(IReadOnlyDictionary<string, string> roots)
    {
        foreach (var (id, root) in roots)
        {
            if (!Products.Any(product => product.Id == id)) throw new ArgumentException("Unknown product.");
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new ArgumentException("Product roots must be absolute folders.");
        }
        var next = new ModuleConfiguration { Version = _configuration.Version, Extra = _configuration.Extra,
            ProductRoots = new(roots, StringComparer.OrdinalIgnoreCase) };
        string json = JsonSerializer.Serialize(next, JsonOptions);
        File.WriteAllText(_path + ".tmp", json);
        File.Move(_path + ".tmp", _path, true);
        _configuration = next;
        _rootCache.Clear();
    }
}
