# SEP 3.2.0: projects, modules and direct sign-in

## Workflow

Click **Launch** on the sidebar or a project card. Choose the project and **Product / module**, then launch.
Groups, selected projects, whole libraries and **All my projects** open the same picker. For a project set,
choose the primary project used for native login; the remaining selected projects and their referenced libraries
are registered in the same private environment. Whole-library launch prefers business projects, using their
explicit references for shared libraries; a library containing only shared sources remains launchable.

Choose **Sign in automatically**, enter the project username and password, and choose an MDB for modules that
require one. **Load MDB list** explicitly reads native ADMIN metadata. It uses the saved exact-source ADMIN
profile, then the existing administrator credential store. When an Administration route is selected, an entered
Administration credential can be used for that request. A normal MODEL login is never treated as an administrator.

**Save profile** remembers the preferred module. **Remember sign-in** also saves its username, MDB and password;
the password is protected by Windows DPAPI for the current Windows user. Bindings include the exact project
script path and module, preventing same-code local/server projects from sharing a login inadvertently.
**Forget sign-in**, or saving/launching with Remember unchecked, removes that source/module's saved credential.
Passwords protected on another Windows account or machine must be entered again.

Native direct sign-in parameters are supported by all four inspected product startup parsers. Valid project,
account, MDB and permissions can bypass the product login page. License failures, invalid accounts, incompatible
MDBs or additional product authentication can still require native interaction. Passwords are passed in native
process arguments; SEP does not put them in its logs, initialization snapshots or plan files.
The installed E3D `OpenProjectImpl` control flow also confirms that a complete project/username/password tuple
skips `ModuleLogin` and calls `DatabaseService.OpenProject` directly. This is static native-code evidence, not
a successful real-account authentication test.

## Managed products and routes

| Product | Routes |
|---|---|
| E3D | Monitor, MODEL, DRAW, PARAGON, PROPCON, SPECON, ISODRAFT, SPOOLER, Schematic Model Manager |
| Administration | ADMIN, LEXICON |
| Engineering | Engineering / Tags, Configuration, Monitor, Schematic Model Manager |
| Diagrams | Diagrams, Monitor, Schematic Model Manager |

There are 18 routes across four products. Their paths are detected from existing SEP settings, local installed
product records and validated files. **Module paths...** provides explicit root overrides. PDMS is excluded.
Installed status means the executable and initialization files exist; it does not certify module licensing.

## Environment and administration

`ProjectEnvironmentService` resolves exact-source references, validates system databases, hashes source scripts
and collects project-prefixed variable assignments. Unresolved tokens and conflicting source assignments stop
launch before a startup snapshot is written. Product runtime variables such as PMLUI and PMLLIB remain owned
by the selected product. Variable previews expose the resolved registrations and identify product-owned keys.

Each launch gets its own folder under `%APPDATA%\SEP\launch_sessions` (the portable data folder in portable mode).
It contains a copy of the product entry initializer, a private evars initializer, its generated project assignments
and a credential-free plan. The private initialization chain redirects project registration to that launch only.
Inherited project registrations are cleared in the child environment, leaving the parent process unchanged.
E3D's managed plugin block is included for E3D routes only. Snapshots remain available for native module switches.

ADMIN batch operations use the same complete reference plan and selected Administration root. Saved ADMIN
launch credentials take precedence over the legacy code-based credential store; explicit verification credentials
take precedence over both. Reference discovery deliberately reads the primary source alone, so an unresolved
saved dependency cannot prevent repairing its reference bindings. Product environments in the ADMIN runner are
cached by installation path rather than in one shared slot.

The explicit Monitor-only compatibility action retains existing shortcut behavior. The switch-only compatibility
API and its rollback checks remain available, while normal interactive launch uses private snapshots.

Configuration files:

- `e3d_modules.json`: four product-root overrides.
- `sep_launch_profiles.json`: exact-source preferred modules and DPAPI-protected sign-in profiles.
- Existing project metadata and references remain in `e3d_projects.json`.
- Existing administrator credentials remain readable in `sep_admin_creds.json`.

## Validation

- 179 isolated module-launch checks, including all 18 routes, project sets, source/module credential isolation,
  DPAPI round-trip, failed process creation, parent-environment preservation, private snapshots, ADMIN precedence
  and WPF rendering of launch, project-set and module-path dialogs.
- 38 actual installed-route and DPH environment checks. DPH resolves BZT, ACP and MFL; all 18 native product
  entry/evars pairs generate private startup plans without changing installed files.
- 32 installed native startup-parser checks using synthetic values only. E3D, Engineering and Diagrams use the
  x86 helper; Administration uses an independently rebuilt x64 helper. No StartCoreModule or login API is called.
- Existing 62 environment, 26 reference, 8 isolated compatibility-launch and 28 plugin-panel checks are retained.

These 373 checks distinguish code, native argument parsing and installed-file evidence from fresh interactive
authentication. No real account was used for login acceptance and no running E3D session was restarted. Native
first-login acceptance remains a separate check for the user's selected project, account, module and MDB.

Commands:

```powershell
dotnet run --project tests/SEP.ModuleLaunch.Checks -c Release -- --render
dotnet run --project tests/SEP.ModuleLaunch.Checks -c Release -- --installed
dotnet build tests/SEP.NativeLogin.Checks -c Release
# Run the x86 helper once for each x86 product root and product code.
# Administration needs a separate x64 Rebuild with its own intermediate/output directories.
```
