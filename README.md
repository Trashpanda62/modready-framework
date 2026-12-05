# ModReady (framework source)

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Source code for **ModReady**, the Bannerlord dependency modules most mods need:
`Bannerlord.Harmony`, `Bannerlord.UIExtenderEx`, `Bannerlord.ButterLib` and
`Bannerlord.MBOptionScreen` (MCM), plus the `ModReady` module that adds crash
protection and a Mod Configuration screen.

- Nexus: https://www.nexusmods.com/mountandblade2bannerlord/mods/11274
- Release repo, changelog and release zips: https://github.com/Trashpanda62/modready
- Current release line: 1.2.2 (Bannerlord 1.4.0 to 1.5.7, Steam and Game Pass)

## What is in this repo

| Folder | Module / purpose |
|---|---|
| `src/ModReady.HarmonyHost` | `Bannerlord.Harmony` module: loads the MIT-licensed Harmony library (Andreas Pardeike) and its MonoMod / Mono.Cecil files |
| `src/ModReady.UIExtenderEx` | `Bannerlord.UIExtenderEx` module: ModReady's own implementation of the public UIExtenderEx 3.0 API |
| `src/ModReady.ButterLib` | `Bannerlord.ButterLib` module: ModReady's own implementation of the public ButterLib 2.12 API |
| `src/ModReady.MCM` | `Bannerlord.MBOptionScreen` module (`MCMv5.dll`): ModReady's own implementation of the public MCM 5.13 API and the Mod Configuration screen |
| `src/ModReady.Harmony` | `ModReady` module code: PatchShield, SaveShield, auto-disable (opt-in) |
| `src/ModReady.Foundation` | Shared code: runtime log, version probe, assembly resolve hooks, the second-copy detector |
| `src/ModReady.Module` | The `SubModule.xml` files shipped in each module |
| `scripts/` | Build, packaging and test scripts (Windows PowerShell) |

These four modules are new code written for ModReady. They are not modified
copies of the BUTR projects and contain no BUTR source or binary code. The
original projects are separate and keep their own licences:
Bannerlord.UIExtenderEx (LGPL-3.0) https://github.com/BUTR/Bannerlord.UIExtenderEx ,
Bannerlord.ButterLib https://github.com/BUTR/Bannerlord.ButterLib ,
Bannerlord.MBOptionScreen https://github.com/BUTR/Bannerlord.MBOptionScreen ,
Bannerlord.Harmony https://github.com/BUTR/Bannerlord.Harmony .
ModReady is not affiliated with or endorsed by BUTR.

## Features

- Mods built for Harmony 2.4, UIExtenderEx 3.0, ButterLib 2.12 and MCM 5.13 load without changes.
- Second-copy warning (1.2.2): at the main menu ModReady checks whether a second copy of Harmony, UIExtenderEx, ButterLib or MCM is active. A pop-up names the copy and says which one to remove. Details go to `runtime.log` and `duplicate-libraries.log` (next to `runtime.log`).
- PatchShield: catches `MissingMethodException`, `MissingFieldException` and `TypeLoadException` thrown by other mods' patches after a game update.
- SaveShield: records save-load failures caused by other mods so the cause is named in the log.
- Mod Configuration screen with sliders, dropdowns, toggles and hover hints. Settings declared in a mod's `SubModule.xml` are supported (MCM 5.13).
- Windows-blocked (mark-of-the-web) mod DLLs load without manual unblocking.
- Optional recovery: auto-disable of mods that crashed the previous launch. It is off by default and never edits your mod list unless you turn it on by creating an empty file named `auto-disable-enabled.flag` in `Modules\ModReady`.
- In-game self-test and a Send Bug Report button that opens a pre-filled GitHub issue.

## Build

Requirements: .NET SDK 6 or later, a Bannerlord install for the game reference files, Windows PowerShell 5.

```powershell
cd framework
powershell scripts\Build-Phase1.ps1 -Version 1.2.2 -SkipDeploy    # stages dist\Modules and dist\ModReady-v1.2.2.zip
powershell scripts\Package-Optional-Deps.ps1 -Version 1.2.2       # four single-module zips
powershell tests\Test-DuplicateLibraryDetector.ps1                # fixture tests for the second-copy detector
```

## Install (players)

1. Extract the `Modules` folder from the release zip into your Bannerlord folder (the one with `bin` and `Modules`). Merge when asked.
2. In the launcher enable Harmony, UIExtenderEx, ButterLib, MCM and ModReady. The launcher sorts them by their dependencies.
3. Do not also install the original BUTR copies of the same four modules. Two copies of one module ID cause crashes; ModReady 1.2.2 warns about it at the main menu.

## License

ModReady's own code is MIT, see [LICENSE](LICENSE). The release zips also redistribute
third-party libraries: Harmony, Mono.Cecil, MonoMod, iced, Newtonsoft.Json,
System.ValueTuple and System.Runtime.CompilerServices.Unsafe (MIT), and Serilog and
Microsoft.Extensions.* (Apache License 2.0). Notices and licence texts are in
[THIRD-PARTY-LICENSES.txt](THIRD-PARTY-LICENSES.txt), which is also inside the downloads
(from file version 1.2.2.1).
