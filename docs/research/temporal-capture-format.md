# Temporal capture format and analyzer

Reference for the files the temporal capture writes and for `scripts/Analyze-TemporalCapture.py`. The feature overview, triggers and settings are in [Temporal capture](../design.md#temporal-capture). The capture changes nothing in the rendered image.

## Output folder

`BepInEx/config/FuckTheseOptics/captures/<yyyyMMdd-HHmmss>-temporal/` (UTC time, via `ModPaths.NewRun(ModPaths.Captures, "temporal")`) holds `capture.json` and one raw file per texture and frame, named `f<frame>_<texture>.raw`.

A PoseOnly capture writes `captures/<yyyyMMdd-HHmmss>-temporal-pose/capture.json` and nothing else.

Raw files are tightly packed, little-endian, row-major, channels interleaved, exactly as `AsyncGPUReadback` returned them, so the size is `width * height * channels * sizeof(dtype)`. Every texture is a 1:1 memory-order `Load` copy (shader pass `CaptureCopy` in the Optic Lock bundle), a `CopyTexture`, or (`output_ldr`) a `ScreenCapture` into a render texture: no filtering, no flip by the writer. `rowOrder` is declared `bottomUp` (row 0 is Unity viewport y = 0, the memory order of Unity render textures on D3D11); the analyzer checks this against the sky. `output_ldr` is the one texture whose orientation is not known from the API contract, so its declared order is unverified until a capture has been checked.

## Textures

| Name | Moment | Format | Space |
|---|---|---|---|
| `main_color` | main camera, end of `AfterForwardAlpha` (last command buffer in the list, so after Optic Lock's composite and motion pass), camera target | float16 RGBA | internal |
| `main_motion` | same moment, `BuiltinRenderTextureType.MotionVectors`, including the scope overwrite | float16 RG | internal |
| `main_depth` | same moment, `BuiltinRenderTextureType.ResolvedDepth`, raw reversed-Z | float32 R | internal |
| `dlss_color`, `dlss_motion`, `dlss_depth` | DLSS only: contents of the DLSSWrapper input copies (`_srcCopyUAV`, `MotionVectorsBuffer`, `DepthBuffer`) right after `DLSSWrapper.CopyDepthMotion` filled them; format is the wrapper's own | as the wrapper | dlss |
| `output_hdr` | the final post-upscale HDR image: the `SSAAPropagator` HDR target (`SSAAPropagator0HDR`, or slot 1 when the night/thermal vision blit ran) copied at the end of `SSAAPropagator.FillCommandBuffer`, i.e. after the upscaler (DLSS/FSR/bicubic) and the OutputOptic draws (lens passes, Optic Lock's `EdgeMask`, window multiply, reticle) and before Prism, bloom and the LDR chain | the target's own (float16 RGBA on this build) | output |
| `output_ldr` | the final frame shown on screen: `ScreenCapture.CaptureScreenshotIntoRenderTexture` at `WaitForEndOfFrame` of the frame's render, screen size, 8 bits per channel as the back buffer holds it (sRGB-encoded in a linear-colour-space project), including every camera and the UI | uint8 RGBA | output |
| `optic_color`, `optic_motion` | Optic Lock active and the optic rendered this frame: optic camera target and Optic Lock's optic motion target | float16 RGBA / RG | optic |

`output_hdr` is the image on which EFT's LDR chain (tone mapping, grading, noise) starts; it is what the bright-rim question needs. `output_ldr` is the result of that chain as displayed. A frame without `output_hdr` (the propagator did not run in its pre-cull) says so in its `notes`; a missing `output_ldr` aborts the capture instead of writing zeros.

`main_motion` is Unity MV = current − previous position in viewport UV (non-jittered), as TAA/DLSS consume it, including the scope overwrite. `main_depth` is raw device depth, reversed-Z. `dlss_*` is exactly what NGX receives; the DLSS MV scale `(−mvWidth, mvHeight)` is applied by NGX and is not in the texture.

Note: an earlier `output_color` (the main camera's `CameraTarget` at `AfterEverything`) is not written. That target is the back buffer, which a shader cannot read, so it was always zero; `output_hdr` and `output_ldr` replace it.

## capture.json

UTF-8, invariant culture numbers. Top level:

- `version`: `1`
- `eftBuild`: `"0.16.9.40743"`
- `ftoVersion`: the plugin version string (`PluginInfo.Version`, 0.2.0). Captures made with SPT-FuckTheseFX carry `ftfxVersion` instead; the analyzer reads either and reports it as `modVersion`.
- `mode`: `"Full"` or `"PoseOnly"`
- `createdUtc`: ISO 8601
- `notes`: settings snapshot, starting with `mode=`, e.g. optic lock on/off, edge inset, AA mode
- `deviations`: list of recorded deviations from the nominal capture
- `externalSettings`: see [External settings](#external-settings)
- `frames`: consecutive rendered frames, ascending `frameCount`, no gaps unless `gapBefore` is `true`

Each frame:

- `index`, `frameCount` (`Time.frameCount`), `gapBefore`, `unscaledTime`, `screen`, `mainPixelRect`
- `internal`: size of the `main_*` textures (the main camera's pixel size in PoseOnly)
- `aa`, `dlss`, `ssRatio`
- `jitterPixels`, `jitterContentShiftPixels`, `jitterPixelSpaceStatic`
- `mainView`: `main.worldToCameraMatrix`, row-major `m00,m01,m02,m03,m10,...,m33`
- `mainProjNonJittered`: `main.nonJitteredProjectionMatrix` (OpenGL convention), row-major
- `mainProjJittered`: `main.projectionMatrix`, row-major
- `mainPrevVP`: previous-frame view-projection, row-major, OpenGL convention
- `near`, `far`
- `opticLock`: `null` when Optic Lock is not active; otherwise `rtSize`, `og`, `ogPrev`, `discontinuity`, `s0Optic`/`jOptic` (optic pre-cull geometry), `s0Main`/`jMain` (main pre-cull mask geometry, unjittered centre), `rMask`, `jitterPixels` (jitter of the locked optic projection). The definitions are in [Pixel-locked optics](../design.md#pixel-locked-optics-optic-lock).
- `pose`: see [pose](#pose)
- `notes`: free text
- `textures`: list of `{ "name", "file", "width", "height", "channels", "dtype", "rowOrder", "space" }`, where `dtype` is `float16`, `float32` or `uint8`, `rowOrder` is `bottomUp` or `topDown`, and `space` is `internal`, `output`, `optic` or `dlss`. Always `[]` in PoseOnly.

With DLSS the frame also has `dlssMVScale`, `swapDLSSUpDown` and `dlssJitterScale`. In PoseOnly, `dlssMVScale` is `[0, 0]` because the DLSS copy hook is not active.

### Jitter sign

- Matrices, jitter and the Optic Lock block are read at the main layer's `PostProcessLayer.OnPreCull` postfix, after PPv2 jittered the projection and after Optic Lock's own postfix published its geometry.
- `jitterPixels` is the contract formula `((Pj.m02 - Pn.m02) * w / 2, (Pj.m12 - Pn.m12) * h / 2)`. That is the **negative** of the rendered-content shift (PPv2's jitter moves NDC by minus the matrix delta).
- `jitterContentShiftPixels` is its negation, in the same convention as `opticLock.jitterPixels` (disc centre = `s0 + jitter`). Use it in "rendered position = true position + jitter".

`jitterPixelSpaceStatic` is `TemporalAntialiasing.jitterPixelSpace` at the same moment, written raw so the sign can be cross-checked.

## pose

`pose` is the render-time state of the frame, read at the same `OnPreCull` postfix as the matrices (after every `Update` and `LateUpdate` of that frame, so it is the pose the frame was rendered with). It exists to tell apart "the viewmodel moves unevenly" from a motion-vector problem.

- Timing: `time` (`Time.time`), `deltaTime`, `unscaledDeltaTime`, `fixedTime` (`Time.fixedTime`), `fixedDeltaTime`, `timeScale`, and `fixedStepsSincePrevFrame`: the number of `FixedUpdate` calls between the previous captured frame's pose sample and this one (`null` for the first frame). The count comes from a hidden `MonoBehaviour` that exists only while a capture runs (in both modes); frames with `gapBefore` still count the steps since the previous captured frame.
- `camera`: `localToWorld` (the main camera transform, 16 floats row-major) and `position` (world).
- `viewmodel`: `null` when there is no local player; otherwise `firstPerson` and `isAiming` (`ProceduralWeaponAnimation.FirstPersonPointOfView` / `IsAiming`) and these transforms, each `null` when unavailable or `{ "localToWorld": [16 floats], "cameraSpace": [x, y, z], "relPosD": [x, y, z], "relRotD": [x, y, z, w], "relPrecision": "ancestor" | "world" }`:
  - `weaponRoot`, `weapon`, `weaponRootAnim`: `ProceduralWeaponAnimation.HandsContainer.WeaponRoot`, `.Weapon`, `.WeaponRootAnim` (`PlayerSpring`). `weaponRoot` is the procedurally animated root; `weaponRootAnim` is the animator-driven one it follows, so a difference in their behaviour separates animation from procedural sway.
  - `leftPalm`, `rightPalm`: `PlayerBones.LeftPalm` / `RightPalm`.
  - `cameraSpace` = `main.worldToCameraMatrix * position`, OpenGL convention (the camera looks down -z, so points in front have negative z). Camera motion is therefore already removed from deltas of `cameraSpace`.
- `notes`: empty, or what was unavailable (no `GameWorld.MainPlayer`, missing transforms).

The player comes from `Comfort.Common.Singleton<EFT.GameWorld>.Instance.MainPlayer`; every member above is public (verified against EFT 0.16.9.40743).

### Camera-relative pose (relPosD, relRotD)

`cameraSpace` goes through float32 world matrices, so its resolution at 100 m+ from the world origin (ulp about 7.6e-6 m at 128 m) is the size of the per-frame sway (about 0.03 mm), and rotation is not recorded at all. Each viewmodel transform therefore also carries, in both modes:

- `relPosD`: `[x, y, z]` position of the transform in camera space, metres, double precision, GL convention (x right, y up, the camera looks down -z; the same frame as `cameraSpace`).
- `relRotD`: `[x, y, z, w]` rotation of the transform relative to the camera, `camera^-1 * transform`, computed in double and written as floats. It is the plain Unity quaternion in the camera's local axes (+z forward, left-handed), **not** conjugated into the GL frame of `relPosD`; to apply it to `relPosD` coordinates, map `(x, y, z, w)` to `(-x, -y, z, w)`. The sign is normalised to `w >= 0`.
- `relPrecision`: `"ancestor"` or `"world"`.

Method: the lowest common ancestor of the transform and the main camera's transform is found by walking `Transform.parent` chains (the camera's chain is collected when the capture is armed; the ancestor per transform is cached while the transform stays the same and is found again if it stops being on the chain). The pose of the camera and of the transform inside that ancestor is composed from `localPosition`, `localRotation` and `localScale` of each step (small numbers, no cancellation between two large world coordinates), in double precision; the relative pose is then `camera^-1 * transform`. The ancestor's own `lossyScale` is applied to the difference once (assumes uniform scale). If there is no common ancestor, or the cached chain is no longer valid and none is found, the pose is taken from the float world `position` and `rotation` in double and `relPrecision` is `"world"` (no better than `cameraSpace`).

## External settings

Top-level `externalSettings` records other plugins' settings that decide what the capture shows, read when the capture is armed and again when `capture.json` is written:

```
"fuckthesephysics.ViewmodelInterpolation.InterpolateFixedTick": { "atStart": bool|null, "atEnd": bool|null }
```

The value is the `Viewmodel / InterpolateFixedTick` entry (config section `Viewmodel`, key `InterpolateFixedTick`; verified in FuckThesePhysics 1.2.0 `Plugin.cs`) of the plugin `com.rootdarkarchon.fuckthesephysics`, read through `Chainloader.PluginInfos`. Both values are `null` when the plugin is not installed or the entry does not exist. A different `atStart` and `atEnd` means the setting was changed during the capture.

## PoseOnly mode

For frame-timing and viewmodel-motion analysis, for example checking whether the first-person weapon moves evenly between 50 Hz physics ticks at real frame times. A Full capture of 16 frames stutters badly (frame times of 16 to 257 ms instead of about 8 ms), which hides the effect being measured; PoseOnly does not touch rendering, so no stutter is expected.

- Each main-camera render samples the same frame metadata and `pose` block as Full at the same `OnPreCull` postfix. Frames are kept in memory (the list is preallocated for the requested count) and `capture.json` is written once, after the last frame.
- No render targets, command buffers, GPU readbacks or raw files; the DLSS copy and `SSAAPropagator` hooks return immediately, and no `ScreenCapture` coroutine runs. Only the `FixedUpdate` counter host exists.
- Output: `captures/<yyyyMMdd-HHmmss>-temporal-pose/capture.json` with `"mode": "PoseOnly"` and `"textures": []` in every frame. Texture-based analysis (block matching, `main_*`) needs a Full capture; the pose data is the point of this mode.
- Cost: a few kilobytes of JSON per frame, built with a handful of small allocations per frame; 600 frames (the default) are on the order of a few MB of memory and disk.

## Analyzer

`scripts/Analyze-TemporalCapture.py` reads a capture folder and writes its results. It uses only numpy and the standard library.

Usage:

```
python scripts/Analyze-TemporalCapture.py <capture-folder> [--out <dir>] [--flip-rows auto|yes|no] [--search 24] [--max-pairs 0]
python scripts/Analyze-TemporalCapture.py --selftest
```

- `--out`: output folder, default `<capture>/analysis`.
- `--flip-rows`: extra row flip on top of each texture's stated `rowOrder`. `no` trusts the stated order, `yes` flips everything, `auto` (default) flips only if the depth orientation check reports a mismatch.
- `--search`: block matching search radius in pixels (default 24).
- `--max-pairs`: analyse at most this many frame pairs (0 = all).
- `--selftest`: runs the synthetic self test and exits.

### Image analysis (Full captures)

- Row orientation: `main_depth` far depth must sit at the top after applying the stated `rowOrder`. The verdict is `consistent`, a mismatch, or `inconclusive`.
- Motion vectors: SSD block matching on tonemapped luminance in 16×16 blocks, compared against the block's mean MV after jitter compensation. Regions are disjoint per pixel: `scope_rim` (|r − rMask| ≤ 4 px), `scope_disc` (inside the mask radius minus the rim band), `near` (linear depth < 2 m), `world` (the rest). Mixed blocks are ignored.
- DLSS checks (`dlss_*`) run when those textures are present and are reported per frame under `dlss` in `summary.json`.
- Output per region: blocks matched and skipped, median and p95 MV error in px, median empirical-minus-MV offset, photometric error for MV versus zero motion, and a verdict.

### Viewmodel pose (any capture with `pose`)

- Per-frame deltas of the weapon and hands transforms in mm (camera space) and, through each frame's non-jittered projection, in internal pixels (+y up).
- When `relRotD`/`relPosD` are present, the continuity analysis uses screen motion in internal pixels instead of camera-space millimetres. `rot_px` is the weapon's relative rotation change converted with the frame's projection (angle × internal height / 2 × `P.m11`). `trans_px` is the `relPosD` change projected at the weapon's depth. `screen_px` is their vector sum.
- Stall/jump and zig-zag flags: stall < 0.02 px followed by ≥ 0.1 px; zigzag with both deltas ≥ 0.05 px. Without relative pose the camera-space thresholds apply: 0.01 mm (stall), 0.05 mm (jump), 0.03 mm (zigzag), with a direction reversal cosine < −0.5.
- Continuity verdict (PoseOnly and Full): only frames with `dt < fixedDeltaTime` are judged, grouped by `fixedStepsSincePrevFrame` (0 steps = tick-less frame). The weapon speed on tick-less frames is compared with the speed on tick frames. Verdicts:
  - `ticks`: speed ratio (tick-less over tick frames) ≤ 0.35; the weapon is frozen between physics ticks.
  - `interpolated`: ratio ≥ 0.65; it keeps moving without a tick.
  - `inconclusive`: fewer than the minimum qualified frames, too little motion on tick frames (mean below 0.05 px or the camera-space equivalent), or a ratio between the two thresholds.
- `summary.md` shows `externalSettings` (FuckThesePhysics `InterpolateFixedTick` at start and end) under the title and warns when it changed during the capture, or when the capture has no `externalSettings` block.

### Outputs

- `summary.md`: human-readable report with the orientation check, the per-region table, the jitter hypotheses, the continuity verdict and a per-frame pose table (first 120 frames; the full series is in `summary.json`).
- `summary.json`: the full machine-readable result, including every pose event and per-frame row.
- `pose_series.csv`: one row per captured frame, with weapon camera-space position (mm), its delta, timing, fixed-step count and the relative-pose motion (`rot_deg`, `rot_px`, `trans_px`, `screen_px`; empty without `relRotD`/`relPosD`). Written only when the capture has pose data.

The synthetic self test (`--selftest`) builds PoseOnly and Full fixtures and checks the verdicts (`ticks`, `interpolated`, `inconclusive`) and the output files. It needs no game data.
