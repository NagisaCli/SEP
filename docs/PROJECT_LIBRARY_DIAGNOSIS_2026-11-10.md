# Project and catalogue loading diagnosis

Observed: 2026-11-10, America/Los_Angeles.

## Result

Two SEP path-handling defects were reproduced. Startup uses the wrong library context, while administrator verification can generate malformed UNC paths. The inspected evidence does not establish a missing AVEVA license or unauthorized catalogue as the cause.

The reported disappearance of DPH itself was not reproduced. Its current environment path is correct. The exact missing-library message from DPH Design startup was not captured, so the failing foreign database dependency remains unverified.

## Scope

Read SEP source, non-secret project settings, project environment scripts, native project-selection PML, and existing logs. Execute inspected batch scripts only in isolated child cmd.exe processes. Compile the existing ProjectEvars parser in memory with an ASCII-compatible file-reading helper and exercise its unchanged parsing logic.

No new native E3D/ADMIN session was launched. No stored passwords were read. No project database, license, persistent startup configuration, or application source was changed. File visibility does not establish native database acceptance, foreign-project mapping, user permissions, or licensing.

## Startup: wrong library context

Configured local root:

    D:\AVEVA\Projects\E3D3.1\

Selected remote root:

    \\192.168.2.250\000e3d\

The current local custom_evars.bat managed block calls remote DPH, MFL, AvevaCatalogue (ACP), and BZT scripts. SEA is in the SEP cache but not in this particular managed block.

SEP.App/Services/E3dLauncherService.cs, lines 88-114 and 339-355: SwitchMultipleProjects sets projects_dir to the local root. WriteManagedBlock emits guarded calls without setting each project's owning library root. SwitchSingle uses the same writer and local root.

The project scripts use different conventions:

    set DPH000=\\192.168.2.250\000e3d\DPH\DPH000
    SET MFL000=%projects_dir%MFL\mfl000
    set ACP000=%projects_dir%AvevaCatalogue\acp000

Actual isolated child-process results:

| Project | Current SEP result | System database exists |
|---|---|---|
| DPH | \\192.168.2.250\000e3d\DPH\DPH000 | Yes |
| MFL | D:\AVEVA\Projects\E3D3.1\MFL\mfl000 | No |
| ACP | D:\AVEVA\Projects\E3D3.1\AvevaCatalogue\acp000 | Yes, a different local copy |

Changing projects_dir only inside the child process to the selected remote root before calling the same scripts gives:

| Project | Correctly scoped result | System database exists |
|---|---|---|
| DPH | \\192.168.2.250\000e3d\DPH\DPH000 | Yes |
| MFL | \\192.168.2.250\000e3d\MFL\mfl000 | Yes |
| ACP | \\192.168.2.250\000e3d\AvevaCatalogue\acp000 | Yes |

This establishes a wrong-root defect. It does not establish that local and remote ACP databases are interchangeable or that all required catalogue databases can be opened natively.

Installed native pmllib/monitor/forms/selectproject.pmlfrm, lines 98-134 and 182-185, attempts to select each project and omits projects with unhandled selection errors from the displayed list. A variable can therefore exist while the project is absent from the login list. This is compatible with the reproduced MFL path failure.

## ACP masking

The remote and local ACP scripts both contain:

    set MASKED_PROJECTS=%MASKED_PROJECTS%;ACP

The child process receives MASKED_PROJECTS=;ACP. ACP is explicitly designated as masked by its own script. Its absence from the ordinary login list alone is not evidence that its catalogue databases are unavailable. No native login-list experiment was performed to isolate masking behavior.

## Administrator verification: missing separator

SEP.App/Services/E3dAdminBridge.cs, lines 24-49, supplies the owning library directory to ProjectEvars.Parse and applies the parsed variables to ADMIN.

SEP.App/Services/ProjectEvars.cs, lines 25-27 and 54-65, removes the root's trailing separator and fails to restore it for a token followed immediately by a folder name. Running that existing parser on the actual scripts produced:

| Project | Parsed database directory | Directory exists |
|---|---|---|
| DPH | \\192.168.2.250\000e3d\DPH\DPH000 | Yes |
| MFL | \\192.168.2.250\000e3dMFL\mfl000 | No |
| ACP | \\192.168.2.250\000e3dAvevaCatalogue\acp000 | No |

The last two values name different nonexistent shares rather than subfolders of 000e3d.

The existing SEP debug log at 04:18:19 reports Failed to open Project ACP. ADMIN/E3dAdmin/Services/AvevaAdminService.cs, lines 390-393, classifies this as a combined wrong-credentials-or-missing-databases error. The demonstrated malformed path invalidates that run as a credential test. Correct credentials and catalogue permissions were not independently tested.

## DPH-specific limits

- DPH is present in the current managed block. These scripts do not add DPH or MFL to MASKED_PROJECTS.
- DPH uses an absolute UNC path, and its dphsys file is visible.
- Native log entries at 04:10-04:13 show Monitor selecting MDB /ZZCJ and switching to Design. D:\AVEVA\USERDATA\session_yhl records PROJNAME DPH. These records do not demonstrate successful Design initialization or complete catalogue availability.
- SEP usage logging observed DPH during those attempts. Opening its system database is separate from opening every foreign catalogue database.
- The exact DPH missing-library dialog/error code and foreign database mapping were unavailable in the inspected logs. A dependency on the wrongly resolved MFL or ACP environment is plausible, but is not a proven native link result.

## Repair direction

1. Resolve each selected project's owning library root. Temporarily set projects_dir with exactly one trailing separator around that script call and restore its previous value afterward. A global hard-coded server root would fail for projects from several libraries.
2. Correct ADMIN directory-token expansion for the separator-free and explicit-separator forms of projects_dir and the batch script directory token. Respect quoted SET syntax.
3. Validate resolved XXX000 paths before classifying a failure as a credential problem. Preserve the native message and error code.
4. After implementing those changes, check DPH and MFL selection in a fresh native Monitor, then open the affected DPH MDB and capture any remaining missing foreign-project/database message. Inspect the actual foreign mapping and permissions if the corrected environment still fails.

The initial diagnostic phase above made no production changes. The subsequent authorized repair is recorded below.

## Repair and deployment: SEP 3.0.1

Completed on 2026-11-10, America/Los_Angeles.

- Startup and configuration repair now share ProjectEnvironment. Each selected script receives its own library root, followed by restoration of the original projects_dir. The generated block uses simple unquoted SET and guarded CALL statements compatible with the installed initialization syntax.
- Administrator verification now uses the registered collection root, preserves directory separators, handles quoted SET assignments and UTF-8 BOMs, and expands variables assigned earlier in the same script.
- Configuration repair retains the same corrected calling convention, instead of recreating the previous bare-call block.
- 62 targeted checks passed, including real cmd.exe execution with mixed libraries, reversed selection order, missing scripts, root restoration, system-database fixture readback, ACP masking, quoted assignments and UNC path expansion.
- The complete Release build succeeded with zero warnings and zero errors. The self-contained executable and SEP-3.0.1-setup.zip were published under dist; the repository-root SEP.exe was also replaced.
- The actual selected DPH, MFL, ACP and BZT scripts were checked in an isolated child process. Startup and administrator database paths agree, and all four system-database files are visible on the selected server.
- The installed application at C:\Users\A\AppData\Local\Programs\SEP\SEP.exe was replaced with version 3.0.1.0. Its SHA-256 matches the published and repository-root copies: B32364F34A6005F588AB4E0434FD87DD40CF1C79A2337FB5C85F9E4A00E3C268.
- The current local custom_evars.bat managed block was migrated while retaining its DPH, MFL, ACP and BZT selection. Project settings, path settings and stored administrator credentials were verified unchanged immediately after installation.
- The previous installed executable and local configuration were backed up under dist/backups/SEP-3.0.1-update-20261110-044011. Deployment and environment evidence are in dist/validation/deployment.json and dist/validation/environment-after.json.
- Installed SEP 3.0.1 was reopened on the Projects page. Process response and startup logs confirm successful dependency injection, main-window initialization and navigation.

No new native E3D or ADMIN login was performed. Existing E3D sessions retain their inherited environment; native catalogue acceptance and any remaining foreign-database or credential issue require a fresh E3D startup. This update does not establish that the earlier DPH Design missing-library error is fully resolved.
