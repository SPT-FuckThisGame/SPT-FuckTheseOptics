# Optic DLSS and footprint resolution: feasibility

Research record behind the [Pixel-locked optics (Optic Lock)](../design.md#pixel-locked-optics-optic-lock) section of the design. Historical: it was written in the FuckTheseFX project before the optics code moved here. Its "plan (c)" is the approach that was implemented as Optic Lock.

EFT 0.16.9.40743, Unity 2022.3.43f1, D3D11. Static analysis only, 2026-11-05. Assemblies: Assembly-CSharp MVID `cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7`, Unity.Postprocessing.Runtime MVID `bb1716ca-81b5-4288-9a04-95ef431a6ddf`. Nothing was run in-game or in the Editor.

Status: plan (c), step 1 (pixel-locked optic, no motion vectors) is implemented as the `OpticLock / Enabled` setting (category "3. Pixel-locked optics"). See [Pixel-locked optics](../design.md#pixel-locked-optics-optic-lock).

## Current optic pipeline

- CONFIRMED `EFT.CameraControl.OpticCameraManager.OpticFinalResolution` is `1024`. Its only writer is `SetResolution(int)`, and that is called only from `Init()`. `SetResolution` releases the old texture and creates a square `RenderTexture(R, R, 24)` named `SSAAOpticCurrent`: ARGBHalf when the camera allows HDR, otherwise ARGB32, with no mips and no MSAA setting. It assigns `Camera.targetTexture` and publishes the global `_CamTex`. Zoom and scope changes never resize it.
- CONFIRMED `Init()` loads the `BaseOpticCamera` prefab and gets or adds `PostProcessLayer` (`computeAutoExposure=false`), `OpticComponentUpdater`, `OpticRetrice`, `NightVision`, `ThermalVision` and `StreamingController`. It does not add `SSAA`, `SSAAImpl` or `SSAAPropagator`.
- CONFIRMED `OpticComponentUpdater.LateUpdate` copies the main layer's `enabled`, `antialiasingMode` and TAA `jitterSpread`, `stationaryBlending`, `motionBlending` and `sharpness`. It sets FOV from `ScopeCameraData.FieldOfView` or from `ScopeZoomHandler.FiledOfView` for adjustable optics, and moves the camera to the scope pivot every frame.
- CONFIRMED `CameraManager.SetAntiAliasing`: with DLSS, FSR2 or FSR3, the main layer is set to `TemporalAntialiasing` for jitter, with `DisableTAAResolvePass(true)`. `SSAA.UseJitter` is set and the main `SSAAImpl` performs the upscale. The optic layer copies `antialiasingMode` but **not** the disabled-resolve flag. Therefore, **with DLSS selected, the optic runs the stock PPv2 TAA resolve at 1024x1024.**
- CONFIRMED `OpticRetrice` draws the reticle into the optic camera at `BeforeImageEffectsOpaque` with `_NonJitteredProj`. The reticle therefore sits in any temporal input and does not write its own motion vectors.
- CONFIRMED `TemporalAntialiasing.jitterPixelSpace` is a **static** property, shared by all cameras.
- UNVERIFIED: how the lens maps `_CamTex` onto the lens. The shader is compiled and the AssetRipper dump only has stubs. Whether the full RT width spans the visible eyepiece must be measured at runtime.

## EFT DLSS implementation

- CONFIRMED EFT does not use Unity's `UnityEngine.NVIDIA.GraphicsDevice`. `DLSSWrapper` (Unity.Postprocessing.Runtime) calls the native `DLSSImporter.dll`, which ships with `nvngx_dlss.dll`.
- CONFIRMED `DLSSWrapper` drives the handle-indexed `DLSSImporter` API: `SetCreateDLSSFeatureParameters`, `PrepareHandle`, `SetDLSSEvaluateParametersExtInt(..., handleIdx)`, `IssuePluginEvent(GetDLSSEvaluateFuncExtInt(), handle)`, `ReleaseHandleInt`. Each `DLSSWrapper` owns its colour, depth, motion and output copies. Per-camera `SSAA` (`CommandBufferManager.SSAAs` keyed by `Camera`) is the designed managed shape; the native side below does not support it safely.
- CONFIRMED `DLSSWrapper` is public, with a public `(Material copy, Material debug)` constructor. When `dest` is non-null it sizes its output from `dest`; it falls back to `Screen` only when `dest` is null. It hardcodes `reset = 0`.
- CONFIRMED `SSAAImpl` is main-screen-bound: `GetOutputWidth/Height` returns `Screen.width/height`, and scaling uses `camera.rect = (0,0,ratio,ratio)` within a target texture sized to the output.
- CONFIRMED Global state: `InitDLSSExt` / `IsDLSSLoaded`, `IsHDR()`, the NV preset (`SetCurrentNvGfxPresetExt`) and the `_dlssParamsId` global shader vector that `SetAntiAliasing` writes from the main ratio.
- CONFIRMED (managed callers): `UnloadDLSS` is called only by `DLSSWrapper.IsDLSSSupported`, which caches its result (first called from `CommonClientApplication.Awake`). `ReleaseAllHandles` has no managed caller. `SetCurrentNvGfxPresetExt` is reached from `CameraManager.SetDLSSPreset`.
- CONFIRMED `SSAAImpl` also has FSR2/FSR3 compute-shader wrappers (`FSR2Wrapper.PrepareOutput` takes optic and collimator renderer hints), which is a possible non-RTX path.

## DLSSImporter.dll (Ghidra)

Binary: `EscapeFromTarkov_Data/Plugins/x86_64/DLSSImporter.dll`, 68160 bytes, SHA-256 `40e29a700522528056c4b31763db3bbff99853bc2d3f0439d3d95e719b06ab8b`, no version resource. Ships beside `nvngx_dlss.dll` 310.2.1.0. Statically links the NGX SDK and re-exports `NVSDK_NGX_*`. Addresses are at the Ghidra default image base `0x180000000`.

- CONFIRMED there are four global slots. The feature table is at `0x18000e300` (stride 0x20: feature pointer, self-index, in/out size). The evaluate-parameter table is at `0x18000e1f0` (stride 0x40). `SetDLSSEvaluateParametersExtInt` and `EvaluateDLSSFeatureExtInt` ignore indices of 4 or more.
- CONFIRMED creation parameters are a single global: `SetCreateDLSSFeatureParameters` (`0x180001c00`) only stores five globals (`0x18000e2f0/2f4/2f8/380/384`).
- CONFIRMED `PrepareHandle` (`0x180001e20`) creates nothing and reserves nothing. It returns the first slot whose feature pointer is null, writes null back into that slot, and returns −1 before NGX init.
- CONFIRMED creation is lazy and happens on the render thread. `EvaluateDLSSFeatureExtInt` (`0x180001f00`, the plugin-event callback) calls `FUN_180001c30(slot)` when the slot's feature is null. That function reads the **current** global creation parameters, then calls `NVSDK_NGX_D3D11_CreateFeature` on the immediate context with flags `0x2b` (HDR, low-res motion vectors, inverted depth, sharpening; no auto-exposure).
- CONFIRMED the evaluate parameters are a main-thread global per slot. `SetDLSSEvaluateParametersExtInt` (`0x180001e70`) writes the slot's parameters; the render-thread event reads them later. `FUN_180001060` calls `NVSDK_NGX_D3D11_EvaluateFeature_C` with that slot's colour, output, depth and motion, plus jitter, sharpness, reset, motion-vector scale, and render-subrect width/height. It passes zero exposure texture and zero subrect base.
- CONFIRMED `SetCurrentNvGfxPresetExt` (`0x1800022a0`) writes the preset hints into DLSSImporter's single parameter block, then releases and recreates **every** live slot through `FUN_180001c30`, using whatever global creation parameters were set last.
- CONFIRMED `InitDLSSExt` (`0x180001800`) initialises once and is guarded by `0x18001eda4`. It uses app id `0x606c60b`, the `.\DLSSLogs` path and the Unity D3D11 device. `UnloadDLSS`/`UnityPluginUnload` destroys the parameters, releases all slots and shuts NGX down.

Consequences of sharing EFT's API with a second instance:

1. **Slot collision:** two `PrepareHandle` calls before the render thread has created the first feature return the same index. This happens whenever main and optic create a handle in the same frame (startup, resolution change, DLSS quality change). Both wrappers then evaluate one shared feature with mismatched sizes.
2. **Creation-parameter race (the open question): resolved, hazardous.** Creation reads the global parameters on the render thread, so any feature created after the other wrapper's `SetCreateDLSSFeatureParameters` in the same or the previous frame gets the wrong sizes. Creation can be triggered by the first evaluate after `PrepareHandle`, or by a release-and-recreate.
3. **Preset change:** `SetDLSSPreset` recreates the optic feature with the main sizes, or the main feature with the optic sizes, depending on which was set last.
4. **Evaluate parameters** are read on the render thread from main-thread globals. EFT already tolerates this for one camera because its resources are stable, but jitter and reset can be one frame stale.

**Verdict: do not drive the optic through `DLSSWrapper` or the `DLSSImporter` slot API.** They are unsafe for concurrent instances. The race is not occasional: it fires on every resolution, quality or preset change.

Safe route, CONFIRMED available: DLSSImporter re-exports the NGX entry points that are needed (`NVSDK_NGX_D3D11_AllocateParameters`, `GetCapabilityParameters`, `CreateFeature`, `EvaluateFeature_C`, `ReleaseFeature`, `DestroyParameters`, and the `NVSDK_NGX_Parameter_Set*`/`Get*` setters and getters). A small native shim (the sibling-DLL route that the FTFX prototype described) can resolve them with `GetModuleHandle("DLSSImporter")`/`GetProcAddress` and own an **independent parameter block and feature handle** on the same NGX instance. It creates, evaluates and releases on the render thread, with all values passed by value through `CommandBuffer.IssuePluginEventAndData`, the packet pattern already used by the `FTFXNrd` native shim. Nothing in EFT's slot table, global creation parameters or preset recreation can touch it. The shim requirements:

- Call `InitDLSSExt` (idempotent) before use, and use the shim only while it reports success.
- Read the preset with `GetCurrentNvGfxPresetExt` and write the `DLSS.Hint.Render.Preset.*` hints into the shim's own parameter block. Recreate the feature when the preset changes.
- Release the shim's feature before NGX shutdown. `UnloadDLSS` runs only at process exit or from `IsDLSSSupported` before NGX is loaded, so the shim only has to handle plugin teardown.
- Use the same flags (`0x2b`): HDR input, inverted depth and low-res motion vectors match the EFT optic camera conventions `[INFERENCE]`. The shim may choose sharpening and must pass its own `Reset`.
- `[INFERENCE]` Two features of different sizes on one NGX instance and device are a normal NGX use case (multiple viewports). Behaviour is unverified on this driver/DLL.

Unity's built-in `UnityEngine.NVIDIA` module is not an alternative: CONFIRMED there is no `nvunityplugin`/`NVUnityPlugin` native library in `Plugins/x86_64`.

## RenderDoc capture `F:\TarkovScopeCapture.rdc`

Captured 2026-10-28. Output is 2350×1425, the main view uses TAA (SS ratio 1, no DLSS in this frame), and the scope is a Razor HD Gen II 1-6x. The capture was replayed with `qrenderdoc --python`.

- CONFIRMED order: optic `Camera.Render` (event 1460) runs before the main `Camera.Render` (21331). The optic chain is: deferred → `MotionVectorsOpticPASS` (grass MVs, `GrassMotionVectorsOpticRT` 1024²) → PPv2 TAA (`Temporal Anti-aliasing History` 1024²) → `ChromaticAberration`, which writes the final `SSAAOpticCurrent`.
- CONFIRMED lens shader `CW FX/OpticSight`. The VS outputs `uv = meshUV*10 - 4.5`, so only the central tenth of the lens mesh UV range shows `_CamTex`, by bilinear mesh-UV sampling. It forces `z = 0.001`. The PS is `_CamTex * MaskScope.a * (1 - fade)`. There is no parallax or distortion term in the shader; mapping comes from the lens mesh UVs.
- CONFIRMED the lens is drawn **twice**: once in main forward transparents with the jittered projection at internal resolution (58597), and again in **`SSAAPropagator` → `OutputOptic`** (61698). `OutputOptic` runs **after** the upscaler (`SSAAImpl.RenderImage`, i.e. DLSS/FSR/bicubic) into the output-sized `SSAAPropagator0HDR`. It uses `nonJitteredProjectionMatrix`, a depth prepass (`SIGHT_DEPTH` = sight non-lens renderers, `WEAPON_DEPTH` = other weapon renderers) into `SSAAPropagatorDepth` at Screen size, and is skipped for thermal. Source: `SSAAPropagator.FillCommandBuffer` / `OnRenderImage`, which also handle the collimator renderer.
- CONFIRMED for this scope, the reticle (`scope_30mm_razor_hd_gen_2_1_6x24_mark`) is a main-camera sight material. It is drawn in main transparents (58620) and again in `OutputOptic` (61720), after the lens. It is **not** drawn in the optic camera. `OpticRetrice` covers other reticle types (ScopeData-dependent).
- MEASURED footprint, from the pixels that `OutputOptic` lens draw 61698 changes in `SSAAPropagator0HDR`: the visible eyepiece disc is 847×856 px at x 750–1596 and y 284–1139. That is 36.0% of the width, 60.1% of the height and 17.0% of the screen area. The full `_CamTex` square (UV 0–1, lens mesh NDC extent ÷ 10) spans about 1484×1500 px, so the mask shows only the central ~57% of the texture, about 585 texels across 850 px. The optic image is therefore magnified about 1.45× here; at 3840×2160 with the same framing it would be about 2.2×.

Consequence: the scope image **never passes through the main TAA/DLSS**. EFT pastes the optic's own 1024² TAA result over the upscaled frame. The internal-resolution lens draw (58597) is overwritten. The blurry look is optic TAA plus 1.45–2.2× bilinear magnification.

## Nsight C++ exports `F:\NsightWork\EFT_{001204,112537,115611}` (DLSS on)

In-game frames from 2026-10-29: 3840×2160 output, DLSS input 2560×1440 (Quality), scoped. I parsed the resource flow from the exported replay source; the exports contain no debug markers. All three frames show the same order. Event numbers below are from `EFT_112537`:

1. 723: the optic camera renders into `SSAAOpticCurrent` (1024²).
2. 5728: the main-pass lens draw reads `SSAAOpticCurrent` into the internal 2560×1440 target. `EFT_115611` has seven such lens-part draws.
3. 5768–5770: the main colour is copied to `SSAAPropagator Inpute Texture`. The DLSS copy pass writes `DLSSColorIn`/`DLSSMotionIn`/`DLSSDepthIn` (2560×1440). The NGX evaluation itself is not visible as D3D11 calls. `DLSSOut` (3840×2160) is then copied into `SSAAPropagator0HDR`.
4. 5771 onward: the depth prepass writes `Stub` + `SSAAPropagatorDepth` at 3840×2160 (sight and weapon depth).
5. 6012–6016: `OutputOptic` draws into `SSAAPropagator0HDR` with `SSAAPropagatorDepth`. Draw 6014 reads `SSAAOpticCurrent`, the lens pasted over the DLSS output. The neighbouring draws are other sight parts or the reticle.
6. Prism, bloom and the LDR chain follow.

CONFIRMED with DLSS: the optic image bypasses DLSS. The internal lens draw (step 2) is reconstructed by DLSS and then overwritten by `OutputOptic`. Plan (c) leaves the order unchanged; only the content at steps 1, 2 and 3 changes, and step 5 stops drawing the lens image.

## Feasibility

**(a) Footprint-matched resolution: feasible, low risk.** At ADS the camera is inactive. Project `OpticSight.LensRenderer.bounds` through the main camera to get the lens diameter in output pixels, quantize it with hysteresis, and call `OpticCameraManager.SetResolution(n)`. That method already rebinds `targetTexture` and `_CamTex`. On its own, cost scales with n²: at n=1440 the shading cost is about 2x today's `[INFERENCE]`. The stock TAA ghosting under sway remains.

**(b) DLSS on the optic: feasible, moderate risk, requires a native shim.** The native analysis removes the unknown about creation parameters, but it rules out reusing EFT's wrapper. Required pieces:

1. On the optic `PostProcessLayer`, keep TAA for jitter and disable its resolve. Capture the static `jitterPixelSpace` during the optic camera's own render.
2. A plugin-owned DLSS instance through a native shim over DLSSImporter's re-exported NGX entry points, with an independent parameter block and feature handle (see above). It is either a new export in `FTFXNrd` or a sibling DLL. The managed side does its own colour, depth and motion copy (EFT's `CopyDLSSResources` material is reusable for that copy pass) and controls `Reset` on ADS entry, scope swap, zoom step and cuts.
3. Choose the internal and output sizes. Use the `SSAAImpl`-style `camera.rect` sub-viewport inside an output-sized `SSAAOpticCurrent`, with DLSS placed where the TAA resolve would run, so the optic image effects (bloom, chromatic aberration, fisheye, tonemapping) run at output size on the upscaled HDR image. The exact insertion point in the optic image-effect chain still needs tracing.
4. Move the reticle draw after the upscale. Otherwise it is jitter-reconstructed with the background's motion vectors and smears under sway.
5. Exclude night-vision and thermal scopes, as the existing SSR optic policy does. Fall back to native when DLSS is unsupported or fails.
6. Audit optic consumers that assume the camera pixel size and the AA mode: SSR (`PrepareRaster` aaMode, trace cap from the optic input size), XeGTAO and SSCGI bindings, and DistantShadows optic buffers.

Expected cost `[INFERENCE]`: with DLSS Quality at a 1440 output, the internal size is about 960², close to today's 1024², plus one DLSS evaluation at 1440².

**(c) Composite through the main DLSS: feasible, preferred (implemented as Optic Lock).** Steps:

1. Pixel-lock the optic projection to the main internal grid and lens footprint, with an off-axis frustum plus the main jitter. EFT's order already renders the optic first.
2. Let the existing main-pass lens draw (58597) composite it 1:1.
3. Patch the lens-region MVs and depth into `DLSSWrapper.MotionVectorsBuffer`/`DepthBuffer` after `CopyDepthMotion`.
4. Stop `OutputOptic` from redrawing the lens image, but keep its post-upscale slot, non-jittered projection and weapon/sight depth prepass for the reticle/mark draw and the collimator.

This needs no native shim and no second DLSS feature. It also covers FSR2/FSR3. Reset still needs a transpile of `DLSSWrapper.OnRenderImage`'s hardcoded `reset = 0`.

## Validation path

1. DONE: Ghidra on `DLSSImporter.dll` (see above).
2. Editor bridge: measure the lens footprint and the RT-to-lens mapping with a test pattern in `_CamTex`.
3. Fixture: the shim creates a second NGX feature of a different size while EFT's main DLSS runs. Main output must be bit-stable with and without it, including across a main resolution, quality and preset change.
4. In-game: ADS entry, scope swap, variable zoom, sway and breathing, reticle stability, NV/thermal exclusion, main-DLSS regressions, GPU timing against the 1024 TAA baseline.
