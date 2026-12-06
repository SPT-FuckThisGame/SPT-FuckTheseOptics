# Fuck These Optics

An SPT 4.1 client mod (EFT 0.16.9.40743) that fixes two things about your first-person weapon and scopes:

- **Weapon and scope swim far from the map centre.** The further you are from the middle of the map, the more your hands, gun and scope wobble, jitter and jump. That is float precision running out. This mod draws your first-person weapon relative to the camera and computes the weapon and aiming pose locally, so it stays steady anywhere on the map.
- **Blurry, shimmering scope picture.** EFT renders the magnified scope view as its own little image and pastes it in after TAA/DLSS/FSR. With pixel-locked optics the scope picture is lined up with the screen's pixel grid and goes through the same TAA/DLSS/FSR as the rest of the game, so it is sharper and stops shimmering.

All three features are on by default and need no setup.

## Install

Extract the release zip into your SPT folder (the one containing `EscapeFromTarkov.exe`). It only adds `BepInEx/plugins/FuckTheseOptics/`. Client only; nothing to install on the server.

To uninstall, delete `BepInEx/plugins/FuckTheseOptics/`.

## Settings

Open the BepInEx configuration manager (F12 by default). Every setting applies live, no restart needed. Settings marked *advanced* only show with "Advanced settings" ticked.

| Setting | Default | What it does |
|---|---|---|
| `1. Camera-relative viewmodel` / Camera-relative viewmodel | on | Draws your hands and weapon relative to the camera, which removes the swim and jitter far from the map centre. |
| Camera-relative viewmodel flags (*advanced*) | 39 | Fine control over what the above changes. Leave it alone unless asked. Bit 32 makes TAA/DLSS see the correct motion of your hands and weapon (less smearing). |
| `2. Precise pose math` / Precise pose math | on | Computes the weapon position and the aim-down-sights camera without precision loss, which removes the small scope jumps while aiming. |
| `3. Pixel-locked optics` / Pixel-locked optic rendering | on | Renders ordinary magnified scopes lined up with the screen's pixels and through TAA/DLSS/FSR. Night-vision and thermal scopes keep the game's own rendering. |
| Edge inset (*advanced*) | 2 | Pulls the dark edge of the eyepiece inward by this many pixels (0 to 8). 0 is the game's own edge. |
| PerformanceScope conflict | - | Only shows up while PerformanceScope is installed. See Compatibility. |
| `9. Debug` (*advanced*) | off | Logging, reports and captures for bug reports. Leave off unless I ask you for one. |

### Updating from an older version

BepInEx keeps your existing config file, so a changed default only reaches new installs:

- Coming from 0.2.x: the features may still be off in your config. Turn them on in the config manager.
- Camera-relative viewmodel flags set to `7`: your config predates the motion-vector fix. Set it to `39` to get it.

## Compatibility

- **PerformanceScope**: not compatible with pixel-locked optics. It forces its own scope resolution even when its option is set to the game default, which leaves the scope picture offset or full of sky. Remove PerformanceScope or turn pixel-locked optics off.
- **Realism (Stance-Overhaul) / Fontaine's FOV Fix**: supported. With Realism's "Alternative Aiming System" on, Realism moves the weapon itself, so small scope jumps far from the map centre can partly come back.
- **WeaponCamoAndStickers** (1.19.0): supported. Camo and stickers on your own weapon (and in the scope view) stay steady with the weapon instead of jittering. Nothing to configure.
- **SPT-FuckThesePhysics**: works together with its viewmodel smoothing. Neither mod needs the other.
- **TAA, DLSS, FSR 2/3**: all work with pixel-locked optics.

The mod also fixes a vanilla issue where the scope camera keeps rendering in hip fire from raid start until you first aim, costing performance for nothing. Thermal and camera sights that should render while not aiming are left alone.

## Fika

Works with Fika. Everything is client-local: each player's mod only affects their own first-person view. On a Fika headless client nothing starts (there is no first-person view there), so there is no need to install it on the headless.

## Reporting a bug

Include your `BepInEx/LogOutput.log` and say which scope and map. If I ask for more, turn on `9. Debug` / Debug logging, reproduce, and use the `Write report` button in the config manager. Reports go to `BepInEx/config/FuckTheseOptics/reports/`.

## Files

- Shipped: `BepInEx/plugins/FuckTheseOptics/` (`FuckTheseOptics.dll`, `FuckTheseOpticsNative.dll`, `fucktheseoptics_opticlock`, `LICENSE`).
- Settings: `BepInEx/config/com.rootdarkarchon.fucktheseoptics.cfg`.
- Debug output (only when you use the debug tools): `BepInEx/config/FuckTheseOptics/reports/` and `BepInEx/config/FuckTheseOptics/captures/`. Temporal captures in `Full` mode write about 150 to 200 MB per frame at 2560x1440; `PoseOnly` writes a small JSON file.

## Building from source

Technical details are in `docs/design.md` and `docs/research/`.

The SPT install is read from the `TARKOV_SPT_INSTALL` environment variable; override it with `-p:SptInstallPath=...` (dotnet) or `-SptInstallPath` (Build.ps1).

```powershell
dotnet build FuckTheseOptics.slnx -c Release   # managed plugin only
.\scripts\Build.ps1                            # managed + native DLL, release zip in artifacts/release/
.\scripts\Build.ps1 -Install                   # also installs into the SPT folder (refuses while EFT runs)
```

`scripts/Build.ps1` builds the native library with MSVC x64 (Visual Studio or Build Tools with the C++ x64 toolset, found through `vswhere`). The shader bundle `assets/fucktheseoptics_opticlock` is committed; rebuild it with `scripts/Build-Assets.ps1` (Unity 2022.3.43f1) only after `unity/OpticLock/OpticLock.shader` changes.

## License

MIT, see [LICENSE](LICENSE).
