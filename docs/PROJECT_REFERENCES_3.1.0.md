# SEP 3.1.0: project references and plug-in startup

## Project workflow

Each project stores a role and multiple startup references. References bind a project code to an exact registered
script, retaining manual/native provenance and database evidence. Shared sources can serve several projects
without changing group membership. The reference editor supports multiple selection, source search, role
overrides, read-only scanning and source conflict review. Shared libraries have a separate workbench filter;
My Projects shows business projects while retaining the original saved favorites and groups.

All launch paths use the same resolver. It unions dependencies, handles cycles, rejects same-code source
conflicts and unresolved bindings, and verifies required scripts/system databases before changing configuration.
Single-project launch remains recorded as the primary project even when several sources are registered.

Native scanning reads DB registration attributes NAMEDB, TYPEDB, FOREIGN and FILENAME under the TEAM world,
following the installed AVEVA forms. No INCLUDE, EXCLUDE or SAVE command is executed. Native filenames identify
the actual provider; loading that provider does not add unrelated references from its other MDBs. Explicit
project launches and manual nested references inspect their own dependencies.

## Verified initial references

Read-only native scans on 2026-11-10 found:

| Primary | Registered databases | Source projects |
|---|---:|---|
| DPH | 55 | BZT, ACP, MFL |
| SEA | 47 | BAS |
| ACP | 65 | APS |

Sources bind to scripts in the selected server collection. ACP's APS sample relationship is relevant when ACP
is itself a primary project; provider-only loading for DPH does not add APS. Separate inventory attempts for
BZT, MFL and BAS failed with current saved/default administrator credentials. Their use as providers is proved
by the primary DB records; their own inventories were not verified. Roles can be overridden for mixed projects.

## Plug-in corrections

- Visible floating and docked panels refresh readiness every three seconds, clearing stale startup indicators.
- Startup registration has a bounded Starting state. Persistent failures and missing folders remain visible.
- Missing optional diagnostics do not mark a working primary launcher as unloaded; details retain those gaps.
- Manifests preserve native ribbon keys. Macros prefer registered CAF commands, retaining checked-state protection.
- Single-line PML2 expressions use macro-file parsing when native dispatch is unavailable. Native failures are
  never replayed through a fallback. Starting/unloaded single-action tiles open details before execution.
- Logs now capture tile clicks, status transitions, dispatch route and native error codes.

Installed Startup.dll metadata confirms AVEVA creates PMLMacroCommand's native command during construction and
executes it with RunInCurrentScope. That execution scope is retained. The reported first-click invalid-token
error was absent from existing logs and was not reproduced in a fresh native Design session. These are tested
startup/dispatch corrections; native first-click acceptance remains outstanding.

## Validation

- 62 environment checks, including actual cmd.exe expansion and fixture system-database readback.
- 26 graph, source matching, native-output parsing and persistence checks.
- 8 isolated real-launcher checks: DPH with ACP/BZT/MFL; SEA with BAS; primary-last ordering; failed preflight
  preserves configuration. These checks start no E3D process.
- 28 plug-in checks using installed CAF APIs, simulated feedback, late registration, timer shutdown, native
  dispatch, failure non-replay, PML2 detection and theme/layout rendering.
- My Projects links and the DPH selection dialog were visually inspected. Further UI input stopped when the
  computer-use helper reported a missing foreground process ID.

The release changes no native project database or running E3D session. Fresh native Design startup remains the
acceptance check for the reported floating-bar first-click error.

## Installation

SEP 3.1.0 was installed in place and reopened on My Projects. The installed executable matches the repository
and packaged release. The deployed SEP.PluginPanel 1.1.0 assembly matches the release build. Current project
settings, paths, administrator credentials and panel customizations were preserved byte-for-byte during the
final installation. Backups and the deployment record are retained under `dist/backups` and `dist/validation`.
Existing E3D sessions keep their loaded add-in; a new session is required for native first-click acceptance.
