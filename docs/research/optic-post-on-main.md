# Optic post on the main camera: feasibility study

Question: could EFT's optic camera skip its own post stack, so the stack runs once on the main camera over the combined (scope-composited) image?

Status: read-only study, concluded 2026-11-09. No code changes. Build EFT 0.16.9.40743, Unity 2022.3.43f1, D3D11.

Game facts are recorded in the knowledge base note `rendering/optic-and-main-post-chains.md` (SPT-Knowledge; the KB is at `$TARKOV_KB`). Tags: CONFIRMED (static decompile or prefab evidence, member IDs in the KB note), `[INFERENCE]`, UNVERIFIED.

## Verdict

1. **Colour-domain post already runs once on main.** Exposure, bloom, tonemap, grading, Prism and the LDR chain run after `OutputOptic` pastes the optic image inside `SSAAPropagator.FillCommandBuffer` (CONFIRMED). Optic Lock moves that paste earlier (`AfterForwardAlpha`) and keeps the property. Nothing to move.
2. **Class A stays on the optic camera.** These need the optic camera's own G-buffer, depth, normals, projection or history: deferred lighting, AmbientLight Stencil Shadow and Custom Ambient, PPv2 or FTFX SSR, TOD_Scattering, MBOIT_Scattering, VolumetricLightRenderer, grass motion vectors, optic motion capture, OpticRetrice, and the distant-shadow optic mask. FTFX XeGTAO would belong here too, but today it runs on main only (see "Goal behind the variant"). Over the disc, main's depth, normals and motion are the lens mesh (z=0.001), and main's projection is not the scope's (different eye at the scope pivot, scope FOV, 1.45–2.2x magnification), so none of these can run on main for the disc. Forward glass and transparents must stay on the optic: they blend over the optic's own fogged opaque colour with the optic depth test. Merging into one G-buffer would need every EFT lighting, ambient, decal and reflection shader to be dual-projection aware. Out of reach.
3. **Class B items still run on the optic.** These are the ChromaticAberration component (prefab-enabled, a legacy MonoBehaviour and not PPv2; a pre-magnification scope artefact), the per-scope Tonemapping, UltimateBloom, BloomOptimized, CC_FastVignette and Fisheye (only when `ScopeData.PostEffectsData` enables them; with Tonemapping on, the disc is tonemapped twice, natively too), Undithering (mirrored), and NV and thermal (scope-only by design; Optic Lock already excludes them). Skipping these saves a few n² passes `[INFERENCE, unmeasured]` and changes the look. The expensive optic work (FTFX SSR at n²) is class A, so it is not affected by this class.
4. **Constraint for any "no post on optic" mode.** Never disable the optic `PostProcessLayer`. Keep `antialiasingMode` TAA and `DisableTAAResolvePass(true)`: jitter, MotionVectors `depthTextureMode`, Optic Lock's projection lock and motion capture, and FTFX's aaMode and NRD basis all depend on it. The lever is per-effect `enabled` or component `enabled`, the pattern `OpticCameraManager.SetSSR` already uses.
5. **Open items** (each one settles a part of the verdict):
   - Runtime dump of the optic `PostProcessVolume` blended settings, including global volumes (volumeLayer Everything; UNVERIFIED that they blend).
   - Main Cam2 component order in the live build (AssetRipper dump only; build identity not proven).
   - `SSAAImpl` AfterForwardAlpha copy contents.
   - Which scopes set `PostEffectsData` Tonemapping and Bloom (bundle scan).
   - Optic-side GPU cost of AO, SSR and CA (scoped on/off timing).
   - The recomp editor was opened (PID 13952), but no bridge snapshot was taken (`F:\TarkovUnity3\Library\TarkovRebuildBridge.json` did not exist).

## What this means for the mod

- No change to the current Optic Lock architecture. The optic image is already composited once, on main, before the main post chain.
- If a per-scope saving is wanted later, the candidates are the class B components above, toggled per scope. Measure first (open item 5). Do not disable the optic `PostProcessLayer`.
- Any SSR or AO change on the optic changes class A work and needs the optic camera's own buffers; it is not a post-on-main change.

## Variant: merge the optic G-buffer, depth and motion into main after the main G-buffer pass

Idea (2026-11-09): the optic camera renders only its G-buffer; main copies the optic G-buffer, depth and motion into the disc after its own G-buffer pass, lights and post-processes once, and the optic renders only the passes that must come later (transparents).

- **Data transfer is easy.** While locked the optic RT lattice is the main internal lattice over the disc (`t = floor(s) − Og`, design §10 items 2–3), so the copy is an integer-offset texel copy without resampling (CONFIRMED by the lock's construction).
- **Position reconstruction is the blocker.** Every pass after the G-buffer reconstructs world position from depth with the main camera's matrices: Unity deferred lights, screen-space shadows, deferred reflections, Custom Ambient and Stencil Shadow, TOD/MBOIT scattering, volumetric lights, FTFX XeGTAO and SSR. A disc pixel shows a point seen from the scope pivot with 1.45–2.2x magnification; that point is not on the main eye's ray through the pixel, so no depth value reproduces it. With main's ray and the optic's distance the error is about `d · tan(α) · (1 − 1/m)` (α = angle from the disc centre in main, m = magnification): about 13 m at 300 m, α = 5°, m = 2 `[INFERENCE, geometry]`. Shadows, point and spot lights and fog land in the wrong places.
- **Depth values are in another space.** Optic depth uses the optic near/far/projection; main draws after the merge (lens passes, transparents near the scope, decals) would depth-test against values that mean something else.
- **The light loop is native.** Built-in deferred draws point/spot light volumes in main's view and stencil-tests them against main depth; the light set, volumes and shadow cascades are main's. Shaders can be swapped (`GraphicsSettings` deferred shading/reflection/screen-space shadow slots) to select optic matrices per pixel, but which light volumes cover a disc pixel and which shadow map is bound is decided natively, with no managed hook `[INFERENCE: built-in pipeline behaviour, not traced in UnityPlayer.dll]`. Using main's cascades for the disc would also lower shadow quality at scope range compared with the optic's own narrow-frustum shadow maps.
- **Transparents need the lit opaque under them.** Optic glass, water and particles blend over the optic's lit, fogged opaque colour and test against optic depth. After the merge that colour exists only after main lighting, but the optic camera renders before main and `Camera.Render` cannot be split; the built-in `CommandBuffer` has no culled `DrawRenderers`. A separate transmittance layer works for alpha and additive blending, but not for grab-pass, refraction or multiplicative shaders.
- **The saving is smaller than the work.** The optic still culls, renders shadow maps and draws its G-buffer, which is probably most of its cost `[INFERENCE, unmeasured]`. The merge would only save the optic's lighting, ambient, AO, SSR and fog over about the disc area.

Verdict: not feasible without replacing EFT's lighting chain and the native light loop. Two smaller steps:

1. **Measure** the optic camera's GPU and CPU split (culling, shadows, G-buffer, lighting, AO/SSR) while scoped, before any restructuring.
2. **Main disc cull** `[UNVERIFIED]`: while locked, main shades the world behind the eyepiece and the composite then overwrites it. Writing the lens depth (stencil-limited) at main `BeforeGBuffer` could skip main G-buffer and lighting work over the disc. Still to check: whether Unity's deferred lighting skips depth-only pixels, the effect on main AO/SSR next to the disc, and the `OutputOptic` depth prepass.

## Goal behind the variant: AO and SSR in the scope

- **Optic AO is missing everywhere.** FTFX XeGTAO binds only `CameraManager.Camera`: `XeGTAOIntegration.AfterSettings` keys bindings on the `CameraManager` instance, and `BeforeCamera` records only for `binding.Camera` (CONFIRMED, SPT-FuckTheseFX `Source/Occlusion/XeGTAOIntegration.cs:73-128`). The native HBAO / AmbientOcclusion components live on main, and the optic prefab has none, so vanilla has no optic AO either.
- **One shared pass cannot work, for timing reasons.** XeGTAO acts inside the lighting stage: it composites at `BeforeReflections` and feeds Custom Ambient (`AfterLighting`). The optic camera finishes its lighting before main's G-buffer exists, and multiplying the composited colour by AO later would also darken direct light. SSR rays cannot cross between the two views either.
- **Recommended route: a second XeGTAO instance on the optic camera.** The per-camera parts already exist: `CameraOcclusion` per camera, the per-(material, camera) Custom Ambient variant and `EligibleAmbient(camera)`. Bind the optic camera with the same eligibility as the optic SSR (no night or thermal) and pass `mainCamera = false`, so contact GI and the diagnostics stay main-only. The cost is about the optic's pixel count, which under Optic Lock is about the disc area; the RT corners outside the disc are depth-masked and could be skipped.
- **Projection pitfall (CONFIRMED by code).** `_XeNDCToView` uses only `m00`, `m11`, `m02` and `m12` (`OcclusionPipeline.cs:73`). Optic Lock's projection mixes x and y (`OpticLockMath.LockedProjection`: `r[0,c] = m00·ps[0,c] + m01·ps[1,c] + …`), so `m01`/`m10` are non-zero whenever the lens `J` has off-diagonal terms (roll, oblique lens). The optic AO then needs a full inverse projection. FTFX SSR already uses `projection.inverse` (`SsrReflectionPipeline.cs:160`) and is unaffected.

## Related

- `optic-dlss.md` (this folder): the research record for the scope path under DLSS.
- SPT-Knowledge notes: `rendering/optic-and-main-post-chains.md`, `rendering/optic-dlss-scope-placement.md`, `rendering/optic-lock-pixel-locked-scopes.md`, `rendering/secondary-cameras-and-cubemaps.md`.
