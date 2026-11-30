# SEP 3.2.3: synchronize project selection with CUSTOM

Previously the native product initializer loaded the old global CUSTOM project block before SEP appended
the selected project's assignments. The session's generated custom_evars.bat was unused, and the shared
file could remain on DPH indefinitely. Old registrations could survive alongside the new selection.

Selected-project launch now replaces the local CUSTOM managed project block with the resolved project
and dependency assignments. It preserves user text, the plugin block, encoding and the existing singular
custom_evar.bat filename. An atomic replacement retains the previous file as .sep-launch.bak.

The launch session contains the same CUSTOM content and a copy of the product's evars.init with its CUSTOM
call bound to that file. The product entry calls this evars copy, with the installed product directory still
bound explicitly. Product initialization stays product-specific. The shared file reflects the latest selection;
earlier session files remain stable for native module switches. No assignments are appended after initialization.
At the CUSTOM hook, projects_dir is bound to the shared file's library directory so user-written relative
paths resolve consistently across all four products.

Inherited project registrations and plugin search variables are removed from the selected-project child
environment before native initialization. This also covers SEP started from an existing E3D session.
Open module without a selected project retains the native shortcut behavior and shared configuration.
User-written project calls outside SEP's project block remain user-owned and continue to execute.

Validation uses isolated CUSTOM files, a DPH-to-SEA transition, matching snapshot content, preserved plugin
and user settings, backups, actual cmd.exe execution and the installed AVEVA initializer parser. Process
creation, initialization parsing, native login, model loading and Save Work remain separate checks.

Results: 225 module-launch checks, 62 project-environment checks and 38 installed-route/source-plan checks
passed. The installed native parser accepted generated initialization for 16 routes across E3D, Engineering
and Diagrams. ADMIN and LEXICON parser validation remains unavailable: loading Administration's Startup.dll
raised BadImageFormatException in both x86 and x64 harnesses. No production E3D session was launched.
