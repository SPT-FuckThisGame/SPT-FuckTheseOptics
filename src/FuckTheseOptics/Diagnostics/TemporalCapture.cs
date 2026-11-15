using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx.Configuration;
using EFT.CameraControl;
using FuckTheseOptics.OpticLock;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace FuckTheseOptics.Diagnostics;

// Temporal frame capture (docs/research/temporal-capture-format.md; capture.json fields are documented there).
// Records N consecutive main-camera renders: colour, motion vectors and depth at the end of AfterForwardAlpha, the
// DLSS input copies, FSR3's internal textures (inputs, reactive masks, dilated motion vectors and depth, lock status,
// upscaled output), the final post-upscale HDR image (SSAAPropagator's output target), the frame shown on screen,
// Optic Lock's optic textures and all camera/jitter metadata.
// Idle cost: two static reads in each hook and one flag read in Update; nothing is allocated or recorded.
//
// Frame protocol (all on the main thread): the prefix of the main layer's PostProcessLayer.OnPreCull opens a frame,
// because PPv2 records the DLSS copy (CopyDepthMotion) inside that method; the postfix, ordered after Optic Lock's,
// reads the final matrices, allocates the frame's targets and re-records both camera command buffers. Readbacks are
// requested from the next Update, when the frame's commands have been submitted; each file is written as soon as its
// readback completes and its target is released then. capture.json is written when every file is on disk.
// output_hdr is appended to the layer's own command buffer by a postfix on SSAAPropagator.FillCommandBuffer (same
// OnPreCull window as the DLSS copy); output_ldr is a ScreenCapture into a render texture at WaitForEndOfFrame, driven
// by a hidden MonoBehaviour host that exists only while a capture runs; the same host counts FixedUpdate calls for each
// frame's pose block (timing, camera and first-person viewmodel transforms, sampled in the OnPreCull postfix).
//
// PoseOnly keeps the same arm/trigger flow but records no textures: no render targets, command buffers, readbacks, DLSS or
// output hooks (those postfixes return at once); each frame's head and pose are built in the OnPreCull postfix, kept in a
// preallocated list, and capture.json (the only file) is written once after the last frame.
//
// A request comes from the Debug / TemporalCapture button or the Debug / TemporalCaptureKey hotkey (Request) and is served in Update.
internal sealed class TemporalCapture : IDisposable
{
    internal const string EftBuild = "0.16.9.40743";

    private const int TimeoutFrames = 600;
    private const int ChunkBytes = 1 << 20;
    private const string RelativePoseDeviation =
        "pose.viewmodel.<transform>.relPosD / relRotD: pose of the transform relative to the main camera, composed in double precision from " +
        "localPosition/localRotation/localScale up to the lowest common ancestor of the transform and the camera (relPrecision 'ancestor'), or from " +
        "float world position/rotation when there is none (relPrecision 'world'). relPosD is in metres in the GL camera frame of cameraSpace (x right, y up, camera looks down -z); " +
        "relRotD = (x, y, z, w) of the plain Unity quaternion camera^-1 * transform in the camera's local axes (+z forward, not z-flipped), w >= 0. " +
        "externalSettings holds other plugins' settings sampled at arm time and at write time (null when the plugin or entry is absent).";

    private const string PhysicsGuid = "com.rootdarkarchon.fuckthesephysics";
    private const string PhysicsSection = "Viewmodel";
    private const string PhysicsKey = "InterpolateFixedTick";
    private const int ViewmodelSlots = 5;

    private const string Deviations =
        "jitterPixels follows the contract formula ((Pjittered.m02 - Pnonjittered.m02) * w / 2, (m12 delta) * h / 2), which is the NEGATIVE of the " +
        "rendered-content shift (PPv2 jitter moves NDC by -delta); every frame also carries jitterContentShiftPixels = -jitterPixels, in the same " +
        "convention as opticLock.jitterPixels (disc centre = s0 + jitter). " +
        "rowOrder bottomUp is the memory order of Unity render textures on D3D11 (row 0 = viewport y 0); all textures are 1:1 memory-order copies, " +
        "so the analyzer's sky check decides. " +
        "output_hdr is the final post-upscale HDR image: SSAAPropagator's current HDR target (_resampledColorTargetHDR[_currentDestinationHDR]) copied " +
        "at the end of SSAAPropagator.FillCommandBuffer, i.e. after the upscaler and the OutputOptic lens, edge, window and reticle draws and before the " +
        "LDR chain (Prism, bloom, tone mapping); dtype and size are the target's own. " +
        "output_ldr is ScreenCapture.CaptureScreenshotIntoRenderTexture at WaitForEndOfFrame of the frame's render: the final displayed frame in 8 bits per channel " +
        "as the back buffer holds it (sRGB-encoded), screen size, including every camera and the UI; its row order is declared bottomUp unverified, so the analyzer's sky check decides. " +
        "The former output_color (CameraTarget at AfterEverything) was removed: that target is the back buffer and read as zeros. " +
        "Extra frame fields: jitterContentShiftPixels, dlssMVScale, swapDLSSUpDown, dlssJitterScale, fsr3, pose, notes. " +
        "The optional fsr3_* textures (space fsr3) and the fsr3 object exist only when FSR3Wrapper.PrepareOutput ran for the main camera inside the frame's main-layer pre-cull (first call only): " +
        "1:1 copies of the wrapper's private render textures and of its source argument, taken after its dispatches (appended to the external command buffer, or copied at once when the wrapper ran its own); " +
        "fsr3_dilated_motion and fsr3_lock_status are the buffers written by that call (selected by isOddFrame after its flip); fsr3 sizes and formats are the textures' own, " +
        "so fsr3_color/fsr3_before_alpha/fsr3_after_alpha/fsr3_prepared_color are render-size and fsr3_upscaled is display-size; a texture the capture cannot describe (or that is missing) is omitted and named in the frame's notes. " + RelativePoseDeviation + " " +
        "Raw files are written as soon as each readback completes, capture.json when all of them are on disk.";

    private const string PoseOnlyDeviations =
        "jitterPixels follows the contract formula ((Pjittered.m02 - Pnonjittered.m02) * w / 2, (m12 delta) * h / 2), which is the NEGATIVE of the " +
        "rendered-content shift (PPv2 jitter moves NDC by -delta); every frame also carries jitterContentShiftPixels = -jitterPixels. " +
        "mode PoseOnly records metadata and pose only: no render targets, command buffers or readbacks, every frame has textures = [] and no raw files exist. " +
        "Extra frame fields: jitterContentShiftPixels, dlssMVScale, swapDLSSUpDown, dlssJitterScale, pose, notes. capture.json is written once after the last frame. " +
        RelativePoseDeviation;

    private static readonly int SourceId = Shader.PropertyToID("_FtoCaptureSrc");
    private static readonly UTF8Encoding Utf8 = new(false);

    // The hooks read these on every PostProcessLayer.OnPreCull / DLSSWrapper.CopyDepthMotion: plain static reads.
    private static TemporalCapture _instance;
    private static bool _capturing;
    private static bool _requested;

    // The last finished or failed capture, for the report. Survives Dispose.
    private static string _lastFolder;
    private static string _lastMode;
    private static int _lastFrames;
    private static string _lastOutcome;

    private readonly List<CaptureFrame> _frames = new(16);
    private readonly List<Transform> _cameraChain = new(16);
    private readonly Transform[] _slotBones = new Transform[ViewmodelSlots];
    private readonly Transform[] _slotAncestors = new Transform[ViewmodelSlots];
    private Harmony _harmony;
    private Material _material;
    private int _copyPass;
    private AccessTools.FieldRef<DLSSWrapper, RenderTexture> _srcCopyOf;
    private AccessTools.FieldRef<SSAA, SSAAImpl> _implOf;
    private AccessTools.FieldRef<SSAAPropagator, RenderTexture[]> _hdrTargetsOf;
    private AccessTools.FieldRef<SSAAPropagator, int> _hdrIndexOf;
    private Fsr3Fields _fsr3;
    private Action<RenderTexture> _captureScreenshot;
    private bool _ready;

    private State _state;
    private Camera _main;
    private PostProcessLayer _mainLayer;
    private SSAA _ssaa;
    private CommandBuffer _forwardAlphaCommands;
    private CaptureRunner _runner;
    private bool _commandsInstalled;
    private string _folder;
    private string _notes;
    private DateTime _createdUtc;
    private byte[] _chunk;
    private int _targetFrames;
    private int _timeoutFrames;
    private int _openedFrames;
    private int _armedFrame;
    private int _lastOpenedFrame;
    private int _outstanding;
    private int _generation;
    private int _lastFixedCalls;
    private bool _poseOnly;
    private CaptureFrame _current;
    private bool? _physicsInterpolationAtStart;

    private enum State
    {
        Idle,
        Armed,
        Recording,
        Draining
    }

    // shader: the Optic Lock bundle's shader (pass CaptureCopy); the plugin owns the bundle and outlives this feature.
    internal void Initialize(Shader shader)
    {
        try
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                throw new NotSupportedException("Temporal capture requires the pinned D3D11 path.");
            }

            if (typeof(PostProcessLayer).Module.ModuleVersionId != new Guid("bb1716ca-81b5-4288-9a04-95ef431a6ddf"))
            {
                throw new NotSupportedException("Unsupported post-processing ABI; expected EFT 40743.");
            }

            if (shader == null || !shader.isSupported)
            {
                throw new InvalidOperationException("Temporal capture needs the Optic Lock shader bundle (" + OpticLockBundle.FileName + ").");
            }

            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _copyPass = _material.FindPass("CaptureCopy");
            if (_copyPass < 0)
            {
                throw new MissingMemberException("Optic Lock shader pass CaptureCopy; rebuild assets/" + OpticLockBundle.FileName + " with scripts/Build-Assets.ps1");
            }

            _srcCopyOf = AccessTools.FieldRefAccess<DLSSWrapper, RenderTexture>("_srcCopyUAV");
            _implOf = AccessTools.FieldRefAccess<SSAA, SSAAImpl>("_impl");
            _hdrTargetsOf = AccessTools.FieldRefAccess<SSAAPropagator, RenderTexture[]>("_resampledColorTargetHDR");
            _hdrIndexOf = AccessTools.FieldRefAccess<SSAAPropagator, int>("_currentDestinationHDR");
            _fsr3 = Fsr3Fields.Resolve();

            // UnityEngine.ScreenCaptureModule is not a compile reference of this plugin, so the call is bound by reflection.
            var screenCapture = Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule");
            var screenshot = screenCapture?.GetMethod("CaptureScreenshotIntoRenderTexture", new[] { typeof(RenderTexture) });
            if (screenshot == null || !screenshot.IsStatic)
            {
                throw new MissingMethodException("UnityEngine.ScreenCapture.CaptureScreenshotIntoRenderTexture(RenderTexture)");
            }

            _captureScreenshot = (Action<RenderTexture>)Delegate.CreateDelegate(typeof(Action<RenderTexture>), screenshot);
            var onPreCull = AccessTools.DeclaredMethod(typeof(PostProcessLayer), "OnPreCull", Type.EmptyTypes);
            if (onPreCull == null || onPreCull.IsStatic || onPreCull.ReturnType != typeof(void))
            {
                throw new MissingMethodException("PostProcessLayer.OnPreCull()");
            }

            var copy = AccessTools.DeclaredMethod(typeof(DLSSWrapper), nameof(DLSSWrapper.CopyDepthMotion),
                new[] { typeof(RenderTexture), typeof(RenderTexture), typeof(DLSSWrapper.DEPTH_COPY_MODE), typeof(CommandBuffer) });
            if (copy == null)
            {
                throw new MissingMethodException("DLSSWrapper.CopyDepthMotion(RenderTexture, RenderTexture, DEPTH_COPY_MODE, CommandBuffer)");
            }

            var fill = AccessTools.DeclaredMethod(typeof(SSAAPropagator), "FillCommandBuffer",
                new[] { typeof(CommandBuffer), typeof(RenderTargetIdentifier), typeof(RenderTargetIdentifier) });
            if (fill == null)
            {
                throw new MissingMethodException("SSAAPropagator.FillCommandBuffer(CommandBuffer, RenderTargetIdentifier, RenderTargetIdentifier)");
            }

            var prepareOutput = AccessTools.DeclaredMethod(typeof(FSR3Wrapper), nameof(FSR3Wrapper.PrepareOutput),
                new[] { typeof(RenderTexture), typeof(RenderTexture), typeof(Vector2), typeof(int), typeof(Camera), typeof(bool), typeof(CommandBuffer) });
            if (prepareOutput == null)
            {
                throw new MissingMethodException("FSR3Wrapper.PrepareOutput(RenderTexture, RenderTexture, Vector2, int, Camera, bool, CommandBuffer)");
            }

            _harmony = new Harmony(Plugin.TemporalCaptureHarmonyId);

            // The postfix reads Optic Lock's per-frame state, which its own main-layer postfix (id .opticlock) publishes.
            _harmony.Patch(onPreCull,
                prefix: new HarmonyMethod(typeof(TemporalCapture), nameof(BeforePreCull)),
                postfix: new HarmonyMethod(typeof(TemporalCapture), nameof(AfterPreCull))
                {
                    priority = Priority.Last,
                    after = new[] { Plugin.OpticLockHarmonyId }
                });
            _harmony.Patch(copy, postfix: new HarmonyMethod(typeof(TemporalCapture), nameof(AfterCopyDepthMotion)));
            _harmony.Patch(prepareOutput, postfix: new HarmonyMethod(typeof(TemporalCapture), nameof(AfterPrepareOutput)));

            // Last, so the copy is recorded after every other patch's work in the same method (FillCommandBuffer is only reached with an external buffer from the layer).
            _harmony.Patch(fill, postfix: new HarmonyMethod(typeof(TemporalCapture), nameof(AfterFillCommandBuffer)) { priority = Priority.Last });
            _instance = this;
            _ready = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // The Debug / TemporalCapture button and the hotkey; the capture is armed in the next Update.
    internal static void Request()
    {
        if (_instance == null)
        {
            Plugin.Log.LogWarning("Temporal capture is unavailable: the feature did not start (see the log).");
            return;
        }

        _requested = true;
    }

    // Once per frame from Plugin.Update.
    internal void Update()
    {
        if (!_ready) return;
        if (_requested)
        {
            _requested = false;
            RequestCapture();
        }

        if (_state == State.Idle) return;
        try
        {
            Tick();
        }
        catch (Exception exception)
        {
            Abort(exception.Message);
        }
    }

    private void RequestCapture()
    {
        if (_state != State.Idle)
        {
            Plugin.Log.LogWarning("Temporal capture is already running; the new request was ignored.");
            return;
        }

        try
        {
            Arm();
        }
        catch (Exception exception)
        {
            Abort(exception.Message);
        }
    }

    private void Arm()
    {
        var cameras = CameraManager.Instance;
        _main = cameras != null ? cameras.Camera : null;
        if (_main == null || !_main.isActiveAndEnabled) throw new InvalidOperationException("there is no active main camera (capture inside a raid)");
        _mainLayer = _main.GetComponent<PostProcessLayer>();
        if (_mainLayer == null || !_mainLayer.enabled) throw new InvalidOperationException("the main camera has no enabled post-process layer");
        _ssaa = cameras.SSAA;
        BuildCameraChain();
        _physicsInterpolationAtStart = ReadPhysicsInterpolation();
        _poseOnly = Settings.TemporalMode.Value == TemporalCaptureMode.PoseOnly;
        _targetFrames = _poseOnly ? Settings.TemporalPoseFrames.Value : Settings.TemporalFrames.Value;

        // PoseOnly needs one main-camera render per recorded frame, so the timeout grows with the frame count.
        _timeoutFrames = TimeoutFrames + (_poseOnly ? _targetFrames : 0);
        _createdUtc = DateTime.UtcNow;
        _folder = ModPaths.NewRun(ModPaths.Captures, _poseOnly ? "temporal-pose" : "temporal");
        if (_poseOnly)
        {
            // Preallocated so recording a frame never grows the list.
            if (_frames.Capacity < _targetFrames) _frames.Capacity = _targetFrames;
        }
        else
        {
            _chunk = new byte[ChunkBytes];
            _forwardAlphaCommands = new CommandBuffer { name = "FTO temporal capture main" };
            _main.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _forwardAlphaCommands);
            _commandsInstalled = true;
        }

        var host = new GameObject("FTO temporal capture") { hideFlags = HideFlags.HideAndDontSave };
        _runner = host.AddComponent<CaptureRunner>();
        _runner.Owner = this;
        _lastFixedCalls = 0;
        if (!_poseOnly) _runner.StartCoroutine(_runner.Loop());
        _notes = "mode=" + (_poseOnly ? TemporalCaptureMode.PoseOnly : TemporalCaptureMode.Full) +
            ", optic lock setting=" + Settings.OpticLockEnabled.Value + ", optic debug view=" + Settings.OpticLockView.Value +
            ", optic edge inset=" + Invariant(Settings.OpticLockEdgeInset.Value) + ", anti-aliasing=" + _mainLayer.antialiasingMode +
            ", hdr=" + _main.allowHDR + ", colour space=" + QualitySettings.activeColorSpace + ", requested frames=" + _targetFrames;
        _armedFrame = Time.frameCount;
        _lastOpenedFrame = -1;
        _openedFrames = 0;
        _outstanding = 0;
        _state = State.Armed;
        _capturing = true;
    }

    private static string Invariant(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    private void Tick()
    {
        int now = Time.frameCount;
        if (_main == null || _mainLayer == null) throw new InvalidOperationException("the main camera was destroyed during the capture");
        if (now - _armedFrame > _timeoutFrames) throw new TimeoutException("timed out after " + _timeoutFrames + " frames");

        // The last frame's commands have run once the next frame starts.
        if (_state == State.Draining && _commandsInstalled && now > _lastOpenedFrame) RemoveCommands();
        if (!_poseOnly)
        {
            for (int i = 0; i < _frames.Count; i++)
            {
                var frame = _frames[i];
                if (!frame.Requested && frame.FrameCount < now) RequestReadbacks(frame);
            }
        }

        if (_state == State.Draining && _outstanding == 0) Finish();
    }

    private void RequestReadbacks(CaptureFrame frame)
    {
        // A frame whose end-of-frame screenshot never ran would be written as an all-zero output_ldr.
        if (frame.Ldr != null && !frame.LdrCaptured)
        {
            throw new InvalidOperationException("the end-of-frame screenshot of frame " + frame.Index + " did not run");
        }

        frame.Requested = true;
        for (int i = 0; i < frame.Textures.Count; i++)
        {
            var texture = frame.Textures[i];
            texture.Requested = true;
            AsyncGPUReadback.Request(texture.Target, 0, new Readback(this, texture, _generation).Callback);
        }
    }

    private void OnReadback(Readback job, AsyncGPUReadbackRequest request)
    {
        var texture = job.Texture;
        if (job.Generation != _generation || _state == State.Idle)
        {
            Release(texture);
            return;
        }

        try
        {
            if (request.hasError) throw new IOException("GPU readback failed for " + texture.File);
            var data = request.GetData<byte>(0);
            long expected = (long)texture.Width * texture.Height * texture.BytesPerPixel;
            if (data.Length != expected)
            {
                throw new InvalidDataException(texture.File + " readback returned " + data.Length + " bytes, expected " + expected);
            }

            WriteRaw(Path.Combine(_folder, texture.File), data);
            texture.Written = true;
            _outstanding--;
            Release(texture);
        }
        catch (Exception exception)
        {
            Abort(exception.Message);
            Release(texture);
        }
    }

    private void WriteRaw(string path, NativeArray<byte> data)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, ChunkBytes);
        for (int offset = 0; offset < data.Length; offset += ChunkBytes)
        {
            int count = Math.Min(ChunkBytes, data.Length - offset);
            NativeArray<byte>.Copy(data, offset, _chunk, 0, count);
            stream.Write(_chunk, 0, count);
        }
    }

    // ---- Hooks ------------------------------------------------------------------------------------------------

    internal static void BeforePreCull(PostProcessLayer __instance)
    {
        if (!_capturing) return;
        var capture = _instance;
        if (capture == null) return;
        try
        {
            capture.OpenFrame(__instance);
        }
        catch (Exception exception)
        {
            capture.Abort(exception.Message);
        }
    }

    internal static void AfterPreCull(PostProcessLayer __instance)
    {
        if (!_capturing) return;
        var capture = _instance;
        if (capture == null) return;
        try
        {
            capture.SetupFrame(__instance);
        }
        catch (Exception exception)
        {
            capture.Abort(exception.Message);
        }
    }

    // Postfix of DLSSWrapper.CopyDepthMotion: the call is made inside the main layer's OnPreCull (SSAAImpl.TryRenderDLSS),
    // so only copies recorded in that window belong to the open frame.
    internal static void AfterCopyDepthMotion(DLSSWrapper __instance, CommandBuffer __3)
    {
        if (!_capturing) return;
        var capture = _instance;
        if (capture == null || capture._poseOnly) return;
        try
        {
            capture.RecordDlss(__instance, __3);
        }
        catch (Exception exception)
        {
            capture.Abort(exception.Message);
        }
    }

    // Postfix of FSR3Wrapper.PrepareOutput (SSAAImpl.TryRenderFSR3, called inside the main layer's OnPreCull): arguments by index (0 source, 4 mainCamera,
    // 5 opticOrCollimator, 6 externalCommandBuffer). The wrapper has already flipped isOddFrame and incremented frameNum when this runs.
    internal static void AfterPrepareOutput(FSR3Wrapper __instance, RenderTexture __0, Camera __4, bool __5, CommandBuffer __6)
    {
        if (!_capturing) return;
        var capture = _instance;
        if (capture == null || capture._poseOnly) return;
        try
        {
            capture.RecordFsr3(__instance, __0, __4, __5, __6);
        }
        catch (Exception exception)
        {
            capture.Abort(exception.Message);
        }
    }

    // Postfix of SSAAPropagator.FillCommandBuffer: PPv2 calls it inside the main layer's OnPreCull (PostProcessLayer.Render ->
    // BuildCommandBuffers) with the layer's command buffer, after the upscaler and the OutputOptic lens/reticle/window draws.
    internal static void AfterFillCommandBuffer(SSAAPropagator __instance, CommandBuffer __0)
    {
        if (!_capturing) return;
        var capture = _instance;
        if (capture == null || capture._poseOnly) return;
        try
        {
            capture.RecordOutputHdr(__instance, __0);
        }
        catch (Exception exception)
        {
            capture.Abort(exception.Message);
        }
    }

    private void OpenFrame(PostProcessLayer layer)
    {
        if (!ReferenceEquals(layer, _mainLayer) || Time.frameCount == _lastOpenedFrame) return;
        var frame = new CaptureFrame(_poseOnly ? 0 : 20) { Index = _frames.Count, FrameCount = Time.frameCount, InPreCull = true };
        _frames.Add(frame);
        _current = frame;
        _lastOpenedFrame = frame.FrameCount;
        if (_state == State.Armed) _state = State.Recording;
    }

    private void RecordDlss(DLSSWrapper wrapper, CommandBuffer commands)
    {
        var frame = _current;
        if (frame == null || !frame.InPreCull || frame.HasDlss) return;
        var color = _srcCopyOf(wrapper);
        var motion = wrapper.MotionVectorsBuffer;
        var depth = wrapper.DepthBuffer;
        if (color == null || motion == null || depth == null) return;
        frame.HasDlss = true;
        frame.DlssMvScale = wrapper.MVScale;
        CopyDlss(frame, commands, "dlss_color", color);
        CopyDlss(frame, commands, "dlss_motion", motion);
        CopyDlss(frame, commands, "dlss_depth", depth);
    }

    // Appended to the same command buffer as the DLSS copy (it executes later, in order), or run now when DLSS recorded its own.
    private void CopyDlss(CaptureFrame frame, CommandBuffer commands, string name, RenderTexture source)
    {
        var target = Track(frame, name, source.width, source.height, source.graphicsFormat, "dlss");
        if (commands != null) commands.CopyTexture(source, target);
        else Graphics.CopyTexture(source, target);
    }

    // Copies FSR3's internals after its dispatches: appended to the external buffer (it executes later, in order), or run now when the wrapper
    // executed its own buffer. Metadata is read after the wrapper's flip: the dilated motion vectors written this call are _dilated_motion_vectors0
    // when isOddFrame is now false, else 1; the lock status written is _lock_status0 when isOddFrame is now true, else 1.
    private void RecordFsr3(FSR3Wrapper wrapper, RenderTexture source, Camera camera, bool opticOrCollimator, CommandBuffer commands)
    {
        var frame = _current;
        if (frame == null || !frame.InPreCull || frame.HasFsr3 || _main == null || !ReferenceEquals(camera, _main)) return;
        var fields = _fsr3;
        var renderSize = fields.RenderSize(wrapper);
        var displaySize = fields.DisplaySize(wrapper);
        var jitter = fields.JitterVec(wrapper);
        if (renderSize == null || renderSize.Length < 2 || displaySize == null || displaySize.Length < 2 || jitter == null || jitter.Length < 2)
        {
            throw new InvalidOperationException("FSR3Wrapper size or jitter arrays are missing");
        }

        bool odd = fields.IsOddFrame(wrapper);
        frame.HasFsr3 = true;
        frame.Fsr3 = new Fsr3Info
        {
            RenderWidth = renderSize[0],
            RenderHeight = renderSize[1],
            DisplayWidth = displaySize[0],
            DisplayHeight = displaySize[1],
            JitterX = jitter[0],
            JitterY = jitter[1],
            JitterPhaseCount = fields.JitterPhaseCount(wrapper),
            OpticOrCollimator = opticOrCollimator,
            ReactiveThreshold = opticOrCollimator ? 0.05f : 0.2f,
            ExternalCommandBuffer = commands != null,
            FrameNum = fields.FrameNum(wrapper) - 1
        };

        CopyFsr3(frame, commands, "fsr3_color", source);
        CopyFsr3(frame, commands, "fsr3_before_alpha", fields.BeforeAlpha(wrapper));
        CopyFsr3(frame, commands, "fsr3_after_alpha", fields.AfterAlpha(wrapper));
        CopyFsr3(frame, commands, "fsr3_reactive", fields.ReactiveMask(wrapper));
        CopyFsr3(frame, commands, "fsr3_dilated_reactive", fields.DilatedReactiveMasks(wrapper));
        CopyFsr3(frame, commands, "fsr3_dilated_motion", odd ? fields.DilatedMotion1(wrapper) : fields.DilatedMotion0(wrapper));
        CopyFsr3(frame, commands, "fsr3_dilated_depth", fields.DilatedDepth(wrapper));
        CopyFsr3(frame, commands, "fsr3_prepared_color", fields.PreparedColor(wrapper));
        CopyFsr3(frame, commands, "fsr3_lock_status", odd ? fields.LockStatus0(wrapper) : fields.LockStatus1(wrapper));
        CopyFsr3(frame, commands, "fsr3_upscaled", fields.Upscaled(wrapper));
    }

    // A missing, uncreated, multisampled or undescribable texture is skipped with a note; the rest of the frame is still recorded.
    private void CopyFsr3(CaptureFrame frame, CommandBuffer commands, string name, RenderTexture source)
    {
        string reason = null;
        if (source == null) reason = "the wrapper holds no such texture";
        else if (!source.IsCreated()) reason = "the texture is not created";
        else if (source.antiAliasing > 1) reason = "the texture is multisampled";
        else if (!TryDescribe(source.graphicsFormat, out _, out _, out _)) reason = "unsupported format " + source.graphicsFormat;
        if (reason != null)
        {
            string note = name + " omitted: " + reason;
            frame.Fsr3Notes = frame.Fsr3Notes == null ? note : frame.Fsr3Notes + "; " + note;
            return;
        }

        var target = Track(frame, name, source.width, source.height, source.graphicsFormat, "fsr3");
        if (commands != null) commands.CopyTexture(source, target);
        else Graphics.CopyTexture(source, target);
    }

    // The image after FillCommandBuffer is _resampledColorTargetHDR[_currentDestinationHDR]: slot 0, or slot 1 after the night/thermal
    // vision blit. Later PPv2 stages write the other slot, so the copy is appended here, before they run.
    private void RecordOutputHdr(SSAAPropagator propagator, CommandBuffer commands)
    {
        var frame = _current;
        if (frame == null || !frame.InPreCull || frame.HasOutputHdr || _main == null || propagator.gameObject != _main.gameObject) return;
        var targets = _hdrTargetsOf(propagator);
        int index = _hdrIndexOf(propagator);
        var source = targets != null && (uint)index < (uint)targets.Length ? targets[index] : null;
        if (source == null) return;
        frame.HasOutputHdr = true;
        var target = Track(frame, "output_hdr", source.width, source.height, source.graphicsFormat, "output");
        if (commands != null) commands.CopyTexture(source, target);
        else Graphics.CopyTexture(source, target);
    }

    // Runs at WaitForEndOfFrame, after every camera has rendered; the frame opened this frame is always `current`.
    private void OnEndOfFrame()
    {
        var frame = _current;
        if (_state == State.Idle || frame == null || frame.Ldr == null || frame.LdrCaptured || frame.FrameCount != Time.frameCount) return;
        try
        {
            _captureScreenshot(frame.Ldr.Target);
            frame.LdrCaptured = true;
        }
        catch (Exception exception)
        {
            Abort(exception.Message);
        }
    }

    private void SetupFrame(PostProcessLayer layer)
    {
        var frame = _current;
        if (frame == null || !frame.InPreCull || !ReferenceEquals(layer, _mainLayer)) return;
        frame.InPreCull = false;
        int width = _main.pixelWidth;
        int height = _main.pixelHeight;
        if (width < 1 || height < 1) throw new InvalidOperationException("the main camera has no pixels");

        OpticLockCaptureState optic = default;
        var opticLock = OpticLockIntegration.Instance;
        bool opticActive = opticLock != null && opticLock.TryGetCaptureState(out optic);
        string frameNotes = _poseOnly ? "" : RecordTextures(frame, width, height, opticActive, in optic);
        if (frame.Fsr3Notes != null) frameNotes = frameNotes.Length > 0 ? frameNotes + "; " + frame.Fsr3Notes : frame.Fsr3Notes;

        frame.Head = BuildHead(frame, width, height, opticActive, in optic, frameNotes);
        _openedFrames++;
        if (_openedFrames >= _targetFrames)
        {
            _state = State.Draining;
            _capturing = false;
        }
    }

    // Full mode: allocates the frame's targets and re-records the main camera's command buffer. Returns the frame's notes.
    private string RecordTextures(CaptureFrame frame, int width, int height, bool opticActive, in OpticLockCaptureState optic)
    {
        var mainColor = Track(frame, "main_color", width, height, GraphicsFormat.R16G16B16A16_SFloat, "internal");
        var mainMotion = Track(frame, "main_motion", width, height, GraphicsFormat.R16G16_SFloat, "internal");
        var mainDepth = Track(frame, "main_depth", width, height, GraphicsFormat.R32_SFloat, "internal");

        // Bytes as displayed (sRGB-encoded in a linear project): ScreenCapture fills the texture with the back buffer's content.
        var ldrFormat = QualitySettings.activeColorSpace == ColorSpace.Linear ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
        frame.Ldr = TrackCapture(frame, "output_ldr", Screen.width, Screen.height, ldrFormat, "output");

        string frameNotes = frame.HasOutputHdr ? "" : "output_hdr omitted: SSAAPropagator.FillCommandBuffer did not run in this frame's pre-cull";
        RenderTexture opticColor = null;
        RenderTexture opticMotion = null;
        if (opticActive)
        {
            if (optic.RenderedThisFrame && optic.OpticColor != null && optic.OpticMotion != null)
            {
                opticColor = Track(frame, "optic_color", optic.OpticColor.width, optic.OpticColor.height, GraphicsFormat.R16G16B16A16_SFloat, "optic");
                opticMotion = Track(frame, "optic_motion", optic.OpticMotion.width, optic.OpticMotion.height, GraphicsFormat.R16G16_SFloat, "optic");
            }
            else
            {
                frameNotes = "optic lock active but the optic camera did not render with motion this frame; optic textures omitted";
            }
        }

        _forwardAlphaCommands.Clear();
        Copy(_forwardAlphaCommands, BuiltinRenderTextureType.CameraTarget, mainColor);
        Copy(_forwardAlphaCommands, BuiltinRenderTextureType.MotionVectors, mainMotion);
        Copy(_forwardAlphaCommands, BuiltinRenderTextureType.ResolvedDepth, mainDepth);
        if (opticColor != null)
        {
            Copy(_forwardAlphaCommands, optic.OpticColor, opticColor);
            Copy(_forwardAlphaCommands, optic.OpticMotion, opticMotion);
        }

        _forwardAlphaCommands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);

        // Last in the list, so the capture runs after Optic Lock's composite and motion pass even when it activated later.
        _main.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _forwardAlphaCommands);
        _main.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _forwardAlphaCommands);
        return frameNotes;
    }

    // Memory-order 1:1 Load copy (shader pass CaptureCopy): no filtering, no flip, source origin (0, 0).
    private void Copy(CommandBuffer commands, RenderTargetIdentifier source, RenderTexture target)
    {
        commands.SetGlobalTexture(SourceId, source);
        commands.SetRenderTarget(new RenderTargetIdentifier(target), new RenderTargetIdentifier(BuiltinRenderTextureType.None));
        commands.DrawProcedural(Matrix4x4.identity, _material, _copyPass, MeshTopology.Triangles, 3);
    }

    private RenderTexture Track(CaptureFrame frame, string name, int width, int height, GraphicsFormat format, string space)
        => TrackCapture(frame, name, width, height, format, space).Target;

    private CaptureTexture TrackCapture(CaptureFrame frame, string name, int width, int height, GraphicsFormat format, string space)
    {
        if (!TryDescribe(format, out int channels, out int bytesPerPixel, out string dtype))
        {
            throw new NotSupportedException("unsupported capture format " + format);
        }

        var target = new RenderTexture(width, height, 0, format)
        {
            name = "FTO temporal " + name,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp,
            useMipMap = false,
            autoGenerateMips = false,
            hideFlags = HideFlags.HideAndDontSave
        };
        if (!target.Create())
        {
            UnityEngine.Object.DestroyImmediate(target);
            throw new InvalidOperationException("allocation failed for " + name + " (" + width + "x" + height + ")");
        }

        var texture = new CaptureTexture
        {
            Name = name,
            File = "f" + frame.Index.ToString("D2", CultureInfo.InvariantCulture) + "_" + name + ".raw",
            Width = width,
            Height = height,
            Channels = channels,
            BytesPerPixel = bytesPerPixel,
            DType = dtype,
            Space = space,
            Target = target
        };
        frame.Textures.Add(texture);
        _outstanding++;
        return texture;
    }

    private static bool TryDescribe(GraphicsFormat format, out int channels, out int bytesPerPixel, out string dtype)
    {
        switch (format)
        {
            case GraphicsFormat.R32G32B32A32_SFloat:
                channels = 4;
                bytesPerPixel = 16;
                dtype = "float32";
                return true;
            case GraphicsFormat.R32G32_SFloat:
                channels = 2;
                bytesPerPixel = 8;
                dtype = "float32";
                return true;
            case GraphicsFormat.R32_SFloat:
                channels = 1;
                bytesPerPixel = 4;
                dtype = "float32";
                return true;
            case GraphicsFormat.R16G16B16A16_SFloat:
                channels = 4;
                bytesPerPixel = 8;
                dtype = "float16";
                return true;
            case GraphicsFormat.R16G16_SFloat:
                channels = 2;
                bytesPerPixel = 4;
                dtype = "float16";
                return true;
            case GraphicsFormat.R16_SFloat:
                channels = 1;
                bytesPerPixel = 2;
                dtype = "float16";
                return true;
            case GraphicsFormat.R8G8B8A8_UNorm:
            case GraphicsFormat.R8G8B8A8_SRGB:
                channels = 4;
                bytesPerPixel = 4;
                dtype = "uint8";
                return true;
            case GraphicsFormat.R8G8_UNorm:
                channels = 2;
                bytesPerPixel = 2;
                dtype = "uint8";
                return true;
            case GraphicsFormat.R8_UNorm:
                channels = 1;
                bytesPerPixel = 1;
                dtype = "uint8";
                return true;
            default:
                channels = 0;
                bytesPerPixel = 0;
                dtype = null;
                return false;
        }
    }

    // ---- capture.json -----------------------------------------------------------------------------------------

    private string BuildHead(CaptureFrame frame, int width, int height, bool opticActive, in OpticLockCaptureState optic, string frameNotes)
    {
        var sb = new StringBuilder(2048);
        var projection = _main.projectionMatrix;
        var projectionNonJittered = _main.nonJitteredProjectionMatrix;

        // Contract formula, literally. It is the negative of the rendered-content shift (see jitterContentShiftPixels).
        float jx = (projection.m02 - projectionNonJittered.m02) * width * 0.5f;
        float jy = (projection.m12 - projectionNonJittered.m12) * height * 0.5f;
        bool dlss = _ssaa != null && _ssaa.IsUsingDLSS();
        var rect = _main.pixelRect;
        sb.Append("    {\n      \"index\": ");
        TemporalCaptureJson.Integer(sb, frame.Index);
        sb.Append(",\n      \"frameCount\": ");
        TemporalCaptureJson.Integer(sb, frame.FrameCount);
        sb.Append(",\n      \"gapBefore\": ");
        TemporalCaptureJson.Bool(sb, frame.Index > 0 && _frames[frame.Index - 1].FrameCount + 1 != frame.FrameCount);
        sb.Append(",\n      \"unscaledTime\": ");
        TemporalCaptureJson.Float(sb, Time.unscaledTime);
        sb.Append(",\n      \"screen\": [");
        TemporalCaptureJson.Integer(sb, Screen.width);
        sb.Append(", ");
        TemporalCaptureJson.Integer(sb, Screen.height);
        sb.Append("],\n      \"mainPixelRect\": ");
        TemporalCaptureJson.Floats(sb, rect.x, rect.y, rect.width, rect.height);
        sb.Append(",\n      \"internal\": [");
        TemporalCaptureJson.Integer(sb, width);
        sb.Append(", ");
        TemporalCaptureJson.Integer(sb, height);
        sb.Append("],\n      \"aa\": ");
        TemporalCaptureJson.String(sb, _mainLayer.antialiasingMode.ToString());
        sb.Append(",\n      \"dlss\": ");
        TemporalCaptureJson.Bool(sb, dlss);
        sb.Append(",\n      \"ssRatio\": ");
        TemporalCaptureJson.Float(sb, _ssaa != null ? _ssaa.GetCurrentSSRatio() : 1f);
        sb.Append(",\n      \"jitterPixels\": ");
        TemporalCaptureJson.Floats(sb, jx, jy);
        sb.Append(",\n      \"jitterContentShiftPixels\": ");
        TemporalCaptureJson.Floats(sb, -jx, -jy);
        sb.Append(",\n      \"jitterPixelSpaceStatic\": ");
        TemporalCaptureJson.Floats(sb, TemporalAntialiasing.jitterPixelSpace);
        sb.Append(",\n      \"mainView\": ");
        TemporalCaptureJson.Matrix(sb, _main.worldToCameraMatrix);
        sb.Append(",\n      \"mainProjNonJittered\": ");
        TemporalCaptureJson.Matrix(sb, projectionNonJittered);
        sb.Append(",\n      \"mainProjJittered\": ");
        TemporalCaptureJson.Matrix(sb, projection);
        sb.Append(",\n      \"mainPrevVP\": ");
        TemporalCaptureJson.Matrix(sb, _main.previousViewProjectionMatrix);
        sb.Append(",\n      \"near\": ");
        TemporalCaptureJson.Float(sb, _main.nearClipPlane);
        sb.Append(", \"far\": ");
        TemporalCaptureJson.Float(sb, _main.farClipPlane);
        sb.Append(",\n      \"opticLock\": ");
        if (opticActive) AppendOptic(sb, in optic);
        else sb.Append("null");
        if (dlss)
        {
            sb.Append(",\n      \"dlssMVScale\": ");
            TemporalCaptureJson.Floats(sb, frame.DlssMvScale);
            var impl = _ssaa != null ? _implOf(_ssaa) : null;
            if (impl != null)
            {
                sb.Append(",\n      \"swapDLSSUpDown\": ");
                TemporalCaptureJson.Bool(sb, impl.SwapDLSSUpDown);
                sb.Append(",\n      \"dlssJitterScale\": ");
                TemporalCaptureJson.Floats(sb, impl.DLSSJitterXScale, impl.DLSSJitterYScale);
            }
        }

        if (frame.HasFsr3) AppendFsr3(sb, in frame.Fsr3);

        sb.Append(",\n      \"pose\": ");
        AppendPose(sb, frame);
        sb.Append(",\n      \"notes\": ");
        TemporalCaptureJson.String(sb, frameNotes);
        return sb.ToString();
    }

    private static void AppendFsr3(StringBuilder sb, in Fsr3Info info)
    {
        sb.Append(",\n      \"fsr3\": { \"renderSize\": [");
        TemporalCaptureJson.Integer(sb, info.RenderWidth);
        sb.Append(", ");
        TemporalCaptureJson.Integer(sb, info.RenderHeight);
        sb.Append("], \"displaySize\": [");
        TemporalCaptureJson.Integer(sb, info.DisplayWidth);
        sb.Append(", ");
        TemporalCaptureJson.Integer(sb, info.DisplayHeight);
        sb.Append("], \"jitter\": ");
        TemporalCaptureJson.Floats(sb, info.JitterX, info.JitterY);
        sb.Append(", \"jitterPhaseCount\": ");
        TemporalCaptureJson.Float(sb, info.JitterPhaseCount);
        sb.Append(", \"opticOrCollimator\": ");
        TemporalCaptureJson.Bool(sb, info.OpticOrCollimator);
        sb.Append(", \"reactiveThreshold\": ");
        TemporalCaptureJson.Float(sb, info.ReactiveThreshold);
        sb.Append(", \"externalCommandBuffer\": ");
        TemporalCaptureJson.Bool(sb, info.ExternalCommandBuffer);
        sb.Append(", \"frameNum\": ");
        TemporalCaptureJson.Integer(sb, info.FrameNum);
        sb.Append(" }");
    }

    private static void AppendOptic(StringBuilder sb, in OpticLockCaptureState optic)
    {
        sb.Append("{\n        \"rtSize\": ");
        TemporalCaptureJson.Integer(sb, optic.Size);
        sb.Append(", \"og\": [");
        TemporalCaptureJson.Integer(sb, optic.OgX);
        sb.Append(", ");
        TemporalCaptureJson.Integer(sb, optic.OgY);
        sb.Append("], \"ogPrev\": [");
        TemporalCaptureJson.Integer(sb, optic.OgPrevX);
        sb.Append(", ");
        TemporalCaptureJson.Integer(sb, optic.OgPrevY);
        sb.Append("], \"discontinuity\": ");
        TemporalCaptureJson.Bool(sb, optic.Discontinuity);
        sb.Append(",\n        \"s0Optic\": ");
        TemporalCaptureJson.Floats(sb, optic.S0Optic);
        sb.Append(", \"jOptic\": ");
        TemporalCaptureJson.Floats(sb, optic.JOptic);
        sb.Append(",\n        \"s0Main\": ");
        TemporalCaptureJson.Floats(sb, optic.S0Main);
        sb.Append(", \"jMain\": ");
        TemporalCaptureJson.Floats(sb, optic.JMain);
        sb.Append(",\n        \"rMask\": ");
        TemporalCaptureJson.Float(sb, optic.MaskRadius);
        sb.Append(", \"jitterPixels\": ");
        TemporalCaptureJson.Floats(sb, optic.Jitter);
        sb.Append("\n      }");
    }

    // Render-time pose, read at the main layer's OnPreCull postfix (after every Update/LateUpdate of this frame): timing, camera and the
    // first-person viewmodel. Everything is a plain read of public members; whatever is missing is written as null and named in pose.notes.
    private void AppendPose(StringBuilder sb, CaptureFrame frame)
    {
        int fixedCalls = _runner != null ? _runner.FixedCalls : 0;
        var view = _main.worldToCameraMatrix;
        var cameraTransform = _main.transform;
        sb.Append("{\n        \"time\": ");
        TemporalCaptureJson.Float(sb, Time.time);
        sb.Append(", \"deltaTime\": ");
        TemporalCaptureJson.Float(sb, Time.deltaTime);
        sb.Append(", \"unscaledDeltaTime\": ");
        TemporalCaptureJson.Float(sb, Time.unscaledDeltaTime);
        sb.Append(",\n        \"fixedTime\": ");
        TemporalCaptureJson.Float(sb, Time.fixedTime);
        sb.Append(", \"fixedDeltaTime\": ");
        TemporalCaptureJson.Float(sb, Time.fixedDeltaTime);
        sb.Append(", \"fixedStepsSincePrevFrame\": ");
        if (frame.Index > 0) TemporalCaptureJson.Integer(sb, fixedCalls - _lastFixedCalls);
        else sb.Append("null");
        sb.Append(", \"timeScale\": ");
        TemporalCaptureJson.Float(sb, Time.timeScale);
        _lastFixedCalls = fixedCalls;
        sb.Append(",\n        \"camera\": { \"localToWorld\": ");
        TemporalCaptureJson.Matrix(sb, cameraTransform.localToWorldMatrix);
        sb.Append(", \"position\": ");
        TemporalCaptureJson.Floats(sb, cameraTransform.position);
        sb.Append(" },\n        \"viewmodel\": ");
        string poseNotes = AppendViewmodel(sb, view);
        sb.Append(",\n        \"notes\": ");
        TemporalCaptureJson.String(sb, poseNotes ?? "");
        sb.Append("\n      }");
    }

    // The local player's weapon/hands transforms: ProceduralWeaponAnimation.HandsContainer (PlayerSpring: WeaponRoot, Weapon, WeaponRootAnim)
    // and PlayerBones (LeftPalm, RightPalm). cameraSpace = worldToCameraMatrix * position (OpenGL convention: the camera looks down -z).
    // Returns a note when the block or some of its transforms are unavailable.
    private string AppendViewmodel(StringBuilder sb, Matrix4x4 view)
    {
        var world = Comfort.Common.Singleton<EFT.GameWorld>.Instantiated ? Comfort.Common.Singleton<EFT.GameWorld>.Instance : null;
        var player = world != null ? world.MainPlayer : null;
        if (player == null)
        {
            sb.Append("null");
            return "viewmodel unavailable: no GameWorld.MainPlayer";
        }

        var animation = player.ProceduralWeaponAnimation;
        var hands = animation != null ? animation.HandsContainer : null;
        var bones = player.PlayerBones;
        if (hands == null && bones == null)
        {
            sb.Append("null");
            return "viewmodel unavailable: MainPlayer has neither ProceduralWeaponAnimation.HandsContainer nor PlayerBones";
        }

        string missing = null;
        sb.Append("{\n          \"firstPerson\": ");
        if (animation != null) TemporalCaptureJson.Bool(sb, animation.FirstPersonPointOfView);
        else sb.Append("null");
        sb.Append(", \"isAiming\": ");
        if (animation != null) TemporalCaptureJson.Bool(sb, animation.IsAiming);
        else sb.Append("null");
        AppendBone(sb, 0, "weaponRoot", hands != null ? hands.WeaponRoot : null, view, ref missing);
        AppendBone(sb, 1, "weapon", hands != null ? hands.Weapon : null, view, ref missing);
        AppendBone(sb, 2, "weaponRootAnim", hands != null ? hands.WeaponRootAnim : null, view, ref missing);
        AppendBone(sb, 3, "leftPalm", bones != null ? bones.LeftPalm : null, view, ref missing);
        AppendBone(sb, 4, "rightPalm", bones != null ? bones.RightPalm : null, view, ref missing);
        sb.Append("\n        }");
        return missing != null ? "viewmodel transforms unavailable: " + missing : null;
    }

    private void AppendBone(StringBuilder sb, int slot, string name, Transform bone, Matrix4x4 view, ref string missing)
    {
        sb.Append(",\n          \"").Append(name).Append("\": ");
        if (bone == null)
        {
            sb.Append("null");
            missing = missing == null ? name : missing + ", " + name;
            return;
        }

        sb.Append("{ \"localToWorld\": ");
        TemporalCaptureJson.Matrix(sb, bone.localToWorldMatrix);
        sb.Append(", \"cameraSpace\": ");
        TemporalCaptureJson.Floats(sb, view.MultiplyPoint3x4(bone.position));
        AppendRelativePose(sb, slot, bone);
        sb.Append(" }");
    }

    // ---- Double-precision camera-relative pose (relPosD / relRotD) ---------------------------------------------------
    // Float32 world matrices at 100+ m from the origin have an ulp of about 8 micrometres, which is the size of one frame of weapon sway. The
    // relative pose is therefore composed from the small local TRS values of the chain between the transform and the lowest common ancestor
    // with the camera, in double precision, and never passes through world space.

    // The camera's transform and every parent, so a bone's common ancestor is the first of its own parents found in the list.
    private void BuildCameraChain()
    {
        ClearCameraChain();
        for (var node = _main.transform; node != null; node = node.parent)
        {
            _cameraChain.Add(node);
        }
    }

    private void ClearCameraChain()
    {
        _cameraChain.Clear();
        Array.Clear(_slotBones, 0, _slotBones.Length);
        Array.Clear(_slotAncestors, 0, _slotAncestors.Length);
    }

    private Transform FindCommonAncestor(Transform bone)
    {
        for (var node = bone; node != null; node = node.parent)
        {
            for (int i = 0; i < _cameraChain.Count; i++)
            {
                if (ReferenceEquals(_cameraChain[i], node)) return node;
            }
        }

        return null;
    }

    // Pose of `node` in the child space of `ancestor` (the space in which the ancestor's children's localPosition is expressed), from local
    // TRS values only. False when `ancestor` is not on node's parent chain.
    private static bool TryPoseInAncestor(Transform node, Transform ancestor, out Vec3d position, out Quatd rotation)
    {
        position = default;
        rotation = Quatd.Identity;
        if (ReferenceEquals(node, ancestor)) return true;
        position = Vec3d.Of(node.localPosition);
        rotation = Quatd.Of(node.localRotation);
        var parent = node.parent;
        while (!ReferenceEquals(parent, ancestor))
        {
            if (parent == null) return false;
            var scale = parent.localScale;
            var parentRotation = Quatd.Of(parent.localRotation);
            position = Vec3d.Of(parent.localPosition) + parentRotation.Rotate(new Vec3d(position.X * scale.x, position.Y * scale.y, position.Z * scale.z));
            rotation = parentRotation.Mul(rotation);
            parent = parent.parent;
        }

        return true;
    }

    // camera^-1 * bone through the common ancestor. The ancestor's own scale is a common factor of both poses (world = ancestor TR * scale * local),
    // applied once to the difference, which assumes it is uniform, as the world-space cameraSpace does.
    private static bool TryRelativeViaAncestor(Transform camera, Transform bone, Transform ancestor, out Vec3d position, out Quatd rotation)
    {
        position = default;
        rotation = Quatd.Identity;
        if (!TryPoseInAncestor(camera, ancestor, out var cameraPosition, out var cameraRotation)) return false;
        if (!TryPoseInAncestor(bone, ancestor, out var bonePosition, out var boneRotation)) return false;
        var scale = ancestor.lossyScale;
        var delta = bonePosition - cameraPosition;
        var inverse = cameraRotation.Conjugate();
        position = inverse.Rotate(new Vec3d(delta.X * scale.x, delta.Y * scale.y, delta.Z * scale.z));
        rotation = inverse.Mul(boneRotation).Normalized();
        return true;
    }

    private static void RelativeViaWorld(Transform camera, Transform bone, out Vec3d position, out Quatd rotation)
    {
        var inverse = Quatd.Of(camera.rotation).Conjugate();
        position = inverse.Rotate(Vec3d.Of(bone.position) - Vec3d.Of(camera.position));
        rotation = inverse.Mul(Quatd.Of(bone.rotation)).Normalized();
    }

    // Writes relPosD, relRotD and relPrecision (leading ", "). The ancestor is cached per slot while the bone is unchanged and re-found when
    // the cached one is no longer on the chain.
    private void AppendRelativePose(StringBuilder sb, int slot, Transform bone)
    {
        var camera = _main.transform;
        Vec3d position = default;
        Quatd rotation = Quatd.Identity;
        var ancestor = ReferenceEquals(_slotBones[slot], bone) ? _slotAncestors[slot] : null;
        bool ok = ancestor != null && TryRelativeViaAncestor(camera, bone, ancestor, out position, out rotation);
        if (!ok)
        {
            ancestor = FindCommonAncestor(bone);
            _slotBones[slot] = bone;
            _slotAncestors[slot] = ancestor;
            ok = ancestor != null && TryRelativeViaAncestor(camera, bone, ancestor, out position, out rotation);
        }

        if (!ok) RelativeViaWorld(camera, bone, out position, out rotation);

        // relPosD is in the GL camera frame (z flipped, as cameraSpace). relRotD stays the plain Unity quaternion camera^-1 * transform in the
        // camera's local axes (+z forward); w >= 0 keeps its sign continuous.
        double sign = rotation.W < 0 ? -1 : 1;
        sb.Append(", \"relPosD\": ");
        TemporalCaptureJson.Doubles(sb, position.X, position.Y, -position.Z);
        sb.Append(", \"relRotD\": ");
        TemporalCaptureJson.Floats(sb, (float)(rotation.X * sign), (float)(rotation.Y * sign), (float)(rotation.Z * sign), (float)(rotation.W * sign));
        sb.Append(", \"relPrecision\": \"").Append(ok ? "ancestor" : "world").Append('"');
    }

    // Other plugins' settings that decide what the capture means, sampled at arm and at write time.
    private static bool? ReadPhysicsInterpolation()
    {
        if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(PhysicsGuid, out var info) || info.Instance == null) return null;
        return info.Instance.Config.TryGetEntry(PhysicsSection, PhysicsKey, out ConfigEntry<bool> entry) ? entry.Value : null;
    }

    private void AppendExternalSettings(StringBuilder sb)
    {
        sb.Append("{\n    \"fuckthesephysics.ViewmodelInterpolation.InterpolateFixedTick\": { \"atStart\": ");
        AppendNullableBool(sb, _physicsInterpolationAtStart);
        sb.Append(", \"atEnd\": ");
        AppendNullableBool(sb, ReadPhysicsInterpolation());
        sb.Append(" }\n  }");
    }

    private static void AppendNullableBool(StringBuilder sb, bool? value)
    {
        if (value.HasValue) TemporalCaptureJson.Bool(sb, value.Value);
        else sb.Append("null");
    }

    private void Finish()
    {
        var sb = new StringBuilder(8192);
        sb.Append("{\n  \"version\": 1,\n  \"eftBuild\": ");
        TemporalCaptureJson.String(sb, EftBuild);
        sb.Append(",\n  \"ftoVersion\": ");
        TemporalCaptureJson.String(sb, PluginInfo.Version);
        sb.Append(",\n  \"mode\": ");
        TemporalCaptureJson.String(sb, _poseOnly ? "PoseOnly" : "Full");
        sb.Append(",\n  \"createdUtc\": ");
        TemporalCaptureJson.String(sb, _createdUtc.ToString("o", CultureInfo.InvariantCulture));
        sb.Append(",\n  \"notes\": ");
        TemporalCaptureJson.String(sb, _notes);
        sb.Append(",\n  \"deviations\": ");
        TemporalCaptureJson.String(sb, _poseOnly ? PoseOnlyDeviations : Deviations);
        sb.Append(",\n  \"externalSettings\": ");
        AppendExternalSettings(sb);
        sb.Append(",\n  \"frames\": [\n");
        for (int i = 0; i < _frames.Count; i++)
        {
            var frame = _frames[i];
            if (i > 0) sb.Append(",\n");
            if (frame.Head == null) throw new InvalidOperationException("frame " + frame.Index + " never finished its pre-cull setup");
            sb.Append(frame.Head);
            sb.Append(",\n      \"textures\": [");
            for (int t = 0; t < frame.Textures.Count; t++)
            {
                var texture = frame.Textures[t];
                sb.Append(t > 0 ? ",\n        " : "\n        ");
                sb.Append("{ \"name\": ");
                TemporalCaptureJson.String(sb, texture.Name);
                sb.Append(", \"file\": ");
                TemporalCaptureJson.String(sb, texture.File);
                sb.Append(", \"width\": ");
                TemporalCaptureJson.Integer(sb, texture.Width);
                sb.Append(", \"height\": ");
                TemporalCaptureJson.Integer(sb, texture.Height);
                sb.Append(", \"channels\": ");
                TemporalCaptureJson.Integer(sb, texture.Channels);
                sb.Append(", \"dtype\": ");
                TemporalCaptureJson.String(sb, texture.DType);
                sb.Append(", \"rowOrder\": \"bottomUp\", \"space\": ");
                TemporalCaptureJson.String(sb, texture.Space);
                sb.Append(" }");
            }

            sb.Append(frame.Textures.Count > 0 ? "\n      ]\n    }" : "]\n    }");
        }

        sb.Append("\n  ]\n}\n");
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "capture.json"), sb.ToString(), Utf8);
        string mode = _poseOnly ? "PoseOnly" : "Full";
        _lastFolder = _folder;
        _lastMode = mode;
        _lastFrames = _frames.Count;
        _lastOutcome = "written";
        Plugin.Log.LogInfo("Temporal capture written: " + _folder + " (" + _frames.Count + " frames, mode " + mode + ")");
        Cleanup(false, false);
    }

    // ---- Teardown ---------------------------------------------------------------------------------------------

    private void Abort(string reason)
    {
        Plugin.Log.LogWarning(_state == State.Idle ? "Temporal capture could not start: " + reason : "Temporal capture aborted: " + reason);
        _lastOutcome = (_state == State.Idle ? "could not start: " : "aborted: ") + reason;
        Cleanup(true, false);
    }

    private void RemoveCommands()
    {
        if (!_commandsInstalled) return;
        _commandsInstalled = false;
        if (_main == null) return;
        _main.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _forwardAlphaCommands);
    }

    // failed: delete the partial output. force: release every target at once (shutdown, after waiting for readbacks);
    // otherwise targets with a readback in flight are released by that readback's callback (its generation is stale).
    private void Cleanup(bool failed, bool force)
    {
        _capturing = false;
        RemoveCommands();
        _forwardAlphaCommands?.Release();
        _forwardAlphaCommands = null;
        if (_runner != null) UnityEngine.Object.Destroy(_runner.gameObject);
        _runner = null;
        for (int i = 0; i < _frames.Count; i++)
        {
            var textures = _frames[i].Textures;
            for (int t = 0; t < textures.Count; t++)
            {
                var texture = textures[t];
                if (force || !texture.Requested || texture.Written) Release(texture);
            }
        }

        _generation++;
        _frames.Clear();
        _current = null;
        _main = null;
        _mainLayer = null;
        _ssaa = null;
        _chunk = null;
        ClearCameraChain();
        _outstanding = 0;
        _state = State.Idle;
        if (failed && _folder != null)
        {
            try
            {
                if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
            }
            catch (Exception exception)
            {
                Plugin.Log.LogWarning("Temporal capture could not remove its partial output " + _folder + ": " + exception.Message);
            }
        }

        _folder = null;
    }

    private static void Release(CaptureTexture texture)
    {
        var target = texture.Target;
        texture.Target = null;
        if (target == null) return;
        target.Release();
        UnityEngine.Object.DestroyImmediate(target);
    }

    public void Dispose()
    {
        _ready = false;
        _capturing = false;
        _requested = false;
        if (_state != State.Idle || _frames.Count > 0)
        {
            try
            {
                AsyncGPUReadback.WaitAllRequests();
            }
            catch (Exception exception)
            {
                Plugin.Log.LogWarning("Temporal capture teardown: " + exception.Message);
            }

            Cleanup(true, true);
        }

        _harmony?.UnpatchSelf();
        _harmony = null;
        if (_material != null) UnityEngine.Object.Destroy(_material);
        _material = null;
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    // ---- report -----------------------------------------------------------------------------------------------------------

    internal static void Write(StringBuilder sb)
    {
        var capture = _instance;
        if (capture == null)
        {
            sb.AppendLine("not running: skipped on Fika headless, or it failed to start (see the log)");
        }
        else
        {
            sb.Append("state: ").Append(capture._state);
            if (capture._state != State.Idle)
            {
                sb.Append(" (").Append(capture._openedFrames).Append('/').Append(capture._targetFrames).Append(" frames opened, ")
                    .Append(capture._outstanding).Append(" readbacks outstanding)");
            }

            sb.AppendLine();
        }

        sb.Append("settings: mode ").Append(Settings.TemporalMode.Value).Append(", ").Append(Settings.TemporalFrames.Value)
            .Append(" frames (Full), ").Append(Settings.TemporalPoseFrames.Value).AppendLine(" frames (PoseOnly)");
        if (_lastFolder != null)
        {
            sb.Append("last capture: ").AppendLine(_lastFolder);
            sb.Append("last capture mode: ").Append(_lastMode).Append(", frames: ").Append(_lastFrames).AppendLine();
        }
        else
        {
            sb.AppendLine("last capture: none written since the game started");
        }

        sb.Append("last outcome: ").AppendLine(_lastOutcome ?? "none");
    }

    private sealed class CaptureTexture
    {
        internal string Name;
        internal string File;
        internal string DType;
        internal string Space;
        internal int Width;
        internal int Height;
        internal int Channels;
        internal int BytesPerPixel;
        internal RenderTexture Target;
        internal bool Requested;
        internal bool Written;
    }

    private sealed class CaptureFrame
    {
        internal readonly List<CaptureTexture> Textures;
        internal int Index;
        internal int FrameCount;
        internal bool InPreCull;
        internal bool HasDlss;
        internal bool HasOutputHdr;
        internal bool Requested;
        internal bool LdrCaptured;
        internal Vector2 DlssMvScale;
        internal bool HasFsr3;
        internal Fsr3Info Fsr3;
        internal string Fsr3Notes;
        internal CaptureTexture Ldr;
        internal string Head;

        internal CaptureFrame(int textureCapacity)
        {
            Textures = new List<CaptureTexture>(textureCapacity);
        }
    }

    // FSR3Wrapper state sampled in the PrepareOutput postfix; written as the frame's "fsr3" object.
    private struct Fsr3Info
    {
        internal int RenderWidth;
        internal int RenderHeight;
        internal int DisplayWidth;
        internal int DisplayHeight;
        internal float JitterX;
        internal float JitterY;
        internal float JitterPhaseCount;
        internal bool OpticOrCollimator;
        internal float ReactiveThreshold;
        internal bool ExternalCommandBuffer;
        internal int FrameNum;
    }

    // Cached accessors of FSR3Wrapper's private fields (EFT 0.16.9.40743); a missing or retyped field throws MissingFieldException at start.
    private sealed class Fsr3Fields
    {
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> BeforeAlpha;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> AfterAlpha;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> ReactiveMask;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> DilatedReactiveMasks;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> DilatedMotion0;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> DilatedMotion1;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> DilatedDepth;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> PreparedColor;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> LockStatus0;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> LockStatus1;
        internal AccessTools.FieldRef<FSR3Wrapper, RenderTexture> Upscaled;
        internal AccessTools.FieldRef<FSR3Wrapper, int[]> RenderSize;
        internal AccessTools.FieldRef<FSR3Wrapper, int[]> DisplaySize;
        internal AccessTools.FieldRef<FSR3Wrapper, float[]> JitterVec;
        internal AccessTools.FieldRef<FSR3Wrapper, float> JitterPhaseCount;
        internal AccessTools.FieldRef<FSR3Wrapper, bool> IsOddFrame;
        internal AccessTools.FieldRef<FSR3Wrapper, int> FrameNum;

        internal static Fsr3Fields Resolve() => new()
        {
            BeforeAlpha = Field<RenderTexture>("_beforeAlpha"),
            AfterAlpha = Field<RenderTexture>("_afterAlpha"),
            ReactiveMask = Field<RenderTexture>("_reactive_mask"),
            DilatedReactiveMasks = Field<RenderTexture>("_dilated_reactive_masks"),
            DilatedMotion0 = Field<RenderTexture>("_dilated_motion_vectors0"),
            DilatedMotion1 = Field<RenderTexture>("_dilated_motion_vectors1"),
            DilatedDepth = Field<RenderTexture>("_dilatedDepth"),
            PreparedColor = Field<RenderTexture>("_prepared_input_color"),
            LockStatus0 = Field<RenderTexture>("_lock_status0"),
            LockStatus1 = Field<RenderTexture>("_lock_status1"),
            Upscaled = Field<RenderTexture>("_upscaledBuf"),
            RenderSize = Field<int[]>("renderSize"),
            DisplaySize = Field<int[]>("displaySize"),
            JitterVec = Field<float[]>("jitterVec"),
            JitterPhaseCount = Field<float>("jitterPhaseCount"),
            IsOddFrame = Field<bool>("isOddFrame"),
            FrameNum = Field<int>("frameNum")
        };

        private static AccessTools.FieldRef<FSR3Wrapper, TField> Field<TField>(string name)
        {
            var field = AccessTools.DeclaredField(typeof(FSR3Wrapper), name);
            if (field == null || field.IsStatic || field.FieldType != typeof(TField))
            {
                throw new MissingFieldException("FSR3Wrapper." + name + " (" + typeof(TField).Name + ") not found");
            }

            return AccessTools.FieldRefAccess<FSR3Wrapper, TField>(name);
        }
    }

    private sealed class Readback
    {
        internal readonly TemporalCapture Owner;
        internal readonly CaptureTexture Texture;
        internal readonly int Generation;
        internal readonly Action<AsyncGPUReadbackRequest> Callback;

        internal Readback(TemporalCapture owner, CaptureTexture texture, int generation)
        {
            Owner = owner;
            Texture = texture;
            Generation = generation;
            Callback = Complete;
        }

        private void Complete(AsyncGPUReadbackRequest request) => Owner.OnReadback(this, request);
    }

    // Counts FixedUpdate calls for the pose block (Full and PoseOnly) and hosts the end-of-frame coroutine for output_ldr (Full only); it exists only while a capture runs.
    private sealed class CaptureRunner : MonoBehaviour
    {
        private static readonly WaitForEndOfFrame EndOfFrame = new();

        internal TemporalCapture Owner;
        internal int FixedCalls;

        internal IEnumerator Loop()
        {
            while (true)
            {
                yield return EndOfFrame;
                Owner.OnEndOfFrame();
            }
        }

        private void FixedUpdate() => FixedCalls++;
    }

    private struct Vec3d
    {
        internal double X;
        internal double Y;
        internal double Z;

        internal Vec3d(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        internal static Vec3d Of(Vector3 v) => new(v.x, v.y, v.z);
    }

    private struct Quatd
    {
        internal double X;
        internal double Y;
        internal double Z;
        internal double W;

        internal Quatd(double x, double y, double z, double w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        internal static Quatd Identity => new(0, 0, 0, 1);

        internal static Quatd Of(Quaternion q) => new(q.x, q.y, q.z, q.w);

        internal Quatd Conjugate() => new(-X, -Y, -Z, W);

        // Hamilton product: this applied after b.
        internal Quatd Mul(Quatd b) => new(
            W * b.X + X * b.W + Y * b.Z - Z * b.Y,
            W * b.Y - X * b.Z + Y * b.W + Z * b.X,
            W * b.Z + X * b.Y - Y * b.X + Z * b.W,
            W * b.W - X * b.X - Y * b.Y - Z * b.Z);

        internal Quatd Normalized()
        {
            double length = Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
            return length > 0 ? new Quatd(X / length, Y / length, Z / length, W / length) : Identity;
        }

        // v + 2w (q x v) + 2 q x (q x v)
        internal Vec3d Rotate(Vec3d v)
        {
            double tx = 2 * (Y * v.Z - Z * v.Y);
            double ty = 2 * (Z * v.X - X * v.Z);
            double tz = 2 * (X * v.Y - Y * v.X);
            return new Vec3d(v.X + W * tx + Y * tz - Z * ty, v.Y + W * ty + Z * tx - X * tz, v.Z + W * tz + X * ty - Y * tx);
        }
    }
}
