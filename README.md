# Fuck These Optics

Removes the first-person weapon and scope swim and jumps far from the map origin (float32 precision) with a native camera-relative viewmodel draw hook and local-frame pose math, and renders magnified scopes pixel-locked to the main pixel grid (SPT 4.1 mod, EFT 0.16.9.40743).

## Settings

The three features are on by default (since 0.3.0); a config file written by 0.2.x keeps its stored values. Debug settings are off. See `docs/design.md` for details.

| Setting | Default | Effect |
|---|---|---|
| `1. Camera-relative viewmodel` / Camera-relative viewmodel (`CameraRelative / Enabled`) | on | Draws the local first-person hands and weapon with camera-relative matrices through a native hook on `UnityPlayer.dll`. Live; off removes the hook. |
| Camera-relative viewmodel flags (`CameraRelative / Flags`, advanced) | 39 | Bit mask of what the hook changes: 1 G-buffer, 2 forward, 4 camera position, 8 reflection probes, 16 lights, 32 motion vectors (TAA/DLSS see camera-relative motion for the hands and weapon). Range 0 to 63. A config written before the motion-vector bit existed keeps its stored 7: add 32 to turn it on. |
| `2. Precise pose math` / Precise pose math (`PrecisePose / Enabled`) | on | Computes the weapon root pose and the ADS camera target in a local frame instead of through float world positions. Live. |
| `3. Pixel-locked optics` / Pixel-locked optic rendering (`OpticLock / Enabled`) | on | Renders ordinary magnified scopes pixel-locked to the main pixel grid through the main TAA/DLSS/FSR. Live. |
| Edge inset (`OpticLock / EdgeInset`, advanced) | 2 | Pulls the dark eyepiece edge inward, in px (0 to 8); 0 is the native edge. Live. |
| PerformanceScope conflict (`OpticLock / PerformanceScopeWarning`) | - | Shown only while [PerformanceScope](https://github.com/PJ-568/spt-performance-scope) is installed: that mod forces its own scope render resolution, which breaks pixel-locked optics (offset or sky-coloured scope picture). Remove it or turn pixel-locked optics off. |
| `9. Debug` (advanced) | off | Debug logging (+ hotkey), render probe (`Debug / ProbeRender`), Write report button and hotkey. Hotkeys are unbound by default. |
| `9. Debug` (advanced) | off | Pixel-locked optic debug view (`Debug / OpticLockView`: Off, Tint, Motion). Temporal capture (`Debug / TemporalCapture` button, `Debug / TemporalCaptureKey` hotkey, unbound by default), mode (`Debug / TemporalCaptureMode`: Full or PoseOnly), frames (`Debug / TemporalCaptureFrames` 2..16, default 4; `Debug / TemporalCapturePoseFrames` 30..2000, default 600). |

## Fika

Client-local: each client fixes its own viewmodel. On a Fika headless client (`com.fika.headless`) no feature starts (there is no first-person viewmodel) and one line is logged. Works together with SPT-FuckThesePhysics' viewmodel interpolation; neither mod depends on the other.

## Compatibility

- Stance-Overhaul (Realism) / Fontaine's FOV Fix: supported since 0.3.5. Earlier versions handed Stance-Overhaul positions it misreads, which could throw the camera or the gun off while aiming or firing. With Stance-Overhaul's "Alternative Aiming System" on, that mod moves the weapon from float world positions itself, so small scope jumps far from the map origin can partly return.
- PerformanceScope: breaks pixel-locked optics, see the settings table.
- WeaponCamoAndStickers (7Bpencil.WeaponCamoAndStickers 1.19.0): supported since 0.4.0. Far from the map origin its camo and stickers on your own first-person weapon (and in the scope view) used to jitter against the weapon; they are now drawn camera-relative like the weapon itself. Nothing to configure. Decals on other players, dropped items and preview windows are unchanged.
- Optic camera guard (0.4.1, always on, nothing to configure): if EFT's optic camera is left active without an enabled scope sight (it was seen rendering in hip view from raid start until the first aim in and out), it is switched off after three frames, the same way the game does when a sight is disabled. Scopes that legitimately render while not aiming (thermal, camera sights) are left alone.

## Data locations

- Shipped files: `BepInEx/plugins/FuckTheseOptics/` (`FuckTheseOptics.dll`, `FuckTheseOpticsNative.dll`, `fucktheseoptics_opticlock`, `LICENSE`; never written to at runtime).
- Settings: `BepInEx/config/com.rootdarkarchon.fucktheseoptics.cfg`.
- Mutable data: `BepInEx/config/FuckTheseOptics/<kind>/`, created on first use and never pruned. Reports (`Debug / WriteReport` button or `Debug / ReportKey`) go to `BepInEx/config/FuckTheseOptics/reports/`.
- Temporal captures (`Debug / TemporalCapture` button or hotkey) go to `BepInEx/config/FuckTheseOptics/captures/<yyyyMMdd-HHmmss>-temporal[-pose]/`. `Full` mode writes frame textures (about 150 to 200 MB per frame at 2560x1440) and can stutter; `PoseOnly` writes only `capture.json`.

## Build

The SPT install is read from the `TARKOV_SPT_INSTALL` environment variable; override it with `-p:SptInstallPath=...` (dotnet) or `-SptInstallPath` (Build.ps1). `dotnet build` builds the managed plugin only; the native library is built by `scripts/Build.ps1` (MSVC x64 through `vswhere`, Visual Studio or Build Tools with the C++ x64 toolset).

```powershell
dotnet build FuckTheseOptics.slnx -c Release
```

The shader bundle `assets/fucktheseoptics_opticlock` is built by `scripts/Build-Assets.ps1` with Unity 2022.3.43f1 (batch mode, Direct3D 11). It writes `assets/fucktheseoptics_opticlock.receipt.json`. Run it only after `unity/OpticLock/OpticLock.shader` changes; the bundle is committed, and `scripts/Build.ps1` fails if it is missing.

## Package

Builds, stages the payload, zips it to `artifacts/release/` and writes a `.receipt.json` next to the zip. Nothing is installed.

```powershell
.\scripts\Build.ps1
```

## Install

Refuses while EscapeFromTarkov (or the SPT server from the same install) is running. Files are plainly overwritten (nothing is deleted or backed up). Server mods ship `config.defaults.json`; the mod creates `config.json` from it on first start, so your edits in `config.json` survive updates, and settings missing from it use the defaults. The install receipt goes to `artifacts/install-receipt.json`.

```powershell
.\scripts\Build.ps1 -Install
# or an explicit install:
.\scripts\Build.ps1 -Install -SptInstallPath $env:TARKOV_SPT_INSTALL
```

## License

MIT, see [LICENSE](LICENSE).
