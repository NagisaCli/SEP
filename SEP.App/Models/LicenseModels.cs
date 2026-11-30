using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace SEP.App.Models;

public sealed class LicenseSnapshot
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("server")] public string Server { get; set; } = string.Empty;
    [JsonPropertyName("port")] public int Port { get; set; } = 4545;
    [JsonPropertyName("rms_latency_ms")] public int RmsLatencyMs { get; set; }
    [JsonPropertyName("rules_port")] public int RulesPort { get; set; } = 4546;
    [JsonPropertyName("rules_port_open")] public bool RulesPortOpen { get; set; }
    [JsonPropertyName("rules_latency_ms")] public int RulesLatencyMs { get; set; }
    [JsonPropertyName("rms_version")] public string RmsVersion { get; set; } = string.Empty;
    [JsonPropertyName("queried_at")] public string QueriedAt { get; set; } = string.Empty;
    [JsonPropertyName("total_features")] public int TotalFeatures { get; set; }
    [JsonPropertyName("error_code")] public int ErrorCode { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
    [JsonPropertyName("features")] public List<LicenseFeatureItem> Features { get; set; } = new();
}

public sealed class LicenseFeatureItem
{
    private static readonly Dictionary<string, (string DisplayName, string Board, string Purpose)> KnownModules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AVEVA201"] = ("E3D Design (Model)", "E3D & Design", "Primary AVEVA E3D 3D plant modeling & design seat (equipment, piping, structure, draw); linked to SPG_E3D_MIGRATION."),
        ["SPG_E3D_MIGRATION"] = ("E3D Core Suite", "E3D & Design", "Parent entitlement suite for E3D migration/core seats; automatically checked out alongside AVEVA201."),
        ["DESIGN-PLATFORM"] = ("Design Platform", "E3D & Design", "Shared AVEVA 3D design platform base license for model/workspace access."),
        ["DESI-DB-RO-ACCESS"] = ("Design DB Read-Only", "E3D & Design", "Read-only access to E3D/PDMS Design Dabacon databases (review, query, reporting)."),
        ["DESI-PIPEFAB"] = ("Pipe Fabrication / Spooler", "E3D & Design", "Pipe spooling, fabrication deliverables, and workshop drawing generation."),
        ["ISODRAW"] = ("Isodraft & Draw", "E3D & Design", "Automated piping isometric generation (Isodraft) and 2D engineering drawing extraction (Draw)."),
        ["DIAGRAMS"] = ("AVEVA Diagrams", "Schematics & Engineering", "2D process/utility schematics, PFD, and HVAC/piping diagram authoring."),
        ["PID-MANAGER"] = ("P&ID Manager", "Schematics & Engineering", "P&ID data management, tag synchronization, and schematic-to-3D integration."),
        ["SCHE-DB-ACCESS"] = ("Schematics DB Access", "Schematics & Engineering", "Read/write access to AVEVA Schematics databases (Diagrams & P&ID)."),
        ["ENGI-DB-RO-ACCESS"] = ("Engineering DB Read-Only", "Schematics & Engineering", "Read-only access to AVEVA Engineering tag/datasheet databases."),
        ["PACK-ELECTRICAL"] = ("Electrical Suite", "Electrical", "Parent entitlement package for AVEVA Electrical discipline modules (CALC/DES/ENG/WIRE)."),
        ["ELEC-CALC"] = ("Electrical Calculations", "Electrical", "Cable sizing, load calculation, and electrical engineering analysis."),
        ["ELEC-DES"] = ("Electrical Design", "Electrical", "Electrical single-line diagrams, schematics, and equipment layout design."),
        ["ELEC-ENG"] = ("Electrical Engineering", "Electrical", "Electrical tag register, motor/load lists, and engineering datasheets."),
        ["ELEC-WIRE"] = ("Electrical Wiring", "Electrical", "Terminal strips, cable schedules, marshalling, and wiring diagrams."),
        ["PACK-INSTRUMENTATION"] = ("Instrumentation Suite", "Instrumentation", "Parent entitlement package for AVEVA Instrumentation discipline modules (DES/ENG/WIRE)."),
        ["INST-DES"] = ("Instrumentation Design", "Instrumentation", "Loop drawings, hook-up drawings, and instrumentation design deliverables."),
        ["INST-ENG"] = ("Instrumentation Engineering", "Instrumentation", "Instrument index, process datasheets, and I/O engineering management."),
        ["INST-WIRE"] = ("Instrumentation Wiring", "Instrumentation", "Instrument loop wiring, junction boxes, marshalling cabinets, and cable schedules."),
        ["ARMS_ID"] = ("ALS Server Identity", "AVEVA Core", "AVEVA Licensing System (ALS / RMS) internal server identity token (unlimited)."),
        ["AVEVA_DLS"] = ("AVEVA License Service", "AVEVA Core", "AVEVA Distributed/Desktop License Service core runtime token (unlimited)."),
        ["AVEVA206"] = ("AVEVA Module 206", "AVEVA Core", "AVEVA internal product feature code 206 (exact product mapping defined in ALS Entitlement XML)."),
        ["AVEVA231"] = ("AVEVA Shared Service 231", "AVEVA Core", "AVEVA shared runtime/component feature code 231 (unlimited; checked out by active client sessions)."),
        ["AVEVA232"] = ("AVEVA Shared Service 232", "AVEVA Core", "AVEVA shared runtime/component feature code 232 (unlimited; checked out by active client sessions)."),
        ["AVEVA234"] = ("AVEVA Module 234", "AVEVA Core", "AVEVA internal product feature code 234 (exact product mapping defined in ALS Entitlement XML)."),
        ["AVEVA277"] = ("AVEVA Module 277", "AVEVA Core", "AVEVA internal product feature code 277 (exact product mapping defined in ALS Entitlement XML)."),
        ["AVEVA297"] = ("AVEVA Module 297", "AVEVA Core", "AVEVA internal product feature code 297 (exact product mapping defined in ALS Entitlement XML)."),
        ["AVEVA319"] = ("AVEVA Module 319", "AVEVA Core", "AVEVA internal product feature code 319 (exact product mapping defined in ALS Entitlement XML)."),
    };

    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("feature")] public string Feature { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("license_type")] public string LicenseType { get; set; } = "Normal";
    [JsonPropertyName("trial_days")] public int TrialDays { get; set; }
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("in_use")] public int InUse { get; set; }
    [JsonPropertyName("reserved")] public int Reserved { get; set; }
    [JsonPropertyName("start_date")] public string StartDate { get; set; } = string.Empty;
    [JsonPropertyName("expires")] public string Expires { get; set; } = "Permanent";
    [JsonPropertyName("is_permanent")] public bool IsPermanent { get; set; }
    [JsonPropertyName("parent_feature")] public string ParentFeature { get; set; } = string.Empty;
    [JsonPropertyName("vendor_info")] public string VendorInfo { get; set; } = string.Empty;
    [JsonPropertyName("clients")] public List<LicenseClientItem> Clients { get; set; } = new();

    [JsonIgnore]
    public string DisplayName => KnownModules.TryGetValue(Feature, out var info) ? info.DisplayName : Feature;

    [JsonIgnore]
    public string Purpose => KnownModules.TryGetValue(Feature, out var info)
        ? info.Purpose
        : "AVEVA Licensing System entitlement feature.";

    [JsonIgnore]
    public string Category
    {
        get
        {
            if (KnownModules.TryGetValue(Feature, out var info)) return info.Board;
            string f = Feature.ToUpperInvariant();
            if (f.StartsWith("ELEC-") || f == "PACK-ELECTRICAL") return "Electrical";
            if (f.StartsWith("INST-") || f == "PACK-INSTRUMENTATION") return "Instrumentation";
            if (f.Contains("DIAGRAM") || f.Contains("PID") || f.StartsWith("SCHE-") || f.StartsWith("ENGI-")) return "Schematics & Engineering";
            if (f.Contains("E3D") || f.StartsWith("DESI") || f.StartsWith("DESIGN") || f.Contains("ISO")) return "E3D & Design";
            return "AVEVA Core";
        }
    }

    [JsonIgnore] public bool IsUnlimited => Total >= 99999;
    [JsonIgnore] public bool HasInUse => InUse > 0;
    [JsonIgnore] public bool HasParent => !string.IsNullOrWhiteSpace(ParentFeature);
    [JsonIgnore] public bool HasVendorInfo => !string.IsNullOrWhiteSpace(VendorInfo);
    [JsonIgnore] public string SeatSummary => IsUnlimited ? $"{InUse} / Unlimited" : $"{InUse} / {Total}";
    [JsonIgnore] public int AvailableSeats => IsUnlimited ? 99999 : Math.Max(0, Total - InUse);
    [JsonIgnore] public string AvailableText => IsUnlimited ? "Unlimited" : AvailableSeats.ToString();
    [JsonIgnore] public string ExpiryLabel => IsPermanent ? "Permanent" : Expires;

    [JsonIgnore]
    public string ActiveUsersPreview
    {
        get
        {
            if (Clients.Count == 0) return string.Empty;
            var users = Clients.Select(c => c.User).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (users.Count == 0) return string.Empty;
            return users.Count <= 3
                ? string.Join(", ", users)
                : $"{string.Join(", ", users.Take(3))} +{users.Count - 3}";
        }
    }

    [JsonIgnore] public bool HasActiveUsersPreview => !string.IsNullOrWhiteSpace(ActiveUsersPreview);

    [JsonIgnore]
    public double UsagePercent
    {
        get
        {
            if (IsUnlimited) return InUse > 0 ? 8.0 : 0.0;
            if (Total <= 0) return 0.0;
            return Math.Min(100.0, Math.Round((double)InUse * 100.0 / Total, 1));
        }
    }

    [JsonIgnore]
    public string UsageLevel
    {
        get
        {
            if (InUse == 0) return "Idle";
            if (!IsUnlimited && Total > 0 && InUse >= Total) return "Full";
            if (!IsUnlimited && Total > 0 && (double)InUse / Total >= 0.75) return "High";
            return "Active";
        }
    }
}

public sealed class LicenseClientItem
{
    [JsonPropertyName("user")] public string User { get; set; } = string.Empty;
    [JsonPropertyName("host")] public string Host { get; set; } = string.Empty;
    [JsonPropertyName("group")] public string Group { get; set; } = string.Empty;
    [JsonPropertyName("display")] public string Display { get; set; } = string.Empty;
    [JsonPropertyName("start_time")] public string StartTime { get; set; } = string.Empty;

    [JsonIgnore] public string FeatureName { get; set; } = string.Empty;
    [JsonIgnore] public string ModuleDisplayName { get; set; } = string.Empty;
    [JsonIgnore] public string BoardName { get; set; } = string.Empty;
    [JsonIgnore] public string Principal => string.IsNullOrWhiteSpace(Host) ? User : $"{User}@{Host}";

    [JsonIgnore]
    public string DurationText
    {
        get
        {
            if (!DateTime.TryParseExact(StartTime, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
                return string.Empty;
            var span = DateTime.Now - dt;
            if (span.TotalMinutes < 1) return "just now";
            if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}m";
            if (span.TotalDays < 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
            return $"{(int)span.TotalDays}d {span.Hours}h";
        }
    }
}

/// <summary>Aggregated live summary for one discipline/module board (e.g., E3D &amp; Design, Electrical).</summary>
public sealed class LicenseBoardSummary
{
    public string Name { get; set; } = string.Empty;
    public int FeatureCount { get; set; }
    public int ActiveFeatureCount { get; set; }
    public int ActiveUsersCount { get; set; }
    public string SeatSummary { get; set; } = "0 / 0";
    /// <summary>Seat use of the board's busiest pool, 0-100, for its gauge.</summary>
    public double UsagePercent { get; set; }
    /// <summary>"Idle" | "Active" | "High" | "Full", as <see cref="LicenseFeatureItem.UsageLevel"/>.</summary>
    public string UsageLevel { get; set; } = "Idle";
    public string ActiveUsersLine { get; set; } = "Idle";
    public bool IsActive => ActiveUsersCount > 0 || ActiveFeatureCount > 0;
    public bool IsSelected { get; set; }
}

/// <summary>Aggregated live presence for one person (user@host) showing all boards and modules they currently hold.</summary>
public sealed class LicenseActiveUserItem
{
    public string User { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public string Principal => string.IsNullOrWhiteSpace(Host) ? User : $"{User}@{Host}";
    public int CheckoutCount { get; set; }
    public string EarliestStart { get; set; } = string.Empty;
    public string DurationText { get; set; } = string.Empty;
    public List<string> Boards { get; set; } = new();
    public List<string> Modules { get; set; } = new();
    public List<LicenseClientItem> Sessions { get; set; } = new();

    public string BoardsSummary => Boards.Count == 0 ? "-" : string.Join(" · ", Boards);
    public string ModulesSummary => Modules.Count == 0 ? "-" : string.Join(", ", Modules);
    public string SessionMeta => string.IsNullOrWhiteSpace(DurationText)
        ? $"{CheckoutCount} checkout(s) · since {EarliestStart}"
        : $"{CheckoutCount} checkout(s) · {DurationText} (since {EarliestStart})";
}

public sealed class LicenseEnvItem
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public bool IsSet => !string.IsNullOrWhiteSpace(Value);
    public string DisplayValue => IsSet ? Value : "(not set)";
}

public sealed class LicenseDiagnosticStep
{
    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    /// <summary>"Ok" | "Warn" | "Fail" | "Idle"</summary>
    public string Status { get; set; } = "Idle";
}

public sealed class LicenseTopologyNode
{
    public string Id { get; set; } = string.Empty;
    /// <summary>0 = Connection/Server, 1 = Suites, 2 = Modules, 3 = Live Users</summary>
    public int Column { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Meta { get; set; } = string.Empty;
    public string BadgeText { get; set; } = string.Empty;
    /// <summary>"Ok" | "Warn" | "Fail" | "Active" | "Idle"</summary>
    public string Tone { get; set; } = "Idle";
    public double? UsagePercent { get; set; }
    public int TotalSeats { get; set; }
    public int InUseSeats { get; set; }
    public string? FilterKey { get; set; }
    /// <summary>Explicit module/seat point chips rendered inside the node (e.g., "E3D Design ×2").</summary>
    public List<string> PointChips { get; set; } = new();
    /// <summary>Detailed multi-line breakdown shown on tooltip / floating inspector card.</summary>
    public string DetailSummary { get; set; } = string.Empty;
    /// <summary>Structured key-value lines for the floating inspector card when clicked.</summary>
    public List<string> DetailLines { get; set; } = new();
}

public sealed class LicenseTopologyEdge
{
    public string FromId { get; set; } = string.Empty;
    public string ToId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int SeatCount { get; set; }
    /// <summary>"Ok" | "Warn" | "Fail" | "Active" | "Idle"</summary>
    public string Tone { get; set; } = "Idle";
}

public sealed class LicenseTopologyGraph
{
    public List<LicenseTopologyNode> Nodes { get; set; } = new();
    public List<LicenseTopologyEdge> Edges { get; set; } = new();
}
