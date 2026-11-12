# Module inventory and unified launch design

Status: local inventory and architecture review, 2026-11-10. No release replacement is part of this review.
Implementation and release acceptance are tracked in [Module launch 3.2](MODULE_LAUNCH_3.2.0.md).

## Management scope

Manage E3D, Administration, Engineering and Diagrams in the same SEP project-environment system. Each product
retains its own executable, product identifier, initializer and application paths. Project registrations and
their shared-library bindings use one common management interface with product-specific launch adapters.
PDMS is explicitly excluded from this system: do not add PDMS launch profiles, import its projects or modify
its environment files. Its presence in the machine inventory is informational only.

## Installed entry points

The configured E3D root is `D:\AVEVA\Everything3D3.1` (registered version 3.1.11). Administration is a separate
product at `D:\AVEVA_ADMIN` (registered version 2.1.0.0). File presence, executable version information,
installed option constructors and native PML sources were inspected without executing module entry points.

| Module | Native ID | Executable | Product initialization | Evidence |
|---|---:|---|---|---|
| Monitor | 0 | E3D root / `mon.exe` | `launch.init` | MonitorOptions constructor and installed shortcut |
| MODEL / Design | 78 | E3D root / `des.exe` | `launch.init` | DesignOptions constructor; running Design process |
| DRAW | 40 | E3D root / `draw.exe` | `launch.init` | StarDraftOptions constructor |
| PARAGON / Catalogue | 81 | E3D root / `cata.exe` | `launch.init` | ParagonOptions constructor; running Paragon process |
| PROPCON | 27 | E3D root / `cata.exe` | `launch.init` | Explicit module-27 branch in ParagonOptions |
| SPECON | 17 | E3D root / `spc.exe` | `launch.init` | SpeconOptions constructor |
| ISODRAFT | 33 | E3D root / `iss.exe` | `launch.init` | IsodraftOptions constructor |
| SPOOLER | 83 | E3D root / `des.exe` | `launch.init` | DesignOptions module-83 branch and installed launch.bat |
| Schematic Model Manager | 97 | E3D root / `smm.exe` | `launch.init` | SmmOptions constructor |
| ADMIN | 1 | Administration root / `adm.exe` | `admin.init` | AdminOptions constructor and admin.init |
| LEXICON | 68 | Administration root / `Lex.exe` | `admin.init` | LexiconOptions constructor and admin.init |

These are 11 logical module routes, using nine executable files across two products. Installed routes do not
certify licenses, project permissions, suitable MDBs or successful fresh interactive startup. Only Design and
Paragon had running-process evidence during this review. An E3D Live source inventory also found installed
application sources, but its discipline/workflow categories are not a licensed-module list.

Equipment, piping, structure, HVAC, cabling and Supports are applications inside MODEL / Design. They should
not be presented as separate executable modules. Application selection can be a later layer of a launch profile.

### Additional installed products and utilities

| Product or utility | Verified entry | Classification |
|---|---|---|
| Engineering 15.6 | `C:\Program Files (x86)\AVEVA\Engineering15.6\mon.exe`, `Engineering.init` | Included in unified project-environment management |
| Diagrams 14.1.3 | `D:\AVEVA\mon.exe`, `diagrams.init` | Included in unified project-environment management |
| Surface Manager | E3D root / `MarSurfaceManager.exe`, `launchSurfaceManager.bat` | Separate utility launch contract |
| IsoDraw | E3D root / `Isd.exe` | Native utility present; startup contract not reviewed |
| Structural detailing | E3D root / `isba.exe` | Native utility present; startup contract not reviewed |

Registry records, existing AVEVA Start-menu shortcuts and actual files were cross-checked. Some older Plant
folders are present without their expected Monitor executable; directory names alone are not an installed route.
PDMS 12.1.4 was observed at `D:\AVEVA\PDMS\mon.exe` and is outside the managed scope by user directive.

Engineering.init sets `AVEVA_PRODUCT=ENGINEERING` and calls its own `evars.init`. diagrams.init sets
`AVEVA_PRODUCT=DIAGRAMS` and calls `D:\AVEVA\evars.init`. Both evars initializers load a project-root
`custom_evars.bat`. Their current project-root handling differs: Engineering supplies an E3D3.1 default only
when `projects_dir` is empty; Diagrams assigns `D:\AVEVA\Projects\` directly. The launch adapter must therefore
apply the selected project environment after product initialization and validate the resulting project paths.

## Current SEP findings

- `E3dLauncherService` resolves project references, rewrites the local managed project block, updates the E3D
  initialization files' `projects_dir`, then starts a shortcut or Monitor. Module selection is not a first-class
  launch parameter.
- The installed legacy E3D `launch.bat` contains ADMIN, LEXICON and Draft branches targeting `adm.exe`, `lex.exe`
  and `dra.exe` in the E3D root, where those files do not exist. It also uses older routing for catalogue tools.
  It must not be treated as an authoritative inventory or blindly exposed as a module picker.
- `E3dAdminBridge.Context` parses only the selected project's script. It does not reuse the full project-reference
  resolver. Administration batch tasks can therefore receive a different project-variable set from model launch.
- `AvevaProcessRunner` currently detects Administration independently and caches one product environment without
  an installation key. A future editable Administration root must invalidate or key that cache.
- A user shortcut preserves normal foreground launch behavior. Existing custom shortcuts must remain available
  as an explicit Monitor route; a module change must not silently reuse a shortcut to another product or module.
- Plugin ribbon/add-in deployment is another module-specific concern. Shared project variables must not imply
  that a Design-only add-in is supported in DRAW, ADMIN or LEXICON.

## Proposed ownership

### Project environment

One project record owns its exact script source, project code, role and referenced source bindings. It remains
independent of the chosen module. Reuse `ProjectDependencyResolver` so automatic native-provider references,
manual nested references, source conflicts and primary-last ordering retain their current semantics.

A resolved environment plan contains source identities, source hashes, library roots, required databases and
the resulting project variable assignments. The same resolution service must serve interactive E3D modules,
ADMIN batch operations, Engineering and Diagrams. Separate shared project registrations from product runtime
variables: `AVEVA_PRODUCT`, executable paths, `PMLUI`, `PMLLIB` and product initialization remain owned by the
selected product adapter. Product-specific project assignments can override the common project registration
explicitly; do not copy E3D application paths into Engineering or Diagrams. Project/MDB compatibility is checked
for the selected product rather than assumed from a shared project code. Resolving a plan performs no database
modification and writes no global initialization file.

### Product and module registry

Store module profiles separately from project metadata, for example in `e3d_modules.json`:

```json
{
  "version": 1,
  "default_module": "monitor",
  "products": [
    {"id": "e3d-3.1", "root": "D:\\AVEVA\\Everything3D3.1", "init_file": "launch.init"},
    {"id": "administration-2.1", "root": "D:\\AVEVA_ADMIN", "init_file": "admin.init"},
    {"id": "engineering-15.6", "root": "C:\\Program Files (x86)\\AVEVA\\Engineering15.6", "init_file": "Engineering.init", "product_code": "ENGINEERING"},
    {"id": "diagrams-14.1.3", "root": "D:\\AVEVA", "init_file": "diagrams.init", "product_code": "DIAGRAMS"}
  ],
  "modules": [
    {"id": "design", "product_id": "e3d-3.1", "executable": "des.exe", "native_id": 78, "native_name": "Design"},
    {"id": "draw", "product_id": "e3d-3.1", "executable": "draw.exe", "native_id": 40, "native_name": "Draw"},
    {"id": "admin", "product_id": "administration-2.1", "executable": "adm.exe", "native_id": 1, "native_name": "Admin"},
    {"id": "engineering-monitor", "product_id": "engineering-15.6", "executable": "mon.exe"},
    {"id": "diagrams-monitor", "product_id": "diagrams-14.1.3", "executable": "mon.exe"}
  ]
}
```

Detection should prefer configured roots, installed-product records and validated local files. Readiness states
should distinguish missing executable, missing initializer, installed entry and native-tested entry. License
status remains unknown until a native launch establishes it. Engineering and Diagrams use the same management
page and project-reference resolver while retaining their own initializers and compatibility checks. Default
detection must not register PDMS as a managed product.

### Launch profile

A launch profile combines project or project set, module ID, optional MDB and login preference. A project can
remember a preferred module, while **Open with...** selects a one-time override. This adds no second copy of its
project variables or references. Monitor remains the migration default.

Interactive ADMIN and background ADMIN tasks share the same Administration root and resolved project environment.
They remain distinct actions: opening ADMIN shows native login; existing credential storage serves authorized
batch tasks. No password belongs in module definitions, preview files, logs or an unencrypted launch profile.

## Unified interfaces

| Interface | Responsibility |
|---|---|
| `IModuleCatalog` | Detect and validate product/module routes; manage configured paths and native-test status |
| `IProjectEnvironmentService` | Resolve common project registrations and references, then explicit product-specific project assignments into an immutable plan |
| `ILaunchPlanService` | Combine environment plan, product/module profile and optional MDB; validate product compatibility and produce a launch preview |
| `ILaunchExecutor` | Start exactly the reviewed route with its scoped initialization; record PID and sanitized diagnostics |
| `IAdminContextFactory` | Adapt the same environment plan and Administration profile for existing batch administration services |

The target launch flow is:

1. Choose the project or saved project set.
2. Resolve and preflight its shared-library references once.
3. Choose the module or use the project's preferred module.
4. Validate the executable, initializer and database requirements for that route.
5. Create a process-scoped environment and initializer from the selected product baseline plus the resolved
   project assignments. Verify native initialization order so the baseline cannot overwrite the selected plan.
6. Start that process and record the selected module, source hashes and sanitized result.

Private launch initialization is the preferred target. The native `.init` parser and `cmd.exe` do not support
identical syntax, so the existing native-compatible project-environment checks must be extended before replacing
the current global managed-block path. Do not merely change `FileName` while retaining Monitor's initializer.
Overlapping launches also need independent plans so a second project's selection cannot change the first launch.

## User interface

- Project cards and My Projects rows: **Open with...** and **Default module**.
- Unified **Launch & Environment** management: **Modules**, **Project environments**, **Launch profiles**.
- Modules: detected product, executable, initializer, native ID, installed/native-tested state and path override.
- Product selection includes E3D, Administration, Engineering and Diagrams; PDMS has no managed entry.
- Project environments: existing primary script and multiple library references, with resolved-variable preview.
- Project environments show shared assignments and explicit product overrides without duplicating source bindings.
- Launch preview: primary project, libraries, selected module, initializer, optional MDB and source conflicts.
- ADMIN page: show the same selected Administration profile and project-environment plan used by interactive launch.

## Implementation and acceptance sequence

1. Add a registry and read-only detection for E3D, Administration, Engineering and Diagrams; retain the current
   E3D Monitor default and existing saved data. Exclude PDMS.
2. Extract the project-environment resolver and reuse it in ADMIN context creation and the Engineering/Diagrams adapters.
3. Add immutable launch plans and scoped initialization, with actual cmd/native-parser fixture checks.
4. Add module selection and per-project defaults to all single/group/library launch paths.
5. Verify missing routes fail before environment mutation, exact source conflicts stay blocked, ADMIN references
   match interactive references, custom shortcut selection is explicit, and concurrent launches remain isolated.
   Verify Engineering and Diagrams retain their own product/runtime paths after common project registration;
   cover the different `projects_dir` initialization rules and confirm PDMS is absent from managed profiles.
6. Publish only after offline checks pass; validate fresh Monitor, MODEL, DRAW, PARAGON, ADMIN and LEXICON startup
   plus Engineering and Diagrams separately, including project/library visibility and native login. No Save Work
   is needed for startup acceptance.

The existing installed SEP remains version 3.1.0 during this inventory/design step. No running E3D session was
restarted, no project database was changed, and none of the additional module routes was launched for this review.
