# SEP 3.2.1: module-first startup repair

## User workflow

Open **Modules** in the sidebar. Each module has two separate actions:

- **Choose project...** selects a primary project or project set for that module. Direct sign-in is optional
  and collapsed by default unless the saved profile explicitly enables it.
- **Open module** uses the installed AVEVA initializer directly, without resolving project scripts, checking
  system databases or supplying a saved account. Project choice and login remain native AVEVA actions.

Project-card, group, multi-selection and library launch actions now navigate to Modules with the relevant
project context. Module paths remain separate from project variables. E3D, Administration, Engineering and
Diagrams are managed; PDMS remains excluded.

## Startup corrections

- Application startup no longer scans or synchronizes every plugin folder. Legacy adoption and synchronization
  run when plugin management is opened. Applying plugin changes there retains existing synchronization behavior.
- Module launch no longer invokes plugin synchronization. The shell and project actions no longer construct the
  legacy plugin-dependent launcher just to display module choices.
- Module labels and availability bindings perform no filesystem probes. Product-root detection is cached.
- Quick launch reads only the selected project scripts and reference graph. Each source is read and parsed once;
  parsed scripts are reused within the SEP session. **Refresh variables** explicitly rereads changed scripts.
- Quick launch does not probe system databases. Strict ADMIN/diagnostic resolution can still validate them.
  Project-script reading and module preparation have separate four-second limits and support cancellation.
- The project wrapper applies the original product initializer, then the selected project assignments.
  (Superseded in 3.2.2: the initializer is inlined, not CALLed; see below.)
  SEP no longer copies/repoints the product evars initializer or changes the native projects directory to a
  launch-snapshot folder. The product's configured USERDATA folder is used as the working directory when available.
- Graphical startup uses explicit GRAPHICS/NOCONSOLE and the installed PROD/INIT argument contract. Standalone
  Monitor uses the native shell-launch contract and its own default module.
- Launch logging records the request, environment elapsed time, created PID and an early native exit code.
  Creating a process alone no longer makes an immediate native exit a successful startup. Passwords remain
  excluded from SEP logs and launch snapshots.

## Failure evidence and limits

The previous log only recorded created PIDs. The native log for the reported SEA attempt shows Monitor selecting
MDB ALL and switching to Design at 18:08 on 2026-11-11, followed by several `invalid Item (rev)` messages during
model loading. These are native model-load records, separate from SEP's prelaunch plugin/script work. They are
not treated as proof of a specific database defect or as permission to edit the model. The existing SEA process
was left untouched.

A new standalone Monitor was opened with no project or credentials and remained responsive. Desktop inventory
returned an untitled window owned by mon.exe. The desktop tool rejected reading its content with
`Computer Use was not approved to use mon`; therefore native login-page content and real-account login remain
unverified. The ordinary Process.MainWindowHandle probe did not identify this untitled native window and is not
used as proof that it was absent. Evidence is recorded in `dist/validation/native-monitor-desktop-3.2.1.json`.

## Validation

- 187 isolated launch checks, including original-initializer preservation, project sets, credential isolation,
  cached script reuse, explicit refresh, cancellation and an actual test process that exits with code 17.
- 38 installed-route and source-plan checks across the 18 module definitions.
- 48 actual native argument-parser checks across the four products, including graphical/TTY/batch flags.
- 62 environment checks and 26 reference checks.
- Module page, project dialog, group dialog and module-path dialog rendered in an isolated WPF test host.

The original initializers, native project databases and saved project/account configuration are preserved.
Native module initialization, model loading and authentication are distinct from SEP prelaunch preparation.

## 3.2.2: product initializer inlined, not CALLed

Reported after 3.2.1 when choosing a project: `*** ERROR *** call: Invalid file path -
""D:\AVEVA\Everything3D3.1\launch.init"\set_aveva_design.bat" - at line 100`.

AVEVA's `launch.init` sets `aveva_design_installed_dir=%0\`. The native interpreter binds `%0` to the
installation folder only for the entry file it was given; a nested `call "...\launch.init"` binds `%0` to the
quoted file token, so every later path is built under a file name.

The generated session `launch.init` now contains the product initializer text with that single line rewritten
to the product folder (`ModuleInitialization.BindInitializer`), followed by the project assignments. An
initializer with zero or several such bindings is refused rather than guessed.

Verified with the installed `Startup.dll` interpreter (`tests/SEP.NativeInit.Checks`): the 3.2.1 session file
reproduces the error; the 3.2.2 binding of `D:\AVEVA\Everything3D3.1\launch.init` succeeds with
`AVEVA_DESIGN_INSTALLED_DIR=D:\AVEVA\Everything3D3.1\;`, matching the native shortcut. Confirmed by the
operator launching E3D with a project on 2026-11-11.
