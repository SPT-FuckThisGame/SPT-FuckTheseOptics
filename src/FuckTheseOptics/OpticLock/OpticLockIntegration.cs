using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BSG.CameraEffects;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace FuckTheseOptics.OpticLock;

// Pixel-locked optic rendering (docs/design.md, "Pixel-locked optics"). While an ordinary magnified scope is active the optic
// camera renders into an RT whose pixels coincide 1:1 with the main camera's internal pixel grid over the eyepiece disc,
// the main pass composites that RT 1:1 (so TAA/DLSS see it) and OutputOptic stops pasting the old lens image.
// With temporal anti-aliasing the optic's own TAA resolve is disabled and its motion vectors feed the
// main motion-vector texture over the disc; while locked the optic's grass motion blend is off.
//
// Driven by Plugin: Initialize(shader) once, Update() once per frame, Dispose() on shutdown. Any failure latches the feature
// off for the session (one logged error); the native optic then resumes.
internal sealed class OpticLockIntegration : IDisposable
{
    private const string LensShaderName = "CW FX/OpticSight";
    private const string GlassShaderName = "CW FX/OpticLens";
    private const string NativeMaskName = "Optic Culling Mask";

    // Frames a discontinuity is held: the render thread lags the main thread by up to a frame.
    private const int ResetHold = 2;

    // Stencil-boundary measurement (shader pass Composite): angular sectors, the fade width, the black margin between the fade and
    // the boundary, and the ring around last frame's boundary in which pixels still record their radius (all internal pixels).
    // The margin keeps the upscaler from reconstructing faded scope content into the first output pixel outside the EdgeMask
    // stencil (the bright 1 px rim of design.md section 10, item 13).
    private const int EdgeSectors = 256;
    private const float EdgeFadePixels = 4f;
    private const float EdgeMarginPixels = 2f;
    private const float EdgeRingPixels = 8f;
    private const string EdgeReadName = "_FtoEdgeRead";

    private static readonly uint[] EdgeZero = new uint[EdgeSectors];
    private static readonly int MaskTexId = Shader.PropertyToID("_MaskTex2");
    private static readonly int SwitchId = Shader.PropertyToID("_SwitchToSight");
    private static readonly int OpticTexId = Shader.PropertyToID("_FtoOpticTex");
    private static readonly int MaskScopeId = Shader.PropertyToID("_FtoMaskScope");
    private static readonly int S0Id = Shader.PropertyToID("_FtoOpticS0");
    private static readonly int JinvId = Shader.PropertyToID("_FtoOpticJinv");
    private static readonly int ParamsId = Shader.PropertyToID("_FtoOpticParams");
    private static readonly int ScalesId = Shader.PropertyToID("_Scales");
    private static readonly int ShiftsId = Shader.PropertyToID("_Shifts");
    private static readonly int ShiftDirectionId = Shader.PropertyToID("_ShiftDirection");
    private static readonly int FrameId = Shader.PropertyToID("_FtoOpticFrame");
    private static readonly int TemporalId = Shader.PropertyToID("_FtoOpticTemporal");
    private static readonly int MotionTexId = Shader.PropertyToID("_FtoOpticMotionTex");
    private static readonly int SourceMotionId = Shader.PropertyToID("_FtoOpticSrcMotion");
    private static readonly int MaskS0Id = Shader.PropertyToID("_FtoOpticMaskS0");
    private static readonly int MaskJinvId = Shader.PropertyToID("_FtoOpticMaskJinv");
    private static readonly int NonJitteredVpId = Shader.PropertyToID("_NonJitteredVP");
    private static readonly int PreviousVpId = Shader.PropertyToID("_PreviousVP");
    private static readonly int EdgeInsetId = Shader.PropertyToID("_FtoEdgeInset");
    private static readonly int BlendGrassMvId = Shader.PropertyToID("_BlendGrassMv");
    private static readonly int EdgeId = Shader.PropertyToID("_FtoOpticEdge");
    private static readonly int WorldSpaceCameraPosId = Shader.PropertyToID("_WorldSpaceCameraPos");
    private static readonly int RetriceScaleId = Shader.PropertyToID("_Scale");
    private static readonly int RetriceProjectionId = Shader.PropertyToID("_NonJitteredProj");
    private static readonly int ReticleBaseId = Shader.PropertyToID("_FtoReticleBase");
    private static readonly int ReticleCoverId = Shader.PropertyToID("_FtoReticleCover");

    // Reticle targets are 8-bit linear: every ScopeReticle in this build (13, all Custom/Crossfair) outputs UNorm8 vertex colour times
    // _Color (1, 1, 1, 1), never above 1 (bundle scan 2026-11-07, docs/design.md item 15). 4x MSAA keeps strokes of 0.25 px and wider
    // continuous (sample rows 0.25 px apart); the multisampled target (4 bytes per sample) stays 4x up to 2048, else 2x.
    private const RenderTextureFormat ReticleFormat = RenderTextureFormat.ARGB32;
    private const long ReticleSampleBudget = 64L << 20;

    // Why the feature is off (start-up failure or latched runtime failure), for the report. Survives Dispose.
    private static string _failure;

    private readonly string _harmonyId;
    private Harmony _harmony;
    private Material _material;
    private LensCalibration _calibration;
    private int _compositePass;
    private int _edgeMaskPass;
    private int _depthMaskPass;
    private int _copyPass;
    private int _motionPass;
    private int _reticleScalePass;
    private int _reticleAddPass;
    private AccessTools.FieldRef<SSAA, SSAAPropagator> _propagatorOf;
    private AccessTools.FieldRef<SSAAPropagator, Renderer> _lensOf;
    private AccessTools.FieldRef<OpticRetrice, CommandBuffer> _retriceCommandsOf;
    private AccessTools.FieldRef<OpticRetrice, Camera> _retriceCameraOf;
    private AccessTools.FieldRef<OpticRetrice, Material> _retriceMaterialOf;
    private AccessTools.FieldRef<OpticRetrice, float> _retriceScaleOf;
    private bool _ready;
    private bool _failed;
    private int _rejectedLens;
    private string _rejection;
    private Camera _cachedOptic;
    private NightVision _night;
    private ThermalVision _thermal;

    // Activation waits until the lens's quantized RT size need has not changed for SettleSeconds. During aim-in (and zoom) the need
    // changes every frame; growing at once re-created the optic RT (SetResolution), the motion target and the reticle targets on
    // every 16 px step, a burst of allocations over the transition. Any change restarts the wait, not only growth: a need that
    // peaked early (oblique lens while the scope comes up) and then shrank passed a grow-only check while the scope was still
    // moving, and the lock then grew on every step of the rest of the aim-in. The native optic shows until then.
    private const float SettleSeconds = 0.1f;
    private int _settleLens;
    private int _settleSize;
    private int _settleLast;
    private float _settleSince;
    private float _settleBegan;

    // Debug logging only: resizes and Updates without a render-time need while locked, and the lock start, reported when the lock ends.
    private int _resizes;
    private int _missedNeed;

    // Shrinking waits until the smaller size has held for ShrinkSeconds; growth stays immediate (the disc must fit). An external
    // user's log (2026-11-08) showed 20-23 resizes per lock starting and ending at 736 px with a render-time need every frame: the
    // render-time need itself swung past the 75% shrink threshold and back, so grow/shrink alternated through the aim.
    private const float ShrinkSeconds = 0.5f;
    private float _shrinkSince = -1f;

    // A second growth within GrowWindowSeconds of the last means the disc is still moving (head turn or stance change while aimed):
    // the lock parks at its current size and re-locks through the settle (_resettle), the native optic shows meanwhile. Growing at
    // once re-created the optic RT on almost every frame of the swing, up to 3328 px on a 1728x972 view (user debug log 2026-11-08:
    // 225 and 122 resizes in two locks, heavy frame drops on head turns and prone to crouch).
    private const float GrowWindowSeconds = 0.25f;
    private float _lastGrow = -1f;
    private bool _resettle;
    private int _lockFrame;
    private Shader _verifiedLensShader;

    // A lens waits for the settle: its fields are set (as in TryActivate) so the main camera's pre-cull can measure the render-time
    // need into _renderNeed. The Update-time pose lags EFT's aim animation (see _renderNeed), so its need stopped growing at aim-in
    // start and the settle passed 0.1 s in, while the render-time disc was still growing.
    private bool _pending;

    // Aim-out keeps the optic RT at this feature's size (parked) and keeps every GPU resource (_holding): re-creating them on each
    // aim-in was the remaining stutter after the settle fix (user video 2026-11-08: one burst per aim-in, at activation). The native
    // size comes back when the native optic itself is shown for UnparkSeconds (an unsupported scope), or with ReleaseAll.
    private const float UnparkSeconds = 0.25f;
    private OpticCameraManager _parkedManager;
    private int _parkedNative;
    private int _parkedLens;
    private float _nativeSince = -1f;
    private bool _holding;

    // Active state.
    private bool _active;
    private Camera _main;
    private Camera _optic;
    private OpticCameraManager _manager;
    private OpticSight _sight;
    private MeshRenderer _lens;
    private Transform _lensTransform;
    private Mesh _lensMesh;
    private MaterialPropertyBlock _lensBlock;
    private Material _lensMaterial;
    private Texture _maskTexture;
    private SSAA _ssaa;
    private PostProcessLayer _mainLayer;
    private PostProcessLayer _opticLayer;

    // The visible eyepiece plane: the calibrated lens frame after the native vertex scale/shift, fixed per lens material.
    private LensFrame _plane;
    private float _maskRadius;
    private float _depthRadius;
    private float _fadeScale = 1f;
    private int _nativeResolution;
    private int _size;

    /// <summary>
    /// Scope glass renderers (<c>CW FX/OpticLens</c>) of the locked scope, collected at activation by <see cref="CollectGlass"/>. They draw
    /// after the back lens and inside the lens stencil, where the composite overwrites them, but FSR2/FSR3's reactive mask sees them.
    /// </summary>
    private readonly List<Renderer> _glass = new(4);

    /// <summary>Renderers hidden for <see cref="_hiddenFor"/>'s current cull (see <see cref="HideNativeLens"/>); empty otherwise.</summary>
    private readonly List<Renderer> _hidden = new(4);

    /// <summary>Reused buffer for <see cref="CollectGlass"/>.</summary>
    private readonly List<Renderer> _scratch = new(64);

    /// <summary>The camera whose pre-render restores <see cref="_hidden"/>.</summary>
    private Camera _hiddenFor;

    /// <summary>Cached <see cref="Camera.onPreRender"/> subscription (one allocation at start).</summary>
    private Camera.CameraCallback _onPreRender;

    // Largest disc extent seen at render time (optic pre-cull) since the last Update. EFT's weapon animation moves the
    // scope into its aimed pose after Update, so geometry computed in Update underestimates the disc by 14-19%
    // (measured live @ 0.16.9.40743); only the render-time value may size the RT.
    private int _renderNeed;
    private OpticLockDebugView _view;
    private CommandBuffer _mainCommands;
    private CommandBuffer _maskCommands;
    private CommandBuffer _nativeMask;

    // Camera-relative pose the main composite was last recorded with (see RecordMain). The command buffer is re-recorded at every
    // main pre-cull while the pose is available (and once more when it stops being), so it always matches this frame's transforms.
    private bool _mainPrecise;
    private Matrix4x4 _mainModel;
    private Matrix4x4 _mainView;

    // Geometry of the lens as seen by the main camera: the optic's pre-cull pose (RT lattice) and the main render's pose (masks).
    private Matrix4x4 _mainProjection;
    private bool _mainProjectionValid;
    private LensGeometry _opticGeometry;
    private LensGeometry _maskGeometry;
    private bool _opticGeometryValid;
    private bool _maskGeometryValid;

    // The optic's native non-jittered projection at its last lock (with _opticGeometry), for the reticle's own locked projection.
    private Matrix4x4 _lockedNative;

    // Temporal inputs (TAA, DLSS, FSR): optic motion capture and main motion patch.
    private bool _temporal;
    private bool _resolveDisabled;
    private bool _captureInstalled;
    private RenderTexture _opticMotion;
    private CommandBuffer _captureCommands;

    // Supersampled reticle (RecordReticle): one multisampled target drawn twice and resolved into base (cleared black) and
    // cover (cleared white), all covering the optic RT square at reticleSize. At that size a null samples target means no MSAA.
    // reticleFrame: frame the reticle was last recorded for (-1: not recorded, the native draw stays in the optic RT).
    private OpticRetrice _retrice;
    private RenderTexture _reticleSamples;
    private RenderTexture _reticleBase;
    private RenderTexture _reticleCover;
    private int _reticleSize;
    private int _reticleFrame = -1;

    // Pixel jitter of the last locked optic render; the disc centre sJ = s0 + jitter follows the jittered content.
    private Vector2 _jitter;
    private int _opticFrame = -1;
    private int _resetFrames;
    private int _ogLastX;
    private int _ogLastY;
    private int _ogPrevX;
    private int _ogPrevY;
    private int _dogX;
    private int _dogY;
    private bool _ogValid;
    private bool _resetNow;

    // GPUInstancer's optic grass motion vectors: the native _NonJitteredVP and _PreviousVP recorded in Update, held
    // until the optic layer's pre-cull can publish the matrices that match the (possibly locked) optic projection.
    // Locked, the previous VP is the non-jittered GPU VP published at the previous locked optic render.
    private Camera _grassCamera;
    private PostProcessLayer _grassLayer;
    private Matrix4x4 _nativeGrassVp;
    private Matrix4x4 _nativeGrassPreviousVp;
    private Matrix4x4 _lastLockedGrassVp;
    private bool _grassPending;
    private bool _lastLockedGrassValid;
    private int _lastLockedGrassFrame;

    // Set to 0 while locked; the value found before the override (GPUInstancer's: 1 with grass motion data, 0 without, e.g. the
    // hideout) is restored at the main pre-cull, on deactivation and on dispose.
    private bool _blendOverridden;
    private float _nativeBlend;

    // Stencil-boundary measurement: written is cleared and filled by the composite, then copied into read, which the next
    // frame's composite samples. Readable only when the previous frame's composite also ran (edgeFrame is the last such frame).
    private GraphicsBuffer _edgeRead;
    private GraphicsBuffer _edgeWrite;
    private int _edgeFrame = -1;
    private bool _edgeReadable;

    internal OpticLockIntegration(string harmonyId)
    {
        _harmonyId = harmonyId;
    }

    internal static OpticLockIntegration Instance { get; private set; }

    // shader: the Optic Lock bundle's shader; the plugin owns the bundle and outlives this feature.
    internal void Initialize(Shader shader)
    {
        try
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                throw new NotSupportedException("Optic Lock requires the pinned D3D11 path.");
            }

            if (typeof(PostProcessLayer).Module.ModuleVersionId != new Guid("bb1716ca-81b5-4288-9a04-95ef431a6ddf"))
            {
                throw new NotSupportedException("Unsupported post-processing ABI; expected EFT 40743.");
            }

            if (shader == null || !shader.isSupported) throw new InvalidOperationException("Optic Lock shader missing or unsupported.");
            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _compositePass = _material.FindPass("Composite");
            _edgeMaskPass = _material.FindPass("EdgeMask");
            _depthMaskPass = _material.FindPass("DepthMask");
            _copyPass = _material.FindPass("Copy");
            _motionPass = _material.FindPass("Motion");
            _reticleScalePass = _material.FindPass("ReticleScale");
            _reticleAddPass = _material.FindPass("ReticleAdd");
            int calibratePass = _material.FindPass("Calibrate");
            if (_compositePass < 0 || _edgeMaskPass < 0 || _depthMaskPass < 0 || calibratePass < 0 || _copyPass < 0 || _motionPass < 0 ||
                _reticleScalePass < 0 || _reticleAddPass < 0)
            {
                throw new MissingMemberException("Optic Lock shader passes; rebuild assets/" + OpticLockBundle.FileName + " with scripts/Build-Assets.ps1");
            }

            _calibration = new LensCalibration(_material, calibratePass);
            _propagatorOf = AccessTools.FieldRefAccess<SSAA, SSAAPropagator>("_prop");
            _lensOf = AccessTools.FieldRefAccess<SSAAPropagator, Renderer>("_opticLensRenderer");
            _retriceCommandsOf = AccessTools.FieldRefAccess<OpticRetrice, CommandBuffer>("_commandBuffer");
            _retriceCameraOf = AccessTools.FieldRefAccess<OpticRetrice, Camera>("_camera");
            _retriceMaterialOf = AccessTools.FieldRefAccess<OpticRetrice, Material>("_material");
            _retriceScaleOf = AccessTools.FieldRefAccess<OpticRetrice, float>("_scale");
            var onPreCull = AccessTools.DeclaredMethod(typeof(PostProcessLayer), "OnPreCull", Type.EmptyTypes);
            if (onPreCull == null || onPreCull.IsStatic || onPreCull.ReturnType != typeof(void))
            {
                throw new MissingMethodException("PostProcessLayer.OnPreCull()");
            }

            var fill = AccessTools.DeclaredMethod(typeof(SSAAPropagator), "FillCommandBuffer",
                new[] { typeof(CommandBuffer), typeof(RenderTargetIdentifier), typeof(RenderTargetIdentifier) });
            var render = AccessTools.DeclaredMethod(typeof(SSAAPropagator), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });
            if (fill == null)
            {
                throw new MissingMethodException("SSAAPropagator.FillCommandBuffer(CommandBuffer, RenderTargetIdentifier, RenderTargetIdentifier)");
            }

            if (render == null) throw new MissingMethodException("SSAAPropagator.OnRenderImage(RenderTexture, RenderTexture)");
            var clearMotion = AccessTools.DeclaredMethod(typeof(GPUInstancer.GPUInstancerManager),
                nameof(GPUInstancer.GPUInstancerManager.ClearMotionVectorData), Type.EmptyTypes);
            if (clearMotion == null) throw new MissingMethodException("GPUInstancer.GPUInstancerManager.ClearMotionVectorData()");
            var retricePreCull = AccessTools.DeclaredMethod(typeof(OpticRetrice), nameof(OpticRetrice.OnPreCull), Type.EmptyTypes);
            if (retricePreCull == null) throw new MissingMethodException("EFT.CameraControl.OpticRetrice.OnPreCull()");
            _harmony = new Harmony(_harmonyId);
            _harmony.Patch(onPreCull, postfix: new HarmonyMethod(typeof(OpticLockHooks), nameof(OpticLockHooks.AfterPreCull)));
            var lensDraw = new HarmonyMethod(typeof(OpticLockHooks), nameof(OpticLockHooks.ReplaceLensDraw));
            _harmony.Patch(fill, transpiler: lensDraw);
            _harmony.Patch(render, transpiler: lensDraw);
            _harmony.Patch(clearMotion, transpiler: new HarmonyMethod(typeof(OpticLockHooks), nameof(OpticLockHooks.ReplaceGrassVp)));
            _harmony.Patch(retricePreCull, postfix: new HarmonyMethod(typeof(OpticLockHooks), nameof(OpticLockHooks.AfterRetricePreCull)));
            _onPreRender = OnCameraPreRender;
            Camera.onPreRender += _onPreRender;
            Instance = this;
            _ready = true;
        }
        catch (Exception exception)
        {
            _failure = exception.Message;
            Dispose();
            throw;
        }
    }

    // Once per frame from Plugin.Update.
    internal void Update()
    {
        if (!_ready) return;
        try
        {
            if (_failed || !Settings.OpticLockEnabled.Value)
            {
                _settleLens = 0;
                if (_active) Deactivate(false, _failed ? "feature failed" : "feature turned off");
                else if (_pending) Clear();
                ReleaseAll();
                return;
            }

            _calibration.Poll();
            if (!TryScene(out var scene))
            {
                _settleLens = 0;
                if (_active) Deactivate(true, _sceneMiss);
                else if (_pending) Clear();
                TrackNative();
                return;
            }

            // Free look while aimed: the scope swings across the screen and its disc size changes every frame (user debug log
            // 2026-11-08: 122 and 225 resizes per lock while turning the head). Not locked meanwhile: the native optic shows, the
            // parked RT stays (no unpark resize), and the next lock waits for the settle because EFT also eases the FOV back.
            if (HeadTurned())
            {
                _settleLens = 0;
                _resettle = true;
                if (_active) Deactivate(true, "free look");
                else if (_pending) Clear();
                _nativeSince = -1f;
                return;
            }

            if (_active && !Matches(scene))
            {
                Deactivate(true, MismatchReason(scene));
                return;
            }

            // Not locked yet: while waiting for the settle the parked size is wanted; otherwise (rejected lens, calibration pending)
            // the native optic is on screen.
            if (!_active && !TryActivate(scene))
            {
                if (_pending) _nativeSince = -1f;
                else TrackNative();
                return;
            }

            _nativeSince = -1f;
            Tick();
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    // Latches the feature off for the session and logs once; the native optic resumes through Deactivate in the next Update.
    internal void Fail(Exception exception)
    {
        if (_failed) return;
        _failed = true;
        _failure = exception.Message;
        Plugin.Log.LogError("Optic Lock failed and was disabled for this session; the native optic resumes. " + exception);
    }

    internal bool OutputOpticLocked(Renderer renderer) => _active && ReferenceEquals(renderer, _lens);

    // Postfix of OpticRetrice.OnPreCull, and again right after this feature locks the optic projection (docs/design.md, Optic Lock
    // item 15): their order on the optic camera is not fixed, and the reticle must use this frame's locked projection. The native
    // reticle mesh is drawn into the optic RT without anti-aliasing; natively the optic TAA resolve and the bilinear magnification
    // hid that, and the optic image never passed through the main upscaler. Locked, the RT goes through TAA/DLSS/FSR, which cannot
    // reconstruct an unjittered sub-pixel line, so first focal plane reticles at low zoom broke up. The "Retrice Buffer" is
    // therefore re-recorded: the same draw (same _Scale, same _NonJitteredProj, same material) no longer touches the optic RT but
    // goes twice into a multisampled target that covers the same RT square at about output resolution, cleared black (A) and white
    // (B). OutputOptic composites it after the upscaler as dst * (B - A) + A (DrawOutputLens), exact per channel for any
    // fixed-function blend that does not read destination alpha (opaque, alpha, additive, multiply), with coverage-weighted edges.
    internal void RecordReticle(OpticRetrice retrice)
    {
        if (!_active || !ReferenceEquals(_retriceCameraOf(retrice), _optic)) return;
        _retrice = retrice;
        var renderer = retrice.Renderer;
        var commands = _retriceCommandsOf(retrice);
        float scale = _retriceScaleOf(retrice);
        if (!retrice.CanUpdate || renderer == null || commands == null || _optic.pixelWidth != _size || _optic.pixelHeight != _size ||
            !_opticGeometryValid || !(scale > 0f))
        {
            _reticleFrame = -1;
            return;
        }

        // The locked projection of this optic render, with its disc offset k divided by the shader's _Scale (OpticLockMath.ReticleProjection).
        OpticLockMath.Origin(_opticGeometry.S0, _size, out int ogx, out int ogy);
        var projection = OpticLockMath.ReticleProjection(_lockedNative, _opticGeometry.J, _opticGeometry.S0, ogx, ogy, _size, scale);
        var material = _retriceMaterialOf(retrice);
        commands.Clear();
        commands.SetGlobalFloat(RetriceScaleId, scale);
        commands.SetGlobalMatrix(RetriceProjectionId, GL.GetGPUProjectionMatrix(projection, true));
        if (!EnsureReticleTargets(ReticleTargetSize()))
        {
            // No multisampling at this size: the native draw into the optic RT, with the corrected projection.
            commands.DrawRenderer(renderer, material, 0, 0);
            _reticleFrame = -1;
            return;
        }

        DrawReticleSamples(commands, renderer, material, Color.clear, _reticleBase);
        DrawReticleSamples(commands, renderer, material, Color.white, _reticleCover);
        commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
        _reticleFrame = Time.frameCount;
    }

    // OutputOptic composites the reticle only when it was recorded for the optic render the image comes from.
    private bool ReticleLive => _reticleFrame >= 0 && _reticleFrame == _opticFrame;

    private void DrawReticleSamples(CommandBuffer commands, Renderer renderer, Material material, Color clear, RenderTexture resolved)
    {
        // The RenderTexture overload: with (colour, BuiltinRenderTextureType.None) a multisampled colour target is rejected inside a
        // camera command buffer and the draw lands in the camera target with this target's viewport (Editor repro 2026-11-07).
        commands.SetRenderTarget(_reticleSamples);
        commands.ClearRenderTarget(false, true, clear);
        commands.DrawRenderer(renderer, material, 0, 0);
        commands.ResolveAntiAliasedSurface(_reticleSamples, resolved);
    }

    // The RT square at output resolution: the upscale factor is output (screen) over internal (main camera) pixels. Only the
    // sharpness depends on it; the composite maps by viewport uv.
    private int ReticleTargetSize()
    {
        float scale = Math.Max(1f, Screen.width / (float)Math.Max(1, _main.pixelWidth));
        return Math.Min(OpticLockMath.MaxSize, (int)Math.Ceiling(_size * scale));
    }

    // Allocates only when the size changed. False: no multisampling at this size, the native reticle draw stays in the optic RT.
    private bool EnsureReticleTargets(int size)
    {
        if (_reticleSize == size) return _reticleSamples != null;
        ReleaseReticleTargets();
        _reticleSize = size;
        int samples = ReticleSamples(size);
        if (samples < 2) return false;
        _reticleBase = NewTarget("reticle base", ReticleFormat, size, FilterMode.Bilinear);
        _reticleCover = NewTarget("reticle cover", ReticleFormat, size, FilterMode.Bilinear);
        _reticleSamples = NewTarget("reticle samples", ReticleFormat, size, FilterMode.Point, samples);
        _material.SetTexture(ReticleBaseId, _reticleBase);
        _material.SetTexture(ReticleCoverId, _reticleCover);
        return true;
    }

    private static int ReticleSamples(int size)
    {
        int samples = 4;
        while (samples > 2 && (long)size * size * 4 * samples > ReticleSampleBudget) samples >>= 1;
        var descriptor = new RenderTextureDescriptor(size, size, ReticleFormat, 0) { msaaSamples = samples };
        return SystemInfo.GetRenderTextureSupportedMSAASampleCount(descriptor);
    }

    private void ReleaseReticleTargets()
    {
        if (_material != null)
        {
            _material.SetTexture(ReticleBaseId, null);
            _material.SetTexture(ReticleCoverId, null);
        }

        Drop(ref _reticleSamples);
        Drop(ref _reticleBase);
        Drop(ref _reticleCover);
        _reticleSize = 0;
        _reticleFrame = -1;
    }

    internal bool TryGetCaptureState(out OpticLockCaptureState state)
    {
        state = default;
        if (!_ready || !_active || !_ogValid || !_opticGeometryValid || !_maskGeometryValid || _optic == null) return false;
        state = new OpticLockCaptureState
        {
            Size = _size,
            OgX = _ogLastX,
            OgY = _ogLastY,
            OgPrevX = _ogPrevX,
            OgPrevY = _ogPrevY,
            Discontinuity = _resetNow,
            RenderedThisFrame = _opticFrame == Time.frameCount,
            S0Optic = _opticGeometry.S0,
            JOptic = _opticGeometry.J,
            S0Main = _maskGeometry.S0,
            JMain = _maskGeometry.J,
            Jitter = _jitter,
            MaskRadius = _maskRadius,
            OpticColor = _optic.targetTexture,
            OpticMotion = _opticMotion
        };
        return true;
    }

    // OutputOptic replacement (SSAAPropagator.FillCommandBuffer, recorded inside the main layer's pre-cull every frame): the lens
    // passes the composite leaves to the native path after the upscaler. Stencil (0, 1), the soft dark edge (EdgeMask, like the
    // native image pass; it skips itself while the composite is skipped, _FtoOpticParams.z < 0: the main buffer then still holds the
    // native lens image), the window multiply (3) and the reticle (4). While the camera-relative lens pose is available the passes are
    // drawn with it: the device view is the camera-relative one and the lens mesh carries the camera-relative model. The reticle pass
    // fades the mark by the angle between the lens and normalize(_WorldSpaceCameraPos - lens origin), so the camera position is set to
    // the camera-relative origin (zero) for these draws; with the world value the reticle turned black depending on the aim direction.
    // SetViewMatrix does not touch _WorldSpaceCameraPos and CommandBuffer.SetGlobalVector reaches the builtin (checked in the 2022.3.43f1
    // Editor). The projection these shaders use here is the global NonJitteredProj, which stays. The camera's own view and position
    // are restored afterwards.
    internal void DrawOutputLens(CommandBuffer commands, Renderer renderer, Material material)
    {
        Matrix4x4 model = default;
        Matrix4x4 view = default;
        bool precise = _lensMesh != null && TryLensPose(out model, out view);
        var block = precise ? LensBlock() : null;
        var restore = precise ? _main.worldToCameraMatrix : default;
        if (precise)
        {
            commands.SetViewMatrix(view);
            commands.SetGlobalVector(WorldSpaceCameraPosId, Vector4.zero);
        }
        DrawLensPass(commands, renderer, precise, in model, material, 0, block);
        DrawLensPass(commands, renderer, precise, in model, material, 1, block);
        if (ReticleLive)
        {
            DrawLensPass(commands, renderer, precise, in model, _material, _reticleScalePass, block);
            DrawLensPass(commands, renderer, precise, in model, _material, _reticleAddPass, block);
        }

        DrawLensPass(commands, renderer, precise, in model, _material, _edgeMaskPass, block);
        DrawLensPass(commands, renderer, precise, in model, material, 3, block);
        DrawLensPass(commands, renderer, precise, in model, material, 4, block);
        if (precise)
        {
            commands.SetViewMatrix(restore);
            commands.SetGlobalVector(WorldSpaceCameraPosId, _main.transform.position);
        }
    }

    // One lens draw: the mesh with the explicit camera-relative model, or the renderer itself (its own float matrix).
    private void DrawLensPass(CommandBuffer commands, Renderer renderer, bool precise, in Matrix4x4 model, Material material, int pass,
        MaterialPropertyBlock block)
    {
        if (precise) commands.DrawMesh(_lensMesh, model, material, 0, pass, block);
        else commands.DrawRenderer(renderer, material, 0, pass);
    }

    // DrawRenderer applies the renderer's own MaterialPropertyBlock and DrawMesh does not: pass it along when the lens has one
    // (null otherwise). The lens state EFT writes (_SwitchToSight, _MaskTex2, _Scales) is on the material and _CamTex is a global.
    private MaterialPropertyBlock LensBlock()
    {
        if (!_lens.HasPropertyBlock()) return null;
        _lens.GetPropertyBlock(_lensBlock);
        return _lensBlock;
    }

    // Called from the transpiled GPUInstancerManager.ClearMotionVectorData instead of recording _NonJitteredVP into
    // the optic command buffer (executed at BeforeGBuffer, after this feature has locked the projection). True: the
    // optic layer's pre-cull publishes the matrix as a global and the caller must not record it.
    internal bool TakeGrassVp(Camera camera, in Matrix4x4 native)
    {
        _grassPending = GrassPublishable(camera);
        if (_grassPending) _nativeGrassVp = native;
        return _grassPending;
    }

    // Same for _PreviousVP, which ClearMotionVectorData records just before _NonJitteredVP; published together.
    internal bool TakeGrassPreviousVp(Camera camera, in Matrix4x4 native)
    {
        if (!GrassPublishable(camera)) return false;
        _nativeGrassPreviousVp = native;
        return true;
    }

    private bool GrassPublishable(Camera camera)
    {
        if (!_ready || _failed || camera == null) return false;
        if (!ReferenceEquals(camera, _grassCamera))
        {
            _grassCamera = camera;
            _grassLayer = camera.GetComponent<PostProcessLayer>();
        }

        // Without an enabled layer no pre-cull postfix would run: keep the native recording.
        return _grassLayer != null && _grassLayer.enabled;
    }

    private bool TryScene(out Scene scene)
    {
        scene = default;
        var cameras = CameraManager.Instance;
        if (cameras == null) return Miss("no CameraManager");
        var mainCamera = cameras.Camera;
        var opticManager = cameras.OpticCameraManager;
        if (mainCamera == null || opticManager == null) return Miss("no main camera or optic manager");
        var opticCamera = opticManager.Camera;
        if (opticCamera == null || !opticCamera.isActiveAndEnabled) return Miss("optic camera inactive");
        var opticSight = opticManager.CurrentOpticSight;
        if (opticSight == null) return Miss("no current optic sight");
        var lensRenderer = opticSight.LensRenderer;
        var meshRenderer = lensRenderer as MeshRenderer;
        if (meshRenderer == null) return Miss("lens is not a MeshRenderer");

        // Ordinary magnified scopes only: night vision and thermal scopes keep the native path.
        var scope = opticSight.ScopeData;
        if (scope == null || (scope.NightVisionData != null && scope.NightVisionData.NightVision) ||
            (scope.ThermalVisionData != null && scope.ThermalVisionData.ThermalVision))
        {
            return Miss("night/thermal scope");
        }

        if (!ReferenceEquals(_cachedOptic, opticCamera))
        {
            _cachedOptic = opticCamera;
            _night = opticCamera.GetComponent<NightVision>();
            _thermal = opticCamera.GetComponent<ThermalVision>();
        }

        if ((_night != null && _night.isActiveAndEnabled && _night.On) || (_thermal != null && _thermal.isActiveAndEnabled && _thermal.On))
        {
            return Miss("night/thermal vision on");
        }

        // OutputOptic must draw this same lens, or the window/reticle passes that the composite drops would be lost.
        var ssaaComponent = cameras.SSAA;
        if (ssaaComponent == null) return Miss("no SSAA");
        var propagator = _propagatorOf(ssaaComponent);
        if (propagator == null || !ReferenceEquals(_lensOf(propagator), lensRenderer)) return Miss("SSAA propagator draws another lens");
        var lensShared = meshRenderer.sharedMaterial;
        if (lensShared == null || !lensShared.HasProperty(MaskTexId) || !lensShared.HasProperty(ScalesId) ||
            !lensShared.HasProperty(ShiftsId) || !lensShared.HasProperty(ShiftDirectionId))
        {
            return Miss("lens material lacks optic properties");
        }

        scene.Main = mainCamera;
        scene.Optic = opticCamera;
        scene.Manager = opticManager;
        scene.Sight = opticSight;
        scene.Lens = meshRenderer;
        scene.LensMaterial = lensShared;
        scene.Mask = lensShared.GetTexture(MaskTexId);
        scene.Ssaa = ssaaComponent;
        return true;
    }

    private bool Matches(in Scene scene) => scene.Main == _main && scene.Optic == _optic && ReferenceEquals(scene.Manager, _manager) &&
        scene.Sight == _sight && scene.Lens == _lens && scene.LensMaterial == _lensMaterial && scene.Mask == _maskTexture && scene.Ssaa == _ssaa;

    private bool Miss(string reason)
    {
        _sceneMiss = reason;
        return false;
    }

    // Debug logging only: which part of the scene changed under an active lock.
    private string MismatchReason(in Scene scene) =>
        scene.Main != _main ? "main camera changed" :
        scene.Optic != _optic ? "optic camera changed" :
        !ReferenceEquals(scene.Manager, _manager) ? "optic manager changed" :
        scene.Sight != _sight ? "optic sight changed" :
        scene.Lens != _lens ? "lens changed" :
        scene.LensMaterial != _lensMaterial ? "lens material changed" :
        scene.Mask != _maskTexture ? "scope mask changed" : "SSAA changed";

    // Lock/unlock lines, at most LockLogLimit per second; a lock flapping every frame would otherwise log per frame.
    private const int LockLogLimit = 10;
    private string _sceneMiss = "";
    private float _lockLogWindow;
    private int _lockLogCount;
    private int _lockLogSuppressed;

    private void LogLock(string message)
    {
        float now = Time.unscaledTime;
        if (now - _lockLogWindow >= 1f)
        {
            if (_lockLogSuppressed > 0) Plugin.LogDebug("Optic Lock: " + _lockLogSuppressed + " lock/unlock lines suppressed in the last second.");
            _lockLogWindow = now;
            _lockLogCount = 0;
            _lockLogSuppressed = 0;
        }

        if (++_lockLogCount > LockLogLimit)
        {
            _lockLogSuppressed++;
            return;
        }

        Plugin.LogDebug(message);
    }

    private void Reject(in Scene scene, string reason)
    {
        _rejectedLens = scene.Lens.GetInstanceID();
        _rejection = scene.Lens.name + ": " + reason;
        Plugin.LogDebug("Optic Lock: " + scene.Lens.name + " unsupported: " + reason + "; native optic retained.");
    }

    private bool TryActivate(in Scene scene)
    {
        int lensId = scene.Lens.GetInstanceID();
        int renderNeed = lensId == _settleLens ? _renderNeed : 0;
        _renderNeed = 0;
        if (_pending) Clear();
        if (lensId == _rejectedLens) return false;
        var shader = scene.LensMaterial.shader;
        if (shader == null || (!ReferenceEquals(shader, _verifiedLensShader) && shader.name != LensShaderName))
        {
            Reject(scene, "lens shader is not " + LensShaderName);
            return false;
        }

        _verifiedLensShader = shader;

        var filter = scene.Lens.GetComponent<MeshFilter>();
        var mesh = filter != null ? filter.sharedMesh : null;
        if (mesh == null)
        {
            Reject(scene, "lens has no mesh");
            return false;
        }

        if (scene.Mask == null)
        {
            Reject(scene, "lens has no scope mask");
            return false;
        }

        var layerMain = scene.Main.GetComponent<PostProcessLayer>();
        var layerOptic = scene.Optic.GetComponent<PostProcessLayer>();
        if (layerMain == null || layerOptic == null)
        {
            Reject(scene, "missing post-process layer");
            return false;
        }

        var meshState = _calibration.Mesh(mesh, out var lensFrame);
        var maskState = _calibration.Mask(scene.Mask, out var radius);
        if (meshState == CalibrationState.Unsupported || maskState == CalibrationState.Unsupported)
        {
            Reject(scene, "calibration failed");
            return false;
        }

        if (meshState == CalibrationState.Pending || maskState == CalibrationState.Pending) return false;

        _main = scene.Main;
        _optic = scene.Optic;
        _manager = scene.Manager;
        _sight = scene.Sight;
        _lens = scene.Lens;
        _ssaa = scene.Ssaa;
        _lensTransform = scene.Lens.transform;
        CollectGlass();
        _lensMesh = mesh;
        _lensBlock ??= new MaterialPropertyBlock();
        _lensMaterial = scene.LensMaterial;
        _maskTexture = scene.Mask;
        _mainLayer = layerMain;
        _opticLayer = layerOptic;
        _maskRadius = radius;
        _plane = VirtualPlane(lensFrame, _lensMaterial);

        // The composite draws the lens mesh with the native vertex transform: _Scales/_Shifts/_ShiftDirection are fixed per lens material.
        _material.SetVector(ScalesId, _lensMaterial.GetVector(ScalesId));
        _material.SetVector(ShiftsId, _lensMaterial.GetVector(ShiftsId));
        _material.SetVector(ShiftDirectionId, _lensMaterial.GetVector(ShiftDirectionId));
        if (!ComputeGeometry(out var geometry))
        {
            Clear();
            return false;
        }

        int need = Math.Max(geometry.Need, renderNeed);
        int next = OpticLockMath.NextSize(0, need);
        if (next == 0)
        {
            Clear();
            return false;
        }

        // The lens the RT was parked for locks at once when the parked size already fits. Any other lens (weapon or scope swap) waits
        // for the settle like a first aim: locking it early at a foreign parked size grew the RT on every step of its aim-in (debug log
        // 2026-11-08: 5 resizes on the first aim after a weapon swap). After the settle the parked size is kept if it fits (hysteresis).
        bool parked = ReferenceEquals(_parkedManager, _manager);
        int parkedSize = parked ? _manager.OpticFinalResolution : 0;
        int current = parked && lensId == _parkedLens ? parkedSize : 0;
        next = OpticLockMath.NextSize(current, need);
        if (next != current || _resettle)
        {
            if (!Settled(lensId, next))
            {
                _pending = true;
                return false;
            }

            next = OpticLockMath.NextSize(Math.Max(_settleSize, parkedSize), need);
        }

        _settleLens = 0;
        _resettle = false;

        try
        {
            _nativeResolution = parked ? _parkedNative : _manager.OpticFinalResolution;
            _size = _manager.OpticFinalResolution;
            if (parked)
            {
                _parkedManager = null;
                _nativeSince = -1f;
            }

            _holding = true;
            ResetTemporalState();
            if (next != _size) Resize(next);
            else _material.SetTexture(OpticTexId, _optic.targetTexture);
            _material.SetTexture(MaskScopeId, _maskTexture);
            _view = Settings.OpticLockView.Value;
            _fadeScale = 1f - _lensMaterial.GetFloat(SwitchId);
            _depthRadius = _maskRadius + geometry.MarginC;
            OpticLockMath.Origin(geometry.S0, _size, out int ogx, out int ogy);
            PublishGeometry(geometry, ogx, ogy);
            CreateEdgeBuffers();
            Install();
            SetTemporal(WantTemporal());
            _active = true;
            _resizes = 0;
            _lastGrow = -1f;
            _missedNeed = 0;
            _lockFrame = Time.frameCount;
            if (Logging)
            {
                LogLock("Optic Lock: locked " + _lens.name + " at " + _size + " px (native " + _nativeResolution + ", " +
                    (parked ? "parked RT" : "settled after " + (int)((Time.unscaledTime - _settleBegan) * 1000f) + " ms") + ").");
            }
        }
        catch
        {
            Deactivate(false, "activation failed");
            throw;
        }

        return true;
    }

    // True once the quantized RT size this lens needs has neither grown past its maximum nor drifted more than one quantum from the
    // size at the last restart for SettleSeconds (unscaled time). One quantum of flicker (sway at a bucket edge) does not restart the
    // wait, or it might never end. _settleSize keeps the largest size seen while waiting.
    private bool Settled(int lens, int size)
    {
        float now = Time.unscaledTime;
        if (lens != _settleLens)
        {
            _settleLens = lens;
            _settleSize = 0;
            _settleLast = 0;
            _settleBegan = now;
        }

        if (size > _settleSize || Math.Abs(size - _settleLast) > OpticLockMath.Quantum)
        {
            if (size > _settleSize) _settleSize = size;
            _settleLast = size;
            _settleSince = now;
            return false;
        }

        return now - _settleSince >= SettleSeconds;
    }

    private static bool Logging => Settings.DebugLogging != null && Settings.DebugLogging.Value;

    // Player.Look (060080EE @ 0.16.9.40743) is the only writer of Player.HeadRotation: non-zero while the head is turned by
    // free look and while it eases back, exactly zero at rest (the return snaps |angle| <= 0.01 to 0).
    private static bool HeadTurned()
    {
        if (!Singleton<GameWorld>.Instantiated) return false;
        GameWorld world = Singleton<GameWorld>.Instance;
        Player player = world == null ? null : world.MainPlayer;
        return player != null && player.HeadRotation != Vector3.zero;
    }

    // Update while active: follow the lens (size hysteresis) and refresh slowly-changing inputs. The RT is sized only from the
    // render-time geometry (renderNeed). A frame without one (no locked optic render, e.g. right after a resize) keeps the size:
    // falling back to the Update-time geometry, which lags the aim animation and underestimates the disc, shrank the RT on such
    // frames, the next render grew it back, and that resize again left a frame without a render-time need. The debug log showed
    // 12-22 resizes per lock while the size started and ended the same (2026-11-08), for the whole aim-in.
    private void Tick()
    {
        _view = Settings.OpticLockView.Value;
        _material.SetFloat(EdgeInsetId, Settings.OpticLockEdgeInset.Value);
        if (!ComputeGeometry(out _))
        {
            Deactivate(true, "lens geometry lost");
            return;
        }

        int need = _renderNeed;
        _renderNeed = 0;
        if (need == 0) _missedNeed++;
        else
        {
            int next = OpticLockMath.NextSize(_size, need);
            if (next == 0)
            {
                Deactivate(true, "disc exceeds the maximum RT size");
                return;
            }

            float now = Time.unscaledTime;
            if (next > _size && _lastGrow >= 0f && now - _lastGrow < GrowWindowSeconds)
            {
                _resettle = true;
                Deactivate(true, "disc size still changing");
                return;
            }

            if (next > _size || (next < _size && _shrinkSince >= 0f && now - _shrinkSince >= ShrinkSeconds))
            {
                if (Logging)
                {
                    LogLock("Optic Lock: resize " + _size + " -> " + next + " px (render need " + need + ", main " + _main.pixelWidth + "x" +
                        _main.pixelHeight + ", fov " + _main.fieldOfView.ToString("0.##", CultureInfo.InvariantCulture) + ").");
                }

                if (next > _size) _lastGrow = now;
                Resize(next);
                _shrinkSince = -1f;
            }
            else if (next < _size)
            {
                if (_shrinkSince < 0f) _shrinkSince = now;
            }
            else
            {
                _shrinkSince = -1f;
            }
        }

        bool wanted = WantTemporal();
        if (wanted != _temporal) SetTemporal(wanted);

        // OpticComponentUpdater copies the AA mode every frame but never the resolve flag; the flag is cheap to keep asserted.
        if (_temporal) _opticLayer.DisableTAAResolvePass(true);
    }

    // SetResolution recreates the RT and rebinds Camera.targetTexture and _CamTex; never call it from a camera callback.
    private void Resize(int next)
    {
        _manager.SetResolution(next);
        if (_active) _resizes++;
        _size = next;
        _material.SetTexture(OpticTexId, _optic.targetTexture);

        // The previous frame's RT lattice no longer exists: no motion across a size change.
        _ogValid = false;
        _resetFrames = ResetHold;
        if (_temporal)
        {
            CreateTargets();
            RecordCapture();
        }
    }

    // Mirrors the CW FX/OpticSight vertex shader (RenderDoc @ 0.16.9.40743): position' = position * _Scales.x +
    // _ShiftDirection.xyz * _Shifts.x. The visible eyepiece is that magnified, shifted virtual plane, not the
    // raw lens mesh. Read once per activation; a different lens material re-activates (Matches).
    private static LensFrame VirtualPlane(in LensFrame lensFrame, Material lensMaterial)
    {
        float scale = lensMaterial.GetVector(ScalesId).x;
        float shift = lensMaterial.GetVector(ShiftsId).x;
        Vector3 direction = lensMaterial.GetVector(ShiftDirectionId);
        return new LensFrame { O = lensFrame.O * scale + direction * shift, U = lensFrame.U * scale, V = lensFrame.V * scale };
    }

    // The lens pose is the camera-relative one from the camera-relative viewmodel when it provides one (docs/design.md, Optic Lock
    // item 14): the housing is drawn with that pose, and a float world pose far from the origin differs from it by up to one world ulp
    // (61 µm at 600 m, about 1.7 px at 4K aimed). Otherwise the renderer's float world pose is used and housing and lens agree on it.
    // The native shader also rescales the object-to-world Y column to the X column's length.
    private bool TryLensPose(out Matrix4x4 model, out Matrix4x4 view) =>
        ViewmodelCameraRelative.TryGetCameraRelative(_lens, _main, out model, out view);

    // atMain: called from the main camera's pre-cull, after PPv2 rebuilt its non-jittered projection; that matrix is
    // what the lens is drawn with and it is kept for the geometry computed at the optic pre-cull and in Update.
    private bool ComputeGeometry(out LensGeometry geometry, bool atMain = false)
    {
        bool precise = TryLensPose(out var model, out var view);
        return ComputeGeometry(precise, in model, in view, atMain, out geometry);
    }

    // precise: model and view are the camera-relative pose (view without translation, model relative to the camera position).
    private bool ComputeGeometry(bool precise, in Matrix4x4 model, in Matrix4x4 view, bool atMain, out LensGeometry geometry)
    {
        float width = _main.pixelWidth;
        float height = _main.pixelHeight;
        geometry = default;
        if (width < 1f || height < 1f) return false;
        Matrix4x4 projection;
        if (atMain)
        {
            projection = _main.nonJitteredProjectionMatrix;
            _mainProjection = projection;
            _mainProjectionValid = true;
        }
        else
        {
            projection = _mainProjectionValid
                ? _mainProjection
                : OpticLockMath.Perspective(_main.fieldOfView, width / height, _main.nearClipPlane, _main.farClipPlane);
        }

        var vp = OpticLockMath.Mul(projection, precise ? view : _main.worldToCameraMatrix);
        var toWorld = precise ? model : _lensTransform.localToWorldMatrix;
        Vector3 x = toWorld.GetColumn(0);
        Vector3 y = toWorld.GetColumn(1);
        float yLength = y.magnitude;
        if (!(yLength > 0f)) return false;
        toWorld.SetColumn(1, (Vector4)(y * (x.magnitude / yLength)));
        return OpticLockMath.TryGeometry(vp, toWorld, _plane.O, _plane.U, _plane.V, _maskRadius, width, height, out geometry);
    }

    // S0 carries the jittered disc centre: the RT content is rendered with the jittered projection, so every disc
    // test must move with it. The debug cross (_FtoOpticFrame.xy) stays on the unjittered centre.
    private void PublishGeometry(in LensGeometry geometry, int ogx, int ogy)
    {
        var jittered = geometry.S0 + _jitter;
        _material.SetVector(S0Id, new Vector4(jittered.x, jittered.y, ogx, ogy));
        _material.SetVector(FrameId, new Vector4(geometry.S0.x, geometry.S0.y, _main.pixelWidth, _main.pixelHeight));
        _material.SetVector(JinvId, geometry.Jinv);

        // Until the main camera's pre-cull recomputes it, the mask follows the optic's pose.
        PublishMask(geometry);
        PublishParams();
        PublishTemporal();
    }

    // The disc tests of the main camera's passes (motion, composite debug view) use the lens pose of the main
    // render: the native window and stencil passes do. Content addressing (Og in S0.zw) keeps the optic-time lattice.
    private void PublishMask(in LensGeometry geometry)
    {
        var jittered = geometry.S0 + _jitter;
        _material.SetVector(MaskS0Id, new Vector4(jittered.x, jittered.y, 0f, 0f));
        _material.SetVector(MaskJinvId, geometry.Jinv);
    }

    private void PublishParams() => _material.SetVector(ParamsId, new Vector4(_size, _depthRadius, _fadeScale, (float)_view));

    // z: 0 live motion, 1 discontinuity, 2 no motion data (temporal inputs off).
    private void PublishTemporal() =>
        _material.SetVector(TemporalId, new Vector4(_dogX, _dogY, !_temporal ? 2f : _resetNow ? 1f : 0f, _maskRadius));

    internal void OnPreCull(PostProcessLayer layer)
    {
        if (!_active && !_pending && !_grassPending) return;
        bool locked = false;
        Matrix4x4 grassVp = default;
        Matrix4x4 grassPrevious = default;
        if (_active)
        {
            try
            {
                if (ReferenceEquals(layer, _opticLayer))
                {
                    locked = LockOpticProjection(out grassVp, out grassPrevious);

                    // While locked the optic's own motion-vector pass carries no grass motion (_BlendGrassMv 0); the main pre-cull
                    // restores the value found before the override.
                    if (locked)
                    {
                        if (!_blendOverridden) _nativeBlend = Shader.GetGlobalFloat(BlendGrassMvId);
                        Shader.SetGlobalFloat(BlendGrassMvId, 0f);
                        _blendOverridden = true;
                    }
                    else
                    {
                        RestoreBlend();
                    }
                }
                else if (ReferenceEquals(layer, _mainLayer))
                {
                    RestoreBlend();
                    ValidateMain();
                }
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }
        else if (_pending && ReferenceEquals(layer, _mainLayer))
        {
            // Same pose and projection as ValidateMain: the disc as this frame renders it.
            try
            {
                if (ComputeGeometry(out var geometry, true) && geometry.Need > _renderNeed) _renderNeed = geometry.Need;
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }

        if (!_grassPending || !ReferenceEquals(layer, _grassLayer)) return;

        // A global set here is what the optic command buffer's grass draws read at BeforeGBuffer: nothing else sets
        // these between the optic's pre-cull and its render, and the main camera's own buffer sets them again.
        Shader.SetGlobalMatrix(NonJitteredVpId, locked ? grassVp : _nativeGrassVp);
        Shader.SetGlobalMatrix(PreviousVpId, locked ? grassPrevious : _nativeGrassPreviousVp);
        _grassPending = false;
    }

    // Postfix of the optic camera's PPv2 OnPreCull: swap in the pixel-locked off-axis projection, keeping the TAA jitter.
    // grassVp/grassPrevious: non-jittered GPU view-projection of this locked render and of the previous one (equal to
    // the current one without a directly preceding locked render: no grass motion, the disc reset covers it).
    private bool LockOpticProjection(out Matrix4x4 grassVp, out Matrix4x4 grassPrevious)
    {
        grassVp = grassPrevious = default;
        if (_optic.pixelWidth != _size || _optic.pixelHeight != _size || !ComputeGeometry(out var geometry)) return false;
        _opticGeometry = geometry;
        _lockedNative = _optic.nonJitteredProjectionMatrix;
        _opticGeometryValid = true;
        if (geometry.Need > _renderNeed) _renderNeed = geometry.Need;
        OpticLockMath.Origin(geometry.S0, _size, out int ogx, out int ogy);
        var native = _lockedNative;
        var jittered = _optic.projectionMatrix;

        // PPv2 computed the jitter for pixelWidth == size, so the same pixel offset as the main camera's.
        float d02 = jittered.m02 - native.m02;
        float d12 = jittered.m12 - native.m12;
        _jitter = OpticLockMath.JitterPixels(d02, d12, _size);
        var locked = OpticLockMath.LockedProjection(native, geometry.J, geometry.S0, ogx, ogy, _size);
        _optic.nonJitteredProjectionMatrix = locked;
        if (_retrice != null) RecordReticle(_retrice);
        grassVp = GL.GetGPUProjectionMatrix(locked, true) * _optic.worldToCameraMatrix;
        int frame = Time.frameCount;
        bool continuous = _lastLockedGrassValid && frame - _lastLockedGrassFrame == 1;
        grassPrevious = continuous ? _lastLockedGrassVp : grassVp;
        _lastLockedGrassVp = grassVp;
        _lastLockedGrassFrame = frame;
        _lastLockedGrassValid = true;
        locked.m02 += d02;
        locked.m12 += d12;
        _optic.projectionMatrix = locked;
        _depthRadius = _maskRadius + geometry.MarginC;
        TrackOpticFrame(ogx, ogy);
        PublishGeometry(geometry, ogx, ogy);
        return true;
    }

    // Og_prev is the origin of the optic's previous render: the motion vectors it produced are relative to that lattice.
    // A render that did not directly follow the last one (locked optic skipped a frame) is a discontinuity.
    private void TrackOpticFrame(int ogx, int ogy)
    {
        int frame = Time.frameCount;
        if (frame != _opticFrame)
        {
            bool continuous = _ogValid && _opticFrame >= 0 && frame - _opticFrame == 1;
            if (!continuous) _resetFrames = ResetHold;
            _ogPrevX = continuous ? _ogLastX : ogx;
            _ogPrevY = continuous ? _ogLastY : ogy;
            _opticFrame = frame;
            _resetNow = _resetFrames > 0;
            if (_resetFrames > 0) _resetFrames--;
        }

        _ogLastX = ogx;
        _ogLastY = ogy;
        _ogValid = true;
        _dogX = ogx - _ogPrevX;
        _dogY = ogy - _ogPrevY;
    }

    // Postfix of the main camera's PPv2 OnPreCull: composite only while this frame's optic is still the one we
    // locked (a scope toggled after Update would otherwise flash a stale image).
    private void ValidateMain()
    {
        bool valid = _optic != null && _optic.isActiveAndEnabled && ReferenceEquals(_manager.CurrentOpticSight, _sight) && _lensMaterial != null;

        // One lens pose per call: the mask geometry and the recorded composite draws use the same one.
        bool precise = TryLensPose(out var model, out var view);

        // The lens may have moved since the optic's pre-cull: the mask and every disc test follow the main render's pose.
        if (valid && ComputeGeometry(precise, in model, in view, true, out var geometry))
        {
            _maskGeometry = geometry;
            _maskGeometryValid = true;
            PublishMask(geometry);
        }
        else
        {
            valid = false;
        }

        _fadeScale = valid ? 1f - _lensMaterial.GetFloat(SwitchId) : -1f;
        if (valid) HideNativeLens();

        // The optic did not render this frame (it renders before the main camera): its RT and motion are stale.
        if (_opticFrame != Time.frameCount)
        {
            _resetFrames = ResetHold;
            _resetNow = true;
        }

        TrackEdge(valid);
        PublishParams();
        PublishTemporal();
        PublishEdge();

        // The composite draws carry the lens matrices explicitly while the camera-relative pose is available, so they are recorded
        // per frame. Without it (and once after it ends) the buffer holds the DrawRenderer form, which never goes stale.
        if ((!precise && !_mainPrecise) || _lensMaterial == null || _mainCommands == null) return;
        _mainPrecise = precise && _lensMesh != null;
        if (_mainPrecise)
        {
            _mainModel = model;
            _mainView = view;
        }

        RecordMain();
    }

    /// <summary>
    /// Keeps EFT's own forward draws of the lens and the scope glass out of the main camera's render while the composite replaces them. The
    /// composite overwrites both inside the lens stencil anyway, but under FSR2/FSR3 they are not harmless: their auto-reactive mask compares
    /// the camera target before and after the transparent pass, sees the native lens image (and the glass reflection) over the back lens and
    /// stops accumulating history there, so the composited scope image flickered (temporal captures 2026-11-15, Optic Lock on and off alike).
    /// </summary>
    /// <remarks>
    /// Called from the main pre-cull. <see cref="Renderer.forceRenderingOff"/> is read when a camera culls, and
    /// <see cref="CommandBuffer.DrawRenderer(Renderer, Material, int, int)"/> ignores it (both verified in the Unity 2022.3.43f1 editor),
    /// so it is cleared again at the main camera's pre-render: other cameras, the composite and the OutputOptic lens draws are unaffected.
    /// A renderer already forced off by someone else is left alone.
    /// </remarks>
    private void HideNativeLens()
    {
        if (_hiddenFor != null || _lens == null) return;
        Hide(_lens);
        for (int i = 0; i < _glass.Count; i++) Hide(_glass[i]);
        if (_hidden.Count > 0) _hiddenFor = _main;
    }

    /// <summary>Forces <paramref name="renderer"/> off for the current main cull and records it for <see cref="ShowNativeLens"/>.</summary>
    private void Hide(Renderer renderer)
    {
        if (renderer == null || renderer.forceRenderingOff) return;
        renderer.forceRenderingOff = true;
        _hidden.Add(renderer);
    }

    /// <summary><see cref="Camera.onPreRender"/> for every camera: restores the hidden renderers once the main camera has culled.</summary>
    private void OnCameraPreRender(Camera camera)
    {
        if (_hiddenFor is null || camera != _hiddenFor) return;
        ShowNativeLens();
    }

    /// <summary>Restores the renderers hidden by <see cref="HideNativeLens"/>, if any.</summary>
    private void ShowNativeLens()
    {
        _hiddenFor = null;
        for (int i = 0; i < _hidden.Count; i++)
        {
            var renderer = _hidden[i];
            if (renderer != null) renderer.forceRenderingOff = false;
        }

        _hidden.Clear();
    }

    /// <summary>
    /// Collects the <c>CW FX/OpticLens</c> glass renderers of the scope that owns the lens: below the lens' nearest <c>(Clone)</c> ancestor
    /// (the scope's prefab instance), skipping mods attached to the scope (nested <c>(Clone)</c> instances). Runs once per activation.
    /// </summary>
    private void CollectGlass()
    {
        _glass.Clear();
        var root = _lensTransform.parent;
        while (root != null && !root.name.EndsWith("(Clone)", StringComparison.Ordinal)) root = root.parent;
        if (root == null) return;
        root.GetComponentsInChildren(false, _scratch);
        for (int i = 0; i < _scratch.Count; i++)
        {
            var renderer = _scratch[i];
            var material = renderer.sharedMaterial;
            if (material == null || material.shader == null || material.shader.name != GlassShaderName) continue;
            var parent = renderer.transform.parent;
            while (parent != null && parent != root && !parent.name.EndsWith("(Clone)", StringComparison.Ordinal)) parent = parent.parent;
            if (parent == root) _glass.Add(renderer);
        }

        _scratch.Clear();
    }

    // The boundary measured by last frame's composite is usable only if that composite ran (this feature's own validation
    // passed): an invalid or skipped frame leaves a cleared measurement behind (or none), and the fade is then off for a frame.
    private void TrackEdge(bool valid)
    {
        if (!valid)
        {
            _edgeFrame = -1;
            _edgeReadable = false;
            return;
        }

        int frame = Time.frameCount;
        if (frame == _edgeFrame) return;
        _edgeReadable = _edgeFrame >= 0 && frame - _edgeFrame == 1;
        _edgeFrame = frame;
    }

    private void PublishEdge() =>
        _material.SetVector(EdgeId, new Vector4(_edgeReadable ? EdgeFadePixels : 0f, EdgeRingPixels, EdgeMarginPixels, 0f));

    private void CreateEdgeBuffers()
    {
        if (_edgeRead == null)
        {
            _edgeRead = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.CopyDestination, EdgeSectors, sizeof(uint));
            _edgeWrite = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.CopySource, EdgeSectors, sizeof(uint));
        }

        _edgeRead.SetData(EdgeZero);
        _edgeWrite.SetData(EdgeZero);
        _material.SetBuffer(EdgeReadName, _edgeRead);
        PublishEdge();
    }

    private void ReleaseEdgeBuffers()
    {
        _edgeRead?.Release();
        _edgeRead = null;
        _edgeWrite?.Release();
        _edgeWrite = null;
    }

    private void ResetTemporalState()
    {
        _jitter = Vector2.zero;
        _lastLockedGrassValid = false;
        _mainProjectionValid = false;
        _mainPrecise = false;
        _renderNeed = 0;
        _opticGeometryValid = false;
        _maskGeometryValid = false;
        _opticFrame = -1;
        _resetFrames = ResetHold;
        _resetNow = true;
        _edgeFrame = -1;
        _edgeReadable = false;
        _ogValid = false;
        _ogLastX = _ogLastY = _ogPrevX = _ogPrevY = _dogX = _dogY = 0;
        _shrinkSince = -1f;
    }

    // Both layers must run TAA (jitter and motion vectors); DLSS and FSR use TAA jitter, so this covers them.
    private bool WantTemporal() =>
        _mainLayer.enabled && _opticLayer.enabled &&
        _mainLayer.antialiasingMode == PostProcessLayer.Antialiasing.TemporalAntialiasing &&
        _opticLayer.antialiasingMode == PostProcessLayer.Antialiasing.TemporalAntialiasing &&
        (_main.depthTextureMode & DepthTextureMode.MotionVectors) != 0;

    // The optic TAA resolve is dropped (jitter stays: ConfigureJitteredProjectionMatrix runs before the resolve check in
    // PostProcessLayer.Render) and its motion vectors are captured for the main pass.
    private void SetTemporal(bool on)
    {
        if (on == _temporal) return;
        _temporal = on;
        _resetFrames = ResetHold;
        _resetNow = true;
        if (on)
        {
            CreateTargets();
            _captureCommands ??= new CommandBuffer { name = "FTO Optic Lock motion capture" };
            RecordCapture();
            _optic.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, _captureCommands);
            _captureInstalled = true;
            _opticLayer.DisableTAAResolvePass(true);
            _resolveDisabled = true;
        }
        else
        {
            UninstallCapture();
            RestoreResolve();
            ReleaseTargets();
        }

        RecordMain();
        PublishTemporal();
    }

    // Disc-sized and RT-aligned: optic texel t holds the optic's motion for main pixel t + Og.
    private void CreateTargets()
    {
        if (_opticMotion != null && _opticMotion.width == _size)
        {
            _material.SetTexture(MotionTexId, _opticMotion);
            return;
        }

        ReleaseTargets();
        _opticMotion = NewTarget("motion", RenderTextureFormat.RGHalf, _size, FilterMode.Point);
        _material.SetTexture(MotionTexId, _opticMotion);
    }

    private RenderTexture NewTarget(string name, RenderTextureFormat format, int size, FilterMode filter, int samples = 1)
    {
        var target = new RenderTexture(size, size, 0, format, RenderTextureReadWrite.Linear)
        {
            name = "FTO Optic Lock " + name,
            filterMode = filter,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.HideAndDontSave,
            antiAliasing = samples
        };
        if (!target.Create())
        {
            UnityEngine.Object.DestroyImmediate(target);
            throw new InvalidOperationException("Optic Lock allocation failed: " + name);
        }

        return target;
    }

    private void ReleaseTargets()
    {
        if (_material != null) _material.SetTexture(MotionTexId, null);
        Drop(ref _opticMotion);
    }

    private static void Drop(ref RenderTexture target)
    {
        if (target != null)
        {
            target.Release();
            UnityEngine.Object.DestroyImmediate(target);
        }

        target = null;
    }

    private void RecordCapture()
    {
        _captureCommands.Clear();
        _captureCommands.SetGlobalTexture(SourceMotionId, BuiltinRenderTextureType.MotionVectors);
        _captureCommands.SetRenderTarget(new RenderTargetIdentifier(_opticMotion), new RenderTargetIdentifier(BuiltinRenderTextureType.None));
        _captureCommands.DrawProcedural(Matrix4x4.identity, _material, _copyPass, MeshTopology.Triangles, 3);
        _captureCommands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
    }

    private void UninstallCapture()
    {
        if (_captureInstalled && _optic != null) _optic.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, _captureCommands);
        _captureInstalled = false;
    }

    // _BlendGrassMv is the global GPUInstancerManager sets to 1 in CreateMotionVectorsData and to 0 in DisposeMotionVectorsData.
    // Restoring a fixed 1 broke scenes without grass motion data: in the hideout the camera motion-vector pass then blended the
    // destroyed grass textures (default grey, 128/255) into every background pixel, a constant (0.502, 0.502) uv motion that
    // made DLSS/TAA reject or misplace all history until a raid recreated the data.
    private void RestoreBlend()
    {
        if (!_blendOverridden) return;
        _blendOverridden = false;
        Shader.SetGlobalFloat(BlendGrassMvId, _nativeBlend);
    }

    // Native optics never disable the resolve (_isTAAResolveDisabled is false by default); the TAA history is stale after it.
    private void RestoreResolve()
    {
        if (!_resolveDisabled) return;
        _resolveDisabled = false;
        if (_opticLayer == null) return;
        _opticLayer.DisableTAAResolvePass(false);
        _opticLayer.ResetHistory();
    }

    // Main camera, AfterForwardAlpha: re-establish the lens stencil (bit 0) exactly as the native passes 0 and 1,
    // composite inside it, then write the optic image's motion into the main motion-vector texture inside the same stencil
    // (the camera's depth-stencil stays bound). With _mainPrecise the lens is
    // drawn from its mesh with the camera-relative model under the camera-relative view (the projection stays the device's own,
    // jittered one) and the camera's view is restored after the composite; the buffer is then valid for one frame only.
    private void RecordMain()
    {
        _mainCommands.Clear();
        bool precise = _mainPrecise;
        var block = precise ? LensBlock() : null;
        if (precise) _mainCommands.SetViewMatrix(_mainView);
        DrawLensPass(_mainCommands, _lens, precise, in _mainModel, _lensMaterial, 0, block);
        DrawLensPass(_mainCommands, _lens, precise, in _mainModel, _lensMaterial, 1, block);

        // The composite measures the stencil boundary through a random-write target at u1 (the camera target is the only colour
        // target). Binding follows the render-target set: re-set it, then bind and clear the UAV around the draw.
        _mainCommands.SetBufferData(_edgeWrite, EdgeZero);
        _mainCommands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
        _mainCommands.SetRandomWriteTarget(1, _edgeWrite);
        if (precise) _mainCommands.SetViewMatrix(_mainView);
        DrawLensPass(_mainCommands, _lens, precise, in _mainModel, _material, _compositePass, block);
        _mainCommands.ClearRandomWriteTargets();
        if (precise) _mainCommands.SetViewMatrix(_main.worldToCameraMatrix);
        _mainCommands.CopyBuffer(_edgeWrite, _edgeRead);
        if (!_temporal) return;
        _mainCommands.SetRenderTarget(BuiltinRenderTextureType.MotionVectors, BuiltinRenderTextureType.CameraTarget);
        _mainCommands.DrawProcedural(Matrix4x4.identity, _material, _motionPass, MeshTopology.Triangles, 3);
        _mainCommands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
    }

    private void Install()
    {
        _maskCommands ??= new CommandBuffer { name = "FTO Optic Lock depth mask" };
        _maskCommands.Clear();
        _maskCommands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        _maskCommands.DrawProcedural(Matrix4x4.identity, _material, _depthMaskPass, MeshTopology.Triangles, 3);
        _mainCommands ??= new CommandBuffer { name = "FTO Optic Lock composite" };
        RecordMain();
        foreach (var commands in _optic.GetCommandBuffers(CameraEvent.BeforeGBuffer))
        {
            if (commands.name != NativeMaskName) continue;
            _nativeMask = commands;
            break;
        }

        if (_nativeMask != null) _optic.RemoveCommandBuffer(CameraEvent.BeforeGBuffer, _nativeMask);
        _optic.AddCommandBuffer(CameraEvent.BeforeGBuffer, _maskCommands);
        _main.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _mainCommands);
    }

    // park: a routine deactivation (aim-out, lens change) keeps this feature's RT size for the next activation. reason: debug log only.
    private void Deactivate(bool park, string reason)
    {
        if (_active && Logging)
        {
            LogLock("Optic Lock: unlocked (" + reason + ") after " + (Time.frameCount - _lockFrame) + " frames, " + _resizes +
                " resizes while locked, " + _missedNeed + " updates without a render-time size, " + _size + " px " + (park ? "kept." : "released."));
        }

        _active = false;
        ShowNativeLens();
        RestoreBlend();
        try
        {
            if (_main != null && _mainCommands != null) _main.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _mainCommands);
            if (_optic != null)
            {
                if (_maskCommands != null) _optic.RemoveCommandBuffer(CameraEvent.BeforeGBuffer, _maskCommands);
                if (_nativeMask != null) _optic.AddCommandBuffer(CameraEvent.BeforeGBuffer, _nativeMask);
            }

            UninstallCapture();
            RestoreResolve();
            if (_manager != null && _manager.Camera != null && _nativeResolution > 0 && _size != _nativeResolution)
            {
                if (park)
                {
                    _parkedManager = _manager;
                    _parkedNative = _nativeResolution;
                    _parkedLens = _lens.GetInstanceID();
                    _nativeSince = -1f;
                }
                else
                {
                    _manager.SetResolution(_nativeResolution);
                }
            }
        }
        finally
        {
            Clear();
        }
    }

    // No lock this frame: give the native size back once the native optic itself has been on screen for UnparkSeconds (an unsupported
    // scope; brief gaps such as the first aim-in frames keep the park). A destroyed optic camera (raid end) drops everything.
    private void TrackNative()
    {
        var manager = _parkedManager;
        if (manager == null) return;
        var camera = manager.Camera;
        if (camera == null)
        {
            ReleaseAll();
            return;
        }

        if (!camera.isActiveAndEnabled)
        {
            _nativeSince = -1f;
            return;
        }

        float now = Time.unscaledTime;
        if (_nativeSince < 0f) _nativeSince = now;
        else if (now - _nativeSince >= UnparkSeconds) Unpark();
    }

    private void Unpark()
    {
        var manager = _parkedManager;
        _parkedManager = null;
        _nativeSince = -1f;
        if (manager != null && manager.Camera != null && manager.OpticFinalResolution != _parkedNative) manager.SetResolution(_parkedNative);
    }

    // Feature off, failed or disposed: native RT size back and every kept GPU resource released.
    private void ReleaseAll()
    {
        Unpark();
        if (!_holding) return;
        _holding = false;
        _mainCommands?.Release();
        _mainCommands = null;
        _maskCommands?.Release();
        _maskCommands = null;
        _captureCommands?.Release();
        _captureCommands = null;
        ReleaseTargets();
        ReleaseReticleTargets();
        ReleaseEdgeBuffers();
    }

    private void Clear()
    {
        _reticleFrame = -1;
        _nativeMask = null;
        _temporal = false;
        _resolveDisabled = false;
        _captureInstalled = false;
        _pending = false;
        _main = null;
        _optic = null;
        _manager = null;
        _sight = null;
        _lens = null;
        _lensTransform = null;
        _lensMesh = null;
        _glass.Clear();
        _retrice = null;
        _mainPrecise = false;
        _lensMaterial = null;
        _maskTexture = null;
        _ssaa = null;
        _mainLayer = null;
        _opticLayer = null;
        _nativeResolution = 0;
        _size = 0;
    }

    public void Dispose()
    {
        _ready = false;
        RestoreBlend();
        if (_onPreRender != null)
        {
            Camera.onPreRender -= _onPreRender;
            _onPreRender = null;
        }

        _grassPending = false;
        _grassLayer = null;
        _grassCamera = null;
        try
        {
            if (_active) Deactivate(false, "dispose");
            else if (_pending) Clear();
            ReleaseAll();
        }
        catch (Exception exception)
        {
            Plugin.Log.LogError("Optic Lock teardown: " + exception);
        }

        _harmony?.UnpatchSelf();
        _harmony = null;
        _calibration?.Dispose();
        _calibration = null;
        if (_material != null) UnityEngine.Object.Destroy(_material);
        _material = null;
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    // ---- report -----------------------------------------------------------------------------------------------------------

    internal static void Write(StringBuilder sb)
    {
        var inv = CultureInfo.InvariantCulture;
        sb.Append("setting: ").Append(Settings.OpticLockEnabled.Value ? "on" : "off")
            .Append(", edge inset ").Append(Settings.OpticLockEdgeInset.Value.ToString("0.##", inv))
            .Append(" px, debug view ").AppendLine(Settings.OpticLockView.Value.ToString());
        var feature = Instance;
        if (feature == null)
        {
            sb.AppendLine("not running: skipped on Fika headless, or it failed to start (see the log)");
            if (_failure != null) sb.Append("failure: ").AppendLine(_failure);
            return;
        }

        feature.WriteState(sb);
    }

    private void WriteState(StringBuilder sb)
    {
        sb.Append("state: ").AppendLine(_failed ? "FAILED, latched off until restart" : _active ? "active" : "inactive");
        if (_failure != null) sb.Append("failure: ").AppendLine(_failure);
        if (_rejection != null) sb.Append("last rejected lens: ").AppendLine(_rejection);
        if (_active)
        {
            sb.Append("lens: ").Append(_lens != null ? _lens.name : "?")
                .Append(", material ").AppendLine(_lensMaterial != null ? _lensMaterial.name : "?");
            sb.Append("optic RT: ").Append(_size).Append("x").Append(_size).Append(" (native ").Append(_nativeResolution)
                .Append("x").Append(_nativeResolution).AppendLine(")");
            sb.Append("temporal inputs: ").Append(_temporal ? "on (optic TAA resolve dropped, motion vectors forwarded)" : "off")
                .Append(", mask radius ").Append(_maskRadius.ToString("0.###", CultureInfo.InvariantCulture)).AppendLine(" c");
        }

        _calibration.Write(sb);
    }

    private struct Scene
    {
        internal Camera Main;
        internal Camera Optic;
        internal OpticCameraManager Manager;
        internal OpticSight Sight;
        internal MeshRenderer Lens;
        internal Material LensMaterial;
        internal Texture Mask;
        internal SSAA Ssaa;
    }
}
