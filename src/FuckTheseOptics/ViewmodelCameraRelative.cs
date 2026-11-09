using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Visual;
using UnityEngine;
using UnityEngine.Events;

namespace FuckTheseOptics;

// CameraRelative / Enabled: managed side of the camera-relative viewmodel spike (docs/design.md, "Camera-relative viewmodel
// spike"; native side: native/ViewmodelHook.cpp, docs/research/native-viewmodel-hook.md). A native inline hook on
// BatchRenderer::RenderBatch in UnityPlayer.dll replaces, for the local first-person hands and weapon renderers drawn by the FPS
// camera's G-buffer and forward passes, the object matrix by a camera-relative one and the view matrix by a rotation-only one, so
// no vertex passes through a ~500 m float32 world position. This class owns everything the hook cannot know:
//
//   - loading FuckTheseOpticsNative.dll from ModPaths.PluginDir and the shared block (struct Shared mirrors the C layout; the
//     offsets are checked against constants at install);
//   - the renderer table (hands: PlayerBody.BodySkins[Hands]; weapon: every Mesh/SkinnedMeshRenderer under the hands controller's
//     game object), sorted by instance id;
//   - the per-frame translation of every renderer relative to the eye, computed in double from the local transform chains, because
//     the float world positions are exactly what is too coarse. Which chains exist is the result of reading EFT (docs/design.md):
//       * The FPS camera is a free object: FirstPersonCameraState.ManualLateUpdate copies Player.CameraPosition (the "Cam" child of
//         CameraContainer, under the player) into it, through CalculateSafePosition. The eye E is Player.CameraPosition.
//       * The hands skin renderer is under the player. E and the hands share an ancestor, so t = L_A * (P_hand - P_E) in double.
//       * The weapon container (ControllerGameObject) is a scene root. MovementContext.DefaultRotationFunction (called by
//         Player.MouseLook in VisualPass) writes container.SetPositionAndRotation(PlayerBones.Ribcage.Original.position,
//         HandsRotation) as float world values. While that link holds (|container - ribcage| below LinkTolerance), the container
//         origin is the ribcage's position, which is rebuilt in double from the player-side chain. Otherwise (mounted, stationary
//         weapon, vaulting) the container origin falls back to a float world difference.
//       * A SkinnedMeshRenderer is not drawn with its own localToWorldMatrix. Unity's SkinnedMeshRenderer::UpdateTransformInfo
//         (native, EFT's UnityPlayer.dll 2022.3.43f1) builds the node matrix from the actual root bone T (rootBone, or the renderer's
//         transform when none is set): for a mesh with bone weights it is T.rotation and T.position with scale forced to 1 (the skin
//         matrices are in that same frame); for a mesh without bone weights it is T.localToWorldMatrix. The table therefore keeps a
//         source transform per entry (T for skinned renderers, the renderer's transform otherwise) and builds the matrices from it.
//   - publishing (contract v6, native/ViewmodelHook.h): the shared block holds two pairs of frames. On the FPS camera's onPreRender (the
//     latest managed point before the render loop recomputes the device view matrix from the camera transform) the next FPS frame is
//     filled (view matrix as Unity uploads it, its translation-free copy, the camera position the matrices are relative to, ids,
//     matrices), published (ready = 1) and the write index flips, so a frame the hook may still be reading is never touched. The
//     optic camera's onPreRender does the same for the optic pair (frames 2/3, own write index; nested class OpticFrames, with the
//     optic pose sync on Application.onBeforeRender). The hook identifies a camera's draws by comparing the device's view matrix
//     with a frame's viewOrig; `enabled` is the master switch. Other cameras and onPostRender never touch the block.
//
// v4 diagnostics (docs/design.md, "v4 diagnostics"; the nested class V4 at the end of this file) tell three candidates for the
// remaining jumps apart without changing what is swapped: A missed FPS draws (per-entry swap counts harvested from a frame two
// FPS renders after its publication), B jitter already in the CPU pose chained here (camera-space step trace of the eyepiece,
// the receiver, the ribcage and Weapon_Root_Anim, the HandsContainer.WeaponRootAnim local pose, the state of PlayerBones.
// ShiftWeaponRoot's world-space write), C secondary passes drawn unswapped (the native per-class counters). The optic camera's
// view is also stored in a static from its onPreRender and copied into the next FPS frame at publish (opticView), which classifies
// optic draws that no optic frame covers.
//
// v5 chain snap trace (docs/design.md, "v5 chain snap trace"; the nested class V5): the local position and rotation of every node on
// the eye, ribcage, hands root-bone and weapon chains are recorded per published frame, and the report lists which node's step
// snaps by half a world ulp in the frames where the gun jumps, with the EFT code that writes that node.
//
// v6 motion vectors (docs/design.md section 4, docs/research/native-viewmodel-hook.md section 9; the nested class MotionVectors): with flag bit 5 the
// hook also swaps the motion-vector object pass, whose per-object matrices are otherwise still computed from float world matrices. Every published frame
// carries the camera-relative non-jittered view-projection of its render and, per entry, the previous render's relative node matrix and view-projection.
//
// The callback exists only while the setting is on. An exception in it is logged once and latches the feature off.
// Nothing is logged per frame and the per-frame path does not allocate. Main thread only.
internal static unsafe class ViewmodelCameraRelative
{
    private const string NativeFileName = "FuckTheseOpticsNative.dll";
    private const int MaxEntries = 256;
    private const int FrameCountTotal = 4;          // frames 0/1: FPS camera pair, frames 2/3: optic camera pair
    private const int SharedVersion = 6;
    private const int FlagGBuffer = 1;
    private const int FlagForward = 2;
    private const int FlagCameraPosition = 4;       // _WorldSpaceCameraPos -= eyeWorld in swapped draws
    private const int FlagProbeBoxes = 8;           // reflection-probe positions and boxes -= eyeWorld in swapped draws
    private const int FlagLightPositions = 16;      // light positions -= eyeWorld in swapped draws
    private const int FlagMotionVectors = 32;       // v6: the motion-vector object pass is swapped too (camera-relative _NonJitteredVP / _PreviousVP / _PreviousM)
    private const int DefaultFlags = FlagGBuffer | FlagForward | FlagCameraPosition | FlagMotionVectors;
    private const int AllFlags = FlagGBuffer | FlagForward | FlagCameraPosition | FlagProbeBoxes | FlagLightPositions | FlagMotionVectors;
    private static ConfigEntry<int> _flagsSetting;

    // Bisecting aid for the spike: the published flags come from CameraRelative / Flags (read every frame).
    private static int CurrentFlags => _flagsSetting == null ? DefaultFlags : _flagsSetting.Value & AllFlags;
    private const int RefreshIntervalFrames = 16;
    private const float LinkTolerance = 2e-4f;      // metres: float32 rounding of the ribcage position at a few hundred metres is below this
    private const double ChainDeviationLimit = 0.01; // metres: a chain further from the float world difference than this is distrusted
    private const float MaxCameraOffset = 1f;       // FirstPersonCameraState.MAX_MOVE_DELTA: beyond this the camera is not following Player.CameraPosition
    private const byte GroupHands = 0;
    private const byte GroupWeapon = 1;
    private const int ModeHandsFloat = 2;           // HandsModes index: float world position difference
    private const int ModeWeaponFloat = 3;          // WeaponModes index: float world position difference
    private const int NodeInvalid = -2;             // transform is not below the frame root; node -1 is the frame root itself
    private const byte KindPlain = 0;               // MeshRenderer: the node matrix is renderer.localToWorldMatrix
    private const byte KindSkinnedNoScale = 1;      // SkinnedMeshRenderer with bone weights: TR of the actual root bone, scale 1
    private const byte KindSkinnedFull = 2;         // SkinnedMeshRenderer without bone weights: the actual root bone's localToWorldMatrix

    // Expected layout of FtoVmFrame / FtoVmShared (native/ViewmodelHook.h, contract v6): natural alignment, x64.
    private const int FrameReady = 0;
    private const int FrameCount = 4;
    private const int FrameFlags = 8;
    private const int FrameFrameId = 12;
    private const int FrameViewOrig = 16;
    private const int FrameViewRel = 80;
    private const int FrameEyeWorld = 144;
    private const int FramePad0 = 156;
    private const int FrameIds = 160;
    private const int FrameRelMatrix = 1184;
    private const int FrameOrigMatrix = 17568;
    private const int FrameBusy = 33952;
    private const int FrameSwapsG = 34976;
    private const int FrameSwapsF = 36000;
    private const int FrameOpticViewValid = 37024;
    private const int FramePad2 = 37028;
    private const int FrameOpticView = 37040;
    private const int FrameNonJitteredVpRel = 37104;
    private const int FramePreviousVpRel = 37168;
    private const int FrameHasPrev = 37232;
    private const int FrameSwapsM = 38256;
    private const int FramePrevRelMatrix = 39280;
    private const int FrameSize = 55664;
    private const int OffsetVersion = 0;
    private const int OffsetEnabled = 4;
    private const int OffsetWriteIndex = 8;
    private const int OffsetOpticWriteIndex = 12;
    private const int OffsetFrame0 = 16;
    private const int OffsetFrame1 = 55680;
    private const int OffsetFrame2 = 111344;
    private const int OffsetFrame3 = 167008;
    private const int OffsetCallsArmed = 222672;
    private const int OffsetSwapsGBuffer = 222680;
    private const int OffsetSwapsForward = 222688;
    private const int OffsetSkippedInstanced = 222696;
    private const int OffsetSkippedOtherCaller = 222704;
    private const int OffsetViewRestoreFailures = 222712;
    private const int OffsetSkippedNoFrameMatch = 222720;
    private const int OffsetSkippedBusy = 222728;
    private const int OffsetNoMatchGBuffer = 222736;
    private const int OffsetNoMatchForward = 222744;
    private const int OffsetNoMatchIdMissing = 222752;
    private const int OffsetBuiltinOverrides = 222760;
    private const int OffsetBuiltinSkipped = 222768;
    private const int OffsetNoMatchOptic = 222776;
    private const int OffsetNoMatchOther = 222784;
    private const int OffsetSkippedShadow = 222792;
    private const int OffsetSkippedDepth = 222800;
    private const int OffsetSkippedMotionVectors = 222808;
    private const int OffsetSkippedOtherJob = 222816;
    private const int OffsetSkippedUnclassified = 222824;
    private const int OffsetUnclassifiedTruncated = 222832;
    private const int OffsetMaxNodeVsOrigDelta = 222840;
    private const int OffsetLastSwapId = 222844;
    private const int OffsetMaxNoMatchDelta = 222848;
    private const int OffsetLastNoMatchDelta = 222852;
    private const int OffsetLastNoMatchCaller = 222856;
    private const int OffsetLastNoMatchFrame = 222860;
    private const int OffsetLastNoMatchFrameId = 222864;
    private const int OffsetLastNoMatchId = 222868;
    private const int OffsetLastNoMatchReason = 222872;
    private const int OffsetNoMatchSeq = 222876;
    private const int OffsetNoMatchLock = 222880;
    private const int OffsetLastNoMatchOpticDelta = 222884;
    private const int OffsetLastNoMatchView = 222888;
    private const int OffsetLastUnclassifiedRva = 222952;
    private const int OffsetPad3 = 222956;
    private const int OffsetSwapsOptic = 222960;
    private const int OffsetSwapsMotion = 222968;
    private const int OffsetSwapsMotionOptic = 222976;
    private const int OffsetMotionNoFrame = 222984;
    private const int OffsetMotionNoPrev = 222992;
    private const int OffsetMotionFlagOff = 223000;
    private const int OffsetMotionGuard = 223008;
    private const int SharedSize = 223016;

    private const int SkipNoPlayer = 0;
    private const int SkipNotFirstPerson = 1;
    private const int SkipCameraOffset = 2;
    private const int SkipTable = 3;
    private const int SkipNoVisible = 4;
    private static readonly string[] SkipNames =
    {
        "no local player or eye transform", "not first person", "camera further than 1 m from the eye", "renderer table unavailable", "no visible table renderer"
    };

    private static readonly string[] HandsModes =
    {
        "none yet",
        "double: local TRS chain to the common ancestor of the eye and the hands",
        "float: world position difference (no common ancestor)"
    };

    private static readonly string[] WeaponModes =
    {
        "none yet",
        "double: container-local TRS chain + ribcage origin rebuilt from the player-side chain in double (link holds)",
        "mixed: container-local TRS chain in double + float container origin minus camera position (ribcage link does not hold)",
        "float: world position difference"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Frame
    {
        public int ready;
        public int count;
        public int flags;
        public int frameId;
        public fixed float viewOrig[16];
        public fixed float viewRel[16];
        public fixed float eyeWorld[3];
        public int pad0;
        public fixed int ids[MaxEntries];
        public fixed float relMatrix[MaxEntries * 16];
        public fixed float origMatrix[MaxEntries * 16];
        public fixed int busy[MaxEntries];
        public fixed int swapsG[MaxEntries];
        public fixed int swapsF[MaxEntries];
        public int opticViewValid;
        public fixed int pad2[3];
        public fixed float opticView[16];
        public fixed float nonJitteredVPRel[16];
        public fixed float previousVPRel[16];
        public fixed int hasPrev[MaxEntries];
        public fixed int swapsM[MaxEntries];
        public fixed float prevRelMatrix[MaxEntries * 16];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Shared
    {
        public int version;
        public int enabled;
        public int writeIndex;
        public int opticWriteIndex;
        public Frame frame0;
        public Frame frame1;
        public Frame frame2;
        public Frame frame3;
        public long callsArmed;
        public long swapsGBuffer;
        public long swapsForward;
        public long skippedInstanced;
        public long skippedOtherCaller;
        public long viewRestoreFailures;
        public long skippedNoFrameMatch;
        public long skippedBusy;
        public long noMatchGBuffer;
        public long noMatchForward;
        public long noMatchIdMissing;
        public long builtinOverrides;
        public long builtinSkipped;
        public long noMatchOptic;
        public long noMatchOther;
        public long skippedShadow;
        public long skippedDepth;
        public long skippedMotionVectors;
        public long skippedOtherJob;
        public long skippedUnclassified;
        public long unclassifiedTruncated;
        public float maxNodeVsOrigDelta;
        public int lastSwapId;
        public float maxNoMatchDelta;
        public float lastNoMatchDelta;
        public int lastNoMatchCaller;
        public int lastNoMatchFrame;
        public int lastNoMatchFrameId;
        public int lastNoMatchId;
        public int lastNoMatchReason;
        public int noMatchSeq;
        public int noMatchLock;
        public float lastNoMatchOpticDelta;
        public fixed float lastNoMatchView[16];
        public int lastUnclassifiedRva;
        public int pad3;
        public long swapsOptic;
        public long swapsMotion;
        public long swapsMotionOptic;
        public long motionNoFrame;
        public long motionNoPrev;
        public long motionFlagOff;
        public long motionGuard;
    }

    // Frames 0/1 are the FPS pair, 2/3 the optic pair (the fields are contiguous: VerifyLayout checks every frame offset).
    private static Frame* FrameAt(Shared* s, int index) => (Frame*)&s->frame0 + index;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IntFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr PointerFn();

    [DllImport("kernel32", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string fileName);

    [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    private static readonly Camera.CameraCallback PreRenderCallback = OnPreRender;
    private static readonly UnityAction BeforeRenderCallback = OnBeforeRender;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static ConfigEntry<bool> _setting;
    private static bool _failed;
    private static string _failure;
    private static bool _attached;
    private static bool _hookInstalled;
    private static string _installStatus = "not attempted";
    private static string _uninstallStatus = "(never uninstalled)";
    private static string _nativePath;
    private static IntPtr _module;
    private static Shared* _shared;
    private static IntFn _nativeInstall;
    private static IntFn _nativeUninstall;
    private static VoidFn _nativeResetCounters;
    private static PointerFn _nativeShared;
    private static PointerFn _nativeLastError;

    // Renderer table, sorted by instance id. EntryNode is a node index (-1: the entry is the frame root, NodeInvalid: no chain) of
    // EntrySource, the transform the node matrix comes from (the renderer's own, or the actual root bone of a skinned renderer).
    private static readonly Renderer[] EntryRenderer = new Renderer[MaxEntries];
    private static readonly int[] EntryId = new int[MaxEntries];
    private static readonly byte[] EntryGroup = new byte[MaxEntries];
    private static readonly byte[] EntryKind = new byte[MaxEntries];
    private static readonly Transform[] EntrySource = new Transform[MaxEntries];
    private static readonly double[] EntrySourceDelta = new double[MaxEntries];   // metres, last frame: |node matrix - renderer.localToWorldMatrix| translation
    private static readonly int[] EntryNode = new int[MaxEntries];
    private static readonly byte[] EntryExpect = new byte[MaxEntries];   // v4: bit 0 a G-buffer draw is expected (a material has a Deferred pass), bit 1 a forward draw (ForwardBase, no Deferred)
    private static readonly byte[] EntryTag = new byte[MaxEntries];      // v4: bit 0 path contains "scope", bit 1 "reciever"/"receiver", bit 2 "lod0"
    private static int _entryCount;
    private static readonly HashSet<int> Seen = new HashSet<int>();
    private static readonly List<Renderer> Scratch = new List<Renderer>(256);
    private static readonly List<Transform> Chain = new List<Transform>(32);
    private static readonly Dictionary<Transform, int> NodeIndex = new Dictionary<Transform, int>();

    // Transform nodes in parent-before-child order. _nodeAffine holds, per node, the node's pose in its frame root's local space
    // (frame root = hands tree: the common ancestor of eye and hands; weapon tree: the controller game object): 9 doubles of
    // row-major linear part, then 3 of translation.
    private static Transform[] _nodeTransform = new Transform[256];
    private static int[] _nodeParent = new int[256];
    private static double[] _nodeAffine = new double[256 * 12];
    private static int _nodeCount;

    private static Player _tablePlayer;
    private static Transform _tableEye;
    private static GameObject _tableController;
    private static Transform _handsRoot;
    private static Transform _weaponRoot;
    private static Transform _ribcage;
    private static bool _handsTreeOk;
    private static int _eyeNode = NodeInvalid;
    private static int _ribNode = NodeInvalid;
    private static int _rootAnimNode = NodeInvalid;  // PlayerBones.Weapon_Root_Anim in the hands tree (v4 trace)
    private static Transform _handsContainerRoot;    // HandsContainer.WeaponRootAnim (v4 trace)
    private static Transform _opticPivot;            // the optic camera's cameraPivot (the scope's ScopeData transform) when the table was built
    private static int _opticPivotNode = NodeInvalid; // its node in the weapon tree, NodeInvalid when it is not below the weapon container
    private static bool _lastLinkHolds;
    private static int _tableFrame;
    private static bool _tableDirty;
    private static int _tableHands, _tableWeapon, _tableDropped;
    private static int _refreshCount;
    private static string _handsRootName = "-";
    private static string _weaponRootName = "-";
    private static bool _eyeIsHandsCameraTransform;

    // Per-frame working data.
    private static readonly double[] LinkA = new double[9];
    private static readonly double[] LinkC = new double[9];
    private static readonly double[] QueryLinkA = new double[9];   // TryGetCameraRelative's own copies: a query never touches the publish path's working data
    private static readonly double[] QueryLinkC = new double[9];
    private static readonly Transform[] QueryChain = new Transform[32];  // TryGetCameraRelative(Transform): transforms between the queried one and the nearest table node
    private static readonly double[] QueryPose = new double[24];           // two 12-double poses, alternating while composing that chain

    // Statistics for the report (since the last report, except where noted).
    private static long _framesPublished, _framesSkipped, _chainFallbacks;
    private static readonly long[] SkipCounts = new long[SkipNames.Length];
    private static int _lastSkip = -1;
    private static int _lastCount, _lastHandsValid, _lastWeaponValid, _lastFallbackEntries;
    private static int _lastHandsMode, _lastWeaponMode;
    private static float _lastCameraOffset, _maxCameraOffset, _lastLinkDistance;
    private static double _maxDevHands, _maxDevWeapon;

    // Throws when the install itself fails (Plugin.TryStart logs it). A failed attach (missing DLL, layout mismatch, refused hook)
    // is an isolation boundary of its own: TryAttach logs once and the spike stays off until restart.
    internal static void Install()
    {
        if (_setting != null) return;
        _flagsSetting = Settings.CameraRelativeFlags;
        _failed = false;
        _failure = null;
        _nativePath = Path.Combine(ModPaths.PluginDir, NativeFileName);
        _setting = Settings.CameraRelativeEnabled;
        _setting.SettingChanged += OnSettingChanged;
        try
        {
            if (_setting.Value) TryAttach();
        }
        catch
        {
            Uninstall();
            throw;
        }
    }

    internal static void Uninstall()
    {
        if (_setting == null) return;
        _setting.SettingChanged -= OnSettingChanged;
        _setting = null;
        Detach();
    }

    private static void OnSettingChanged(object sender, EventArgs args)
    {
        try
        {
            if (_setting.Value) TryAttach();
            else Detach();
        }
        catch (Exception error)
        {
            Fail("detach", error);
        }
    }

    // A failed attach (missing DLL, layout mismatch, refused hook) is an isolation boundary: log once, stay off until restart.
    private static void TryAttach()
    {
        try { Attach(); }
        catch (Exception error) { Fail("attach", error); }
    }

    private static void Attach()
    {
        if (_failed) return;
        Detach();
        EnsureNative();
        int code = _nativeInstall();
        if (code != 0)
        {
            string text = LastNativeError();
            _installStatus = "native install failed: code " + code.ToString(Inv) + ", " + text;
            throw new InvalidOperationException("fto_vm_install returned " + code.ToString(Inv) + ": " + text);
        }

        _hookInstalled = true;
        if (_shared->version != SharedVersion)
        {
            throw new InvalidOperationException("shared block version " + _shared->version.ToString(Inv) + ", managed side expects " + SharedVersion.ToString(Inv));
        }

        _installStatus = "installed";
        ResetStatistics();
        Interlocked.Exchange(ref _shared->enabled, 0);
        for (int k = 0; k < FrameCountTotal; k++) ResetFrame(FrameAt(_shared, k));
        Volatile.Write(ref _shared->writeIndex, 0);
        Volatile.Write(ref _shared->opticWriteIndex, 0);
        OpticFrames.OnAttach();
        Camera.onPreRender += PreRenderCallback;
        Application.onBeforeRender += BeforeRenderCallback;
        _attached = true;
        Interlocked.Exchange(ref _shared->enabled, 1);
    }

    private static void ResetFrame(Frame* frame)
    {
        Interlocked.Exchange(ref frame->ready, 0);
        frame->count = 0;
        frame->flags = CurrentFlags;
        frame->frameId = 0;
        frame->eyeWorld[0] = 0f;
        frame->eyeWorld[1] = 0f;
        frame->eyeWorld[2] = 0f;
        frame->opticViewValid = 0;
    }

    // The master switch goes first: with enabled == 0 the hook runs the original code, whatever the frames contain.
    private static void Detach()
    {
        if (_shared != null) Interlocked.Exchange(ref _shared->enabled, 0);
        if (_attached)
        {
            Camera.onPreRender -= PreRenderCallback;
            Application.onBeforeRender -= BeforeRenderCallback;
            _attached = false;
        }

        if (!_hookInstalled) return;
        int code = _nativeUninstall();
        if (code < 0)
        {
            // The patch is still in place (disabled through enabled = 0); the next attach re-installs idempotently.
            string text = LastNativeError();
            _uninstallStatus = "FAILED code " + code.ToString(Inv) + (text.Length == 0 ? string.Empty : ", " + text) + ": the patch stays in place, disabled (enabled = 0)";
            _installStatus = "hook still patched but disabled (uninstall failed)";
            Plugin.Log?.LogWarning("Camera-relative viewmodel: fto_vm_uninstall failed with code " + code.ToString(Inv) + "; the hook stays patched but disabled.");
            return;
        }

        _hookInstalled = false;
        _uninstallStatus = "ok (code " + code.ToString(Inv) + ")";
        _installStatus = "uninstalled (setting off)";
    }

    private static void Fail(string where, Exception error)
    {
        if (_shared != null) Interlocked.Exchange(ref _shared->enabled, 0);
        if (_failed) return;
        _failed = true;
        _failure = where + ": " + error.Message;
        _installStatus = "failed: " + _failure;
        Plugin.Log?.LogWarning("Camera-relative viewmodel: " + where + " failed, spike disabled until restart (logged once): " + error);
        try { Detach(); }
        catch (Exception detachError) { Plugin.Log?.LogWarning("Camera-relative viewmodel: detach after failure also failed: " + detachError.Message); }
    }

    // ---------------------------------------------------------------- native library

    private static void EnsureNative()
    {
        if (_shared != null) return;
        VerifyLayout();
        if (!File.Exists(_nativePath)) throw new FileNotFoundException("native library not found", _nativePath);
        _module = LoadLibrary(_nativePath);
        if (_module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "LoadLibrary failed for " + _nativePath);

        _nativeInstall = Bind<IntFn>("fto_vm_install");
        _nativeUninstall = Bind<IntFn>("fto_vm_uninstall");
        _nativeShared = Bind<PointerFn>("fto_vm_shared");
        _nativeLastError = Bind<PointerFn>("fto_vm_last_error");
        _nativeResetCounters = Bind<VoidFn>("fto_vm_reset_counters");
        IntPtr block = _nativeShared();
        if (block == IntPtr.Zero) throw new InvalidOperationException("fto_vm_shared returned null");
        _shared = (Shared*)block;
    }

    private static T Bind<T>(string name) where T : class
    {
        IntPtr address = GetProcAddress(_module, name);
        if (address == IntPtr.Zero) throw new MissingMethodException(NativeFileName, name);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static string LastNativeError()
    {
        if (_nativeLastError == null) return string.Empty;
        IntPtr text = _nativeLastError();
        return text == IntPtr.Zero ? string.Empty : Marshal.PtrToStringAnsi(text) ?? string.Empty;
    }

    // The C# structs must match FtoVmFrame / FtoVmShared byte for byte, or the native hook would read and write the wrong fields.
    private static void VerifyLayout()
    {
        var mismatches = new StringBuilder();
        if (sizeof(Frame) != FrameSize) mismatches.Append(" sizeof(Frame)=").Append(sizeof(Frame)).Append(" (expected ").Append(FrameSize).Append(')');
        if (sizeof(Shared) != SharedSize) mismatches.Append(" sizeof(Shared)=").Append(sizeof(Shared)).Append(" (expected ").Append(SharedSize).Append(')');
        var probe = new Shared[1];
        fixed (Shared* s = probe)
        {
            long origin = (long)s;
            CheckOffset(mismatches, "version", (long)&s->version - origin, OffsetVersion);
            CheckOffset(mismatches, "enabled", (long)&s->enabled - origin, OffsetEnabled);
            CheckOffset(mismatches, "writeIndex", (long)&s->writeIndex - origin, OffsetWriteIndex);
            CheckOffset(mismatches, "opticWriteIndex", (long)&s->opticWriteIndex - origin, OffsetOpticWriteIndex);
            CheckOffset(mismatches, "frames[0]", (long)&s->frame0 - origin, OffsetFrame0);
            CheckOffset(mismatches, "frames[1]", (long)&s->frame1 - origin, OffsetFrame1);
            CheckOffset(mismatches, "frames[2]", (long)&s->frame2 - origin, OffsetFrame2);
            CheckOffset(mismatches, "frames[3]", (long)&s->frame3 - origin, OffsetFrame3);
            CheckOffset(mismatches, "callsArmed", (long)&s->callsArmed - origin, OffsetCallsArmed);
            CheckOffset(mismatches, "swapsGBuffer", (long)&s->swapsGBuffer - origin, OffsetSwapsGBuffer);
            CheckOffset(mismatches, "swapsForward", (long)&s->swapsForward - origin, OffsetSwapsForward);
            CheckOffset(mismatches, "skippedInstanced", (long)&s->skippedInstanced - origin, OffsetSkippedInstanced);
            CheckOffset(mismatches, "skippedOtherCaller", (long)&s->skippedOtherCaller - origin, OffsetSkippedOtherCaller);
            CheckOffset(mismatches, "viewRestoreFailures", (long)&s->viewRestoreFailures - origin, OffsetViewRestoreFailures);
            CheckOffset(mismatches, "skippedNoFrameMatch", (long)&s->skippedNoFrameMatch - origin, OffsetSkippedNoFrameMatch);
            CheckOffset(mismatches, "skippedBusy", (long)&s->skippedBusy - origin, OffsetSkippedBusy);
            CheckOffset(mismatches, "noMatchGBuffer", (long)&s->noMatchGBuffer - origin, OffsetNoMatchGBuffer);
            CheckOffset(mismatches, "noMatchForward", (long)&s->noMatchForward - origin, OffsetNoMatchForward);
            CheckOffset(mismatches, "noMatchIdMissing", (long)&s->noMatchIdMissing - origin, OffsetNoMatchIdMissing);
            CheckOffset(mismatches, "builtinOverrides", (long)&s->builtinOverrides - origin, OffsetBuiltinOverrides);
            CheckOffset(mismatches, "builtinSkipped", (long)&s->builtinSkipped - origin, OffsetBuiltinSkipped);
            CheckOffset(mismatches, "noMatchOptic", (long)&s->noMatchOptic - origin, OffsetNoMatchOptic);
            CheckOffset(mismatches, "noMatchOther", (long)&s->noMatchOther - origin, OffsetNoMatchOther);
            CheckOffset(mismatches, "skippedShadow", (long)&s->skippedShadow - origin, OffsetSkippedShadow);
            CheckOffset(mismatches, "skippedDepth", (long)&s->skippedDepth - origin, OffsetSkippedDepth);
            CheckOffset(mismatches, "skippedMotionVectors", (long)&s->skippedMotionVectors - origin, OffsetSkippedMotionVectors);
            CheckOffset(mismatches, "skippedOtherJob", (long)&s->skippedOtherJob - origin, OffsetSkippedOtherJob);
            CheckOffset(mismatches, "skippedUnclassified", (long)&s->skippedUnclassified - origin, OffsetSkippedUnclassified);
            CheckOffset(mismatches, "unclassifiedTruncated", (long)&s->unclassifiedTruncated - origin, OffsetUnclassifiedTruncated);
            CheckOffset(mismatches, "maxNodeVsOrigDelta", (long)&s->maxNodeVsOrigDelta - origin, OffsetMaxNodeVsOrigDelta);
            CheckOffset(mismatches, "lastSwapId", (long)&s->lastSwapId - origin, OffsetLastSwapId);
            CheckOffset(mismatches, "maxNoMatchDelta", (long)&s->maxNoMatchDelta - origin, OffsetMaxNoMatchDelta);
            CheckOffset(mismatches, "lastNoMatchDelta", (long)&s->lastNoMatchDelta - origin, OffsetLastNoMatchDelta);
            CheckOffset(mismatches, "lastNoMatchCaller", (long)&s->lastNoMatchCaller - origin, OffsetLastNoMatchCaller);
            CheckOffset(mismatches, "lastNoMatchFrame", (long)&s->lastNoMatchFrame - origin, OffsetLastNoMatchFrame);
            CheckOffset(mismatches, "lastNoMatchFrameId", (long)&s->lastNoMatchFrameId - origin, OffsetLastNoMatchFrameId);
            CheckOffset(mismatches, "lastNoMatchId", (long)&s->lastNoMatchId - origin, OffsetLastNoMatchId);
            CheckOffset(mismatches, "lastNoMatchReason", (long)&s->lastNoMatchReason - origin, OffsetLastNoMatchReason);
            CheckOffset(mismatches, "noMatchSeq", (long)&s->noMatchSeq - origin, OffsetNoMatchSeq);
            CheckOffset(mismatches, "noMatchLock", (long)&s->noMatchLock - origin, OffsetNoMatchLock);
            CheckOffset(mismatches, "lastNoMatchOpticDelta", (long)&s->lastNoMatchOpticDelta - origin, OffsetLastNoMatchOpticDelta);
            CheckOffset(mismatches, "lastNoMatchView", (long)s->lastNoMatchView - origin, OffsetLastNoMatchView);
            CheckOffset(mismatches, "lastUnclassifiedRva", (long)&s->lastUnclassifiedRva - origin, OffsetLastUnclassifiedRva);
            CheckOffset(mismatches, "pad3", (long)&s->pad3 - origin, OffsetPad3);
            CheckOffset(mismatches, "swapsOptic", (long)&s->swapsOptic - origin, OffsetSwapsOptic);
            CheckOffset(mismatches, "swapsMotion", (long)&s->swapsMotion - origin, OffsetSwapsMotion);
            CheckOffset(mismatches, "swapsMotionOptic", (long)&s->swapsMotionOptic - origin, OffsetSwapsMotionOptic);
            CheckOffset(mismatches, "motionNoFrame", (long)&s->motionNoFrame - origin, OffsetMotionNoFrame);
            CheckOffset(mismatches, "motionNoPrev", (long)&s->motionNoPrev - origin, OffsetMotionNoPrev);
            CheckOffset(mismatches, "motionFlagOff", (long)&s->motionFlagOff - origin, OffsetMotionFlagOff);
            CheckOffset(mismatches, "motionGuard", (long)&s->motionGuard - origin, OffsetMotionGuard);

            Frame* f = &s->frame0;
            long frameOrigin = (long)f;
            CheckOffset(mismatches, "frame.ready", (long)&f->ready - frameOrigin, FrameReady);
            CheckOffset(mismatches, "frame.count", (long)&f->count - frameOrigin, FrameCount);
            CheckOffset(mismatches, "frame.flags", (long)&f->flags - frameOrigin, FrameFlags);
            CheckOffset(mismatches, "frame.frameId", (long)&f->frameId - frameOrigin, FrameFrameId);
            CheckOffset(mismatches, "frame.viewOrig", (long)f->viewOrig - frameOrigin, FrameViewOrig);
            CheckOffset(mismatches, "frame.viewRel", (long)f->viewRel - frameOrigin, FrameViewRel);
            CheckOffset(mismatches, "frame.eyeWorld", (long)f->eyeWorld - frameOrigin, FrameEyeWorld);
            CheckOffset(mismatches, "frame.pad0", (long)&f->pad0 - frameOrigin, FramePad0);
            CheckOffset(mismatches, "frame.ids", (long)f->ids - frameOrigin, FrameIds);
            CheckOffset(mismatches, "frame.relMatrix", (long)f->relMatrix - frameOrigin, FrameRelMatrix);
            CheckOffset(mismatches, "frame.origMatrix", (long)f->origMatrix - frameOrigin, FrameOrigMatrix);
            CheckOffset(mismatches, "frame.busy", (long)f->busy - frameOrigin, FrameBusy);
            CheckOffset(mismatches, "frame.swapsG", (long)f->swapsG - frameOrigin, FrameSwapsG);
            CheckOffset(mismatches, "frame.swapsF", (long)f->swapsF - frameOrigin, FrameSwapsF);
            CheckOffset(mismatches, "frame.opticViewValid", (long)&f->opticViewValid - frameOrigin, FrameOpticViewValid);
            CheckOffset(mismatches, "frame.pad2", (long)f->pad2 - frameOrigin, FramePad2);
            CheckOffset(mismatches, "frame.opticView", (long)f->opticView - frameOrigin, FrameOpticView);
            CheckOffset(mismatches, "frame.nonJitteredVPRel", (long)f->nonJitteredVPRel - frameOrigin, FrameNonJitteredVpRel);
            CheckOffset(mismatches, "frame.previousVPRel", (long)f->previousVPRel - frameOrigin, FramePreviousVpRel);
            CheckOffset(mismatches, "frame.hasPrev", (long)f->hasPrev - frameOrigin, FrameHasPrev);
            CheckOffset(mismatches, "frame.swapsM", (long)f->swapsM - frameOrigin, FrameSwapsM);
            CheckOffset(mismatches, "frame.prevRelMatrix", (long)f->prevRelMatrix - frameOrigin, FramePrevRelMatrix);
        }

        if (mismatches.Length > 0) throw new InvalidOperationException("shared block layout differs from the contract:" + mismatches);
    }

    private static void CheckOffset(StringBuilder mismatches, string field, long actual, int expected)
    {
        if (actual != expected) mismatches.Append(' ').Append(field).Append('@').Append(actual).Append(" (expected ").Append(expected).Append(')');
    }

    // ---------------------------------------------------------------- per frame

    private static void OnPreRender(Camera camera)
    {
        if (_failed) return;
        try
        {
            if (!CameraManager.Exist) return;
            CameraManager manager = CameraManager.Instance;
            Camera fps = manager.Camera;
            if (fps == null) return;
            if (camera == fps)
            {
                Publish(fps);
                return;
            }

            V4.OnOtherCamera(camera, manager);
            OpticFrames.OnPreRender(camera, manager);
        }
        catch (Exception error)
        {
            Fail("Camera.onPreRender", error);
        }
    }

    // Application.onBeforeRender runs after every LateUpdate of the Unity frame (Unity's hook for late pose updates) and before any camera
    // culls or renders, so the optic camera pose sync does not depend on script execution order or on camera callback order.
    private static void OnBeforeRender()
    {
        if (_failed) return;
        try
        {
            OpticFrames.OnBeforeRender();
        }
        catch (Exception error)
        {
            Fail("Application.onBeforeRender", error);
        }
    }

    // Fills the frame the hook is not reading (writeIndex), publishes it and flips the index. A frame is only rewritten one FPS
    // render after it was published, and the previous frame stays untouched for the jobs of the render before. A frame with no
    // drawable renderer is published empty so a stale frame cannot outlive the state it described. eyeWorld is the camera position
    // Unity uses (camera.transform.position, as a float): every translation in the frame is relative to it. v4: the per-entry swap
    // counts of the frame being reused are harvested first (V4.Harvest) and then zeroed together with busy[]; the optic camera's
    // view of this Unity frame (stored by V4.OnOtherCamera) is copied in before ready = 1.
    private static void Publish(Camera fps)
    {
        Shared* s = _shared;
        int w = Volatile.Read(ref s->writeIndex) & 1;
        Frame* frame = w == 0 ? &s->frame0 : &s->frame1;
        Interlocked.Exchange(ref frame->ready, 0);
        V4.Harvest(frame, w);
        MotionVectors.Harvest(0, frame);
        V4.BeginFill(w);
        int count = Fill(fps, frame);
        Matrix4x4 view = fps.worldToCameraMatrix;
        Vector3 eyeWorld = fps.transform.position;
        frame->eyeWorld[0] = eyeWorld.x;
        frame->eyeWorld[1] = eyeWorld.y;
        frame->eyeWorld[2] = eyeWorld.z;
        *(Matrix4x4*)frame->viewOrig = view;
        view.m03 = 0f;
        view.m13 = 0f;
        view.m23 = 0f;
        *(Matrix4x4*)frame->viewRel = view;
        for (int i = 0; i < count; i++)
        {
            frame->busy[i] = 0;
            frame->swapsG[i] = 0;
            frame->swapsF[i] = 0;
            frame->swapsM[i] = 0;
        }

        MotionVectors.Publish(0, fps, frame, count, eyeWorld);
        frame->count = count;
        frame->flags = CurrentFlags;
        frame->frameId = Time.frameCount;
        V4.PublishOptic(frame);
        V4.EndFill(frame, w, count, eyeWorld, view);
        if (count > 0)
        {
            _framesPublished++;
            _lastCount = count;
        }

        Interlocked.Exchange(ref frame->ready, 1);
        Volatile.Write(ref s->writeIndex, 1 - w);
    }

    private static void Skip(int reason)
    {
        SkipCounts[reason]++;
        _lastSkip = reason;
        _framesSkipped++;
    }

    // Writes ids and matrices of the drawable table entries into the frame; returns how many (0: nothing to swap this frame).
    private static int Fill(Camera fps, Frame* frame)
    {
        Player player = MainPlayer();
        Transform eye = player == null ? null : player.CameraPosition;
        if (eye == null)
        {
            Skip(SkipNoPlayer);
            return 0;
        }

        if (!player.FirstPersonPointOfView)
        {
            Skip(SkipNotFirstPerson);
            return 0;
        }

        Transform cameraTransform = fps.transform;
        Vector3 cameraPosition = cameraTransform.position;
        Vector3 offsetVector = cameraPosition - eye.position;
        float offset = offsetVector.magnitude;
        _lastCameraOffset = offset;
        if (offset > _maxCameraOffset) _maxCameraOffset = offset;
        if (offset > MaxCameraOffset)
        {
            Skip(SkipCameraOffset);
            return 0;
        }

        GameObject controllerObject = ControllerObject(player);
        int frameNumber = Time.frameCount;
        if (_tablePlayer != player || _tableEye != eye || _tableController != controllerObject || _tableDirty
            || frameNumber < _tableFrame || frameNumber - _tableFrame >= RefreshIntervalFrames)
        {
            Rebuild(player, eye, controllerObject, frameNumber);
        }

        if (!UpdateNodes())
        {
            Rebuild(player, eye, controllerObject, frameNumber);
            if (!UpdateNodes())
            {
                Skip(SkipTable);
                return 0;
            }
        }

        V5.Capture();

        int written = WriteEntries(frame, cameraPosition, offsetVector);
        if (written == 0) Skip(SkipNoVisible);
        return written;
    }

    private static Player MainPlayer()
    {
        if (!Singleton<GameWorld>.Instantiated) return null;
        GameWorld world = Singleton<GameWorld>.Instance;
        return world == null ? null : world.MainPlayer;
    }

    private static GameObject ControllerObject(Player player)
    {
        Player.AbstractHandsController controller = player.HandsController;
        return controller == null ? null : controller.ControllerGameObject;
    }

    // Writes the visible table entries into the frame in id order (the table is sorted, so the subset is too) and returns how many
    // were written. The frame is only written here, while its ready flag is 0.
    private static int WriteEntries(Frame* frame, Vector3 cameraPosition, Vector3 offsetVector)
    {
        PrepareChains(cameraPosition, offsetVector, LinkA, LinkC, true, out ChainFrame chains);
        if (_handsTreeOk) V4.CaptureNodes(chains.eyeX, chains.eyeY, chains.eyeZ, chains.offsetX, chains.offsetY, chains.offsetZ);
        if (chains.linkMeasured) _lastLinkDistance = chains.linkDistance;
        _lastLinkHolds = chains.linkHolds;

        int written = 0, hands = 0, weapon = 0, fallbacks = 0;
        int handsMode = 0, weaponMode = 0;
        for (int i = 0; i < _entryCount; i++)
        {
            Renderer renderer = EntryRenderer[i];
            if (renderer == null)
            {
                _tableDirty = true;
                continue;
            }

            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
            if (!TryGetNodeMatrix(i, renderer, out Matrix4x4 basis)) continue;

            bool isHands = EntryGroup[i] == GroupHands;
            int mode = ResolveTranslation(i, basis.m03, basis.m13, basis.m23, in chains, cameraPosition, out double x, out double y, out double z, out double deviation, out bool fellBack);
            if (deviation >= 0)
            {
                if (isHands)
                {
                    if (deviation > _maxDevHands) _maxDevHands = deviation;
                }
                else if (deviation > _maxDevWeapon) _maxDevWeapon = deviation;
            }

            if (fellBack)
            {
                _chainFallbacks++;
                fallbacks++;
            }

            if (isHands)
            {
                hands++;
                handsMode = mode;
            }
            else
            {
                weapon++;
                weaponMode = mode;
            }
            V4.NoteEntry(i, written, renderer, x, y, z);

            Matrix4x4 relative = basis;
            relative.m03 = (float)x;
            relative.m13 = (float)y;
            relative.m23 = (float)z;
            frame->ids[written] = EntryId[i];
            *(Matrix4x4*)(frame->origMatrix + written * 16) = basis;
            *(Matrix4x4*)(frame->relMatrix + written * 16) = relative;
            written++;
        }

        _lastHandsValid = hands;
        _lastWeaponValid = weapon;
        _lastFallbackEntries = fallbacks;
        if (hands > 0) _lastHandsMode = handsMode;
        if (weapon > 0) _lastWeaponMode = weaponMode;
        return written;
    }

    // The matrix Unity's render node holds for table entry i (native: RenderNode+0x00). For a plain renderer that is its
    // localToWorldMatrix; for a skinned one it is built from the source transform (see the header comment). False (and the table is
    // marked dirty) when the source transform of a skinned entry was destroyed.
    private static bool TryGetNodeMatrix(int i, Renderer renderer, out Matrix4x4 basis)
    {
        basis = renderer.localToWorldMatrix;
        byte kind = EntryKind[i];
        if (kind == KindPlain) return true;
        Transform source = EntrySource[i];
        if (source == null)
        {
            _tableDirty = true;
            return false;
        }

        Matrix4x4 own = basis;
        basis = kind == KindSkinnedNoScale ? Matrix4x4.TRS(source.position, source.rotation, Vector3.one) : source.localToWorldMatrix;
        double sx = basis.m03 - (double)own.m03, sy = basis.m13 - (double)own.m13, sz = basis.m23 - (double)own.m23;
        EntrySourceDelta[i] = Math.Sqrt(sx * sx + sy * sy + sz * sz);
        return true;
    }

    // Per-frame chain data shared by every entry: the eye in the hands tree, the two world-space linear parts that turn frame-local
    // offsets into world offsets (in linkA / linkC), the camera offset, and the weapon container origin (link or float).
    private struct ChainFrame
    {
        public double[] linkA;
        public double[] linkC;
        public double eyeX, eyeY, eyeZ;
        public double offsetX, offsetY, offsetZ;
        public bool haveWeaponRoot;
        public bool linkMeasured;       // the container-to-ribcage distance was measured (linkDistance is valid)
        public bool linkHolds;
        public float linkDistance;
        public double linkX, linkY, linkZ;       // container origin relative to the camera through the ribcage chain (link holds)
        public double originX, originY, originZ; // container origin relative to the camera as a float difference (link does not hold)
    }

    // Reads the nodes' current poses (the caller updated the eye chain, and the ribcage chain when the weapon is included), the
    // hands root, the weapon container and the ribcage. includeWeapon false skips the container: weapon entries then have no chain.
    private static void PrepareChains(Vector3 cameraPosition, Vector3 offsetVector, double[] linkA, double[] linkC, bool includeWeapon, out ChainFrame c)
    {
        c = default;
        c.linkA = linkA;
        c.linkC = linkC;
        double[] affine = _nodeAffine;
        if (_handsTreeOk)
        {
            LoadLinear(_handsRoot.localToWorldMatrix, linkA);
            c.eyeX = affine[_eyeNode * 12 + 9];
            c.eyeY = affine[_eyeNode * 12 + 10];
            c.eyeZ = affine[_eyeNode * 12 + 11];
        }

        c.offsetX = offsetVector.x;
        c.offsetY = offsetVector.y;
        c.offsetZ = offsetVector.z;
        c.haveWeaponRoot = includeWeapon && _weaponRoot != null;
        Vector3 weaponOrigin = default;
        if (c.haveWeaponRoot)
        {
            LoadLinear(_weaponRoot.localToWorldMatrix, linkC);
            weaponOrigin = _weaponRoot.position;
            if (_handsTreeOk && _ribNode >= 0)
            {
                c.linkDistance = (weaponOrigin - _ribcage.position).magnitude;
                c.linkMeasured = true;
                c.linkHolds = c.linkDistance <= LinkTolerance;
                if (c.linkHolds)
                {
                    int r = _ribNode * 12 + 9;
                    Rotate(linkA, affine[r] - c.eyeX, affine[r + 1] - c.eyeY, affine[r + 2] - c.eyeZ, out c.linkX, out c.linkY, out c.linkZ);
                    c.linkX -= c.offsetX;
                    c.linkY -= c.offsetY;
                    c.linkZ -= c.offsetZ;
                }
            }
        }

        c.originX = weaponOrigin.x - (double)cameraPosition.x;
        c.originY = weaponOrigin.y - (double)cameraPosition.y;
        c.originZ = weaponOrigin.z - (double)cameraPosition.z;
    }

    // The translation (relative to the camera position) the frame holds for table entry i whose node matrix has the world translation
    // (worldX, worldY, worldZ): the chain value, or the float difference when no chain exists or it is further than
    // ChainDeviationLimit from it. Returns the mode (HandsModes / WeaponModes index; ModeHandsFloat / ModeWeaponFloat: float
    // difference). deviation is the chain's distance from the float difference, -1 when no chain was tried; fellBack is true when the
    // chain was distrusted. No statistics are touched here.
    private static int ResolveTranslation(int i, float worldX, float worldY, float worldZ, in ChainFrame c, Vector3 cameraPosition,
        out double x, out double y, out double z, out double deviation, out bool fellBack)
    {
        double[] affine = _nodeAffine;
        double floatX = worldX - (double)cameraPosition.x;
        double floatY = worldY - (double)cameraPosition.y;
        double floatZ = worldZ - (double)cameraPosition.z;
        x = floatX;
        y = floatY;
        z = floatZ;
        deviation = -1;
        fellBack = false;
        bool isHands = EntryGroup[i] == GroupHands;
        int node = EntryNode[i];
        int mode;
        if (isHands)
        {
            mode = ModeHandsFloat;
            if (_handsTreeOk && node != NodeInvalid)
            {
                mode = 1;
                double px = 0, py = 0, pz = 0;
                if (node >= 0)
                {
                    px = affine[node * 12 + 9];
                    py = affine[node * 12 + 10];
                    pz = affine[node * 12 + 11];
                }

                Rotate(c.linkA, px - c.eyeX, py - c.eyeY, pz - c.eyeZ, out x, out y, out z);
                x -= c.offsetX;
                y -= c.offsetY;
                z -= c.offsetZ;
            }
        }
        else
        {
            mode = ModeWeaponFloat;
            if (c.haveWeaponRoot && node != NodeInvalid)
            {
                double px = 0, py = 0, pz = 0;
                if (node >= 0)
                {
                    px = affine[node * 12 + 9];
                    py = affine[node * 12 + 10];
                    pz = affine[node * 12 + 11];
                }

                Rotate(c.linkC, px, py, pz, out x, out y, out z);
                if (c.linkHolds)
                {
                    mode = 1;
                    x += c.linkX;
                    y += c.linkY;
                    z += c.linkZ;
                }
                else
                {
                    mode = 2;
                    x += c.originX;
                    y += c.originY;
                    z += c.originZ;
                }
            }
        }

        int floatMode = isHands ? ModeHandsFloat : ModeWeaponFloat;
        if (mode == floatMode) return mode;
        double dx = x - floatX, dy = y - floatY, dz = z - floatZ;
        deviation = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (deviation > ChainDeviationLimit)
        {
            x = floatX;
            y = floatY;
            z = floatZ;
            mode = floatMode;
            fellBack = true;
        }

        return mode;
    }

    // ---------------------------------------------------------------- precise pose for other consumers (Optic Lock, weapon camo interop)

    // Camera-relative pose of a table renderer for the FPS camera's current transforms, in the hook's convention: model is the node
    // matrix of a plain MeshRenderer (renderer.localToWorldMatrix) with its translation replaced by (renderer origin - fps camera
    // position), composed in double through the chain a publish would use now; view is fps.worldToCameraMatrix without its
    // translation. view * model equals fps.worldToCameraMatrix * renderer.localToWorldMatrix without the float rounding of the large
    // world terms. False (outputs default) when the spike is not attached or latched, fps is not the FPS camera, the table is not
    // built for the current player, eye and controller (this never rebuilds: Rebuild allocates), the renderer is not a plain
    // MeshRenderer entry of it, the camera is further than MaxCameraOffset from the eye, or the entry would use the float
    // difference. Reads the transforms at call time: only the nodes of the eye, ribcage and entry chains are recomputed (the next
    // publish recomputes all of them, so the diagnostics, which record per publish, are not affected); no statistics are touched.
    // Main thread; does not allocate or log.
    internal static bool TryGetCameraRelative(Renderer renderer, Camera fps, out Matrix4x4 model, out Matrix4x4 view)
    {
        model = default;
        view = default;
        if (_failed || !_attached || _shared == null || renderer == null || fps == null) return false;
        try
        {
            return ComputeCameraRelative(renderer, fps, out model, out view);
        }
        catch (Exception error)
        {
            model = default;
            view = default;
            Fail("TryGetCameraRelative", error);
            return false;
        }
    }

    private static bool ComputeCameraRelative(Renderer renderer, Camera fps, out Matrix4x4 model, out Matrix4x4 view)
    {
        model = default;
        view = default;
        if (!CameraManager.Exist || CameraManager.Instance.Camera != fps) return false;
        Player player = MainPlayer();
        Transform eye = player == null ? null : player.CameraPosition;
        if (eye == null || !player.FirstPersonPointOfView) return false;
        if (_tablePlayer != player || _tableEye != eye || _tableController != ControllerObject(player)) return false;
        int index = V4.IndexIn(EntryId, _entryCount, renderer.GetInstanceID());
        if (index < 0 || EntryKind[index] != KindPlain || !ReferenceEquals(EntryRenderer[index], renderer)) return false;
        Vector3 cameraPosition = fps.transform.position;
        Vector3 offsetVector = cameraPosition - eye.position;
        if (offsetVector.magnitude > MaxCameraOffset) return false;
        if (!NodeRootsAlive()) return false;
        bool isHands = EntryGroup[index] == GroupHands;
        int node = EntryNode[index];
        if (_handsTreeOk && !UpdateNodeChain(_eyeNode)) return false;
        if (!isHands && _handsTreeOk && _ribNode >= 0 && !UpdateNodeChain(_ribNode)) return false;
        if (!UpdateNodeChain(node)) return false;

        PrepareChains(cameraPosition, offsetVector, QueryLinkA, QueryLinkC, !isHands, out ChainFrame chains);
        Matrix4x4 basis = renderer.localToWorldMatrix;
        int mode = ResolveTranslation(index, basis.m03, basis.m13, basis.m23, in chains, cameraPosition, out double x, out double y, out double z, out _, out _);
        if (mode == (isHands ? ModeHandsFloat : ModeWeaponFloat)) return false;
        basis.m03 = (float)x;
        basis.m13 = (float)y;
        basis.m23 = (float)z;
        model = basis;
        view = fps.worldToCameraMatrix;
        view.m03 = 0f;
        view.m13 = 0f;
        view.m23 = 0f;
        return true;
    }

    // Camera-relative localToWorld of a transform below the local player's weapon container, for the FPS camera or the optic camera
    // (weapon camo interop: the decals are drawn as meshes with float world matrices, which jitter against this viewmodel far from the
    // origin). model is transform.localToWorldMatrix with its translation replaced by (transform origin - camera position), composed
    // in double: the transform's origin in the weapon container's frame (the nearest table node below it, then its local TRS up to
    // the transform) goes through the same chain the publish uses (FPS camera: ResolveTranslation's weapon branch; optic camera: the
    // optic frame's chains relative to the eye minus the optic pivot's, plus pivot - camera). view is camera.worldToCameraMatrix
    // without its translation. False (outputs default) when the spike is not attached or latched, camera is neither the FPS camera
    // nor the current optic camera, the table is not current (this never rebuilds and never marks it dirty), the transform is not
    // below the weapon container (the hands tree is not supported), the chain is further than ChainDeviationLimit from the float
    // world difference, or the FPS camera is further than MaxCameraOffset from the eye. Reads the transforms at call time (only the
    // nodes of the eye, ribcage, pivot and the transform's chain are recomputed); no statistics are touched. Main thread; does not
    // allocate or log.
    internal static bool TryGetCameraRelative(Transform transform, Camera camera, out Matrix4x4 model, out Matrix4x4 view)
    {
        model = default;
        view = default;
        if (_failed || !_attached || _shared == null || transform == null || camera == null) return false;
        try
        {
            return ComputeCameraRelative(transform, camera, out model, out view);
        }
        catch (Exception error)
        {
            model = default;
            view = default;
            Fail("TryGetCameraRelative", error);
            return false;
        }
    }

    private static bool ComputeCameraRelative(Transform transform, Camera camera, out Matrix4x4 model, out Matrix4x4 view)
    {
        model = default;
        view = default;
        if (!CameraManager.Exist) return false;
        CameraManager manager = CameraManager.Instance;
        OpticCameraManager opticManager = null;
        if (manager.Camera != camera)
        {
            opticManager = manager.OpticCameraManager;
            if (opticManager == null || opticManager.Camera != camera) return false;
        }

        Player player = MainPlayer();
        Transform eye = player == null ? null : player.CameraPosition;
        if (eye == null || !player.FirstPersonPointOfView) return false;
        if (_tablePlayer != player || _tableEye != eye || _tableController != ControllerObject(player)) return false;
        if (_weaponRoot == null || !NodeRootsAlive()) return false;
        Transform pivot = null;
        if (opticManager != null)
        {
            pivot = OpticFrames.PivotOf(opticManager);
            if (_tableDirty || pivot == null || pivot != _opticPivot || _opticPivotNode == NodeInvalid) return false;
        }

        // The FPS chains are relative to the camera; the optic chains relative to the eye (offset zero), the pivot's chain is then taken off.
        Vector3 cameraPosition = camera.transform.position;
        Vector3 referencePosition = opticManager == null ? cameraPosition : eye.position;
        Vector3 offsetVector = opticManager == null ? cameraPosition - eye.position : Vector3.zero;
        if (offsetVector.magnitude > MaxCameraOffset) return false;
        if (_handsTreeOk && !UpdateNodeChain(_eyeNode)) return false;
        if (_handsTreeOk && _ribNode >= 0 && !UpdateNodeChain(_ribNode)) return false;
        if (opticManager != null && !UpdateNodeChain(_opticPivotNode)) return false;
        if (!TryGetWeaponFramePosition(transform, out double qx, out double qy, out double qz)) return false;

        PrepareChains(referencePosition, offsetVector, QueryLinkA, QueryLinkC, true, out ChainFrame chains);
        if (!chains.haveWeaponRoot) return false;
        Matrix4x4 basis = transform.localToWorldMatrix;
        ApplyWeaponChain(in chains, qx, qy, qz, out double x, out double y, out double z);
        if (ExceedsDeviation(x, y, z, basis.m03, basis.m13, basis.m23, referencePosition)) return false;
        if (opticManager != null)
        {
            double pqx = 0, pqy = 0, pqz = 0;
            if (_opticPivotNode >= 0)
            {
                int o = _opticPivotNode * 12 + 9;
                pqx = _nodeAffine[o];
                pqy = _nodeAffine[o + 1];
                pqz = _nodeAffine[o + 2];
            }

            ApplyWeaponChain(in chains, pqx, pqy, pqz, out double px, out double py, out double pz);
            Vector3 pivotPosition = pivot.position;
            if (ExceedsDeviation(px, py, pz, pivotPosition.x, pivotPosition.y, pivotPosition.z, referencePosition)) return false;
            x += (double)pivotPosition.x - cameraPosition.x - px;
            y += (double)pivotPosition.y - cameraPosition.y - py;
            z += (double)pivotPosition.z - cameraPosition.z - pz;
        }

        basis.m03 = (float)x;
        basis.m13 = (float)y;
        basis.m23 = (float)z;
        model = basis;
        view = camera.worldToCameraMatrix;
        view.m03 = 0f;
        view.m13 = 0f;
        view.m23 = 0f;
        return true;
    }

    // The weapon container's frame position (qx, qy, qz) relative to the reference position, as ResolveTranslation's weapon branch
    // and the optic frame compute it: rotated into the world, plus the container origin (ribcage link, else float difference).
    private static void ApplyWeaponChain(in ChainFrame c, double qx, double qy, double qz, out double x, out double y, out double z)
    {
        Rotate(c.linkC, qx, qy, qz, out x, out y, out z);
        if (c.linkHolds)
        {
            x += c.linkX;
            y += c.linkY;
            z += c.linkZ;
        }
        else
        {
            x += c.originX;
            y += c.originY;
            z += c.originZ;
        }
    }

    // Whether the chain value (x, y, z) is further than ChainDeviationLimit from the float world difference to the reference position.
    private static bool ExceedsDeviation(double x, double y, double z, float worldX, float worldY, float worldZ, Vector3 referencePosition)
    {
        double dx = x - (worldX - (double)referencePosition.x);
        double dy = y - (worldY - (double)referencePosition.y);
        double dz = z - (worldZ - (double)referencePosition.z);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz) > ChainDeviationLimit;
    }

    // The origin of a transform below the weapon container in the container's frame (the space of _nodeAffine's weapon nodes), in
    // double: the nearest table node on its way up (or the container itself) has a current affine, the transforms in between are
    // composed on top of it from their local TRS. False when the transform is not below the container (nor a weapon-tree node),
    // is deeper than QueryChain, or a transform in the chain was destroyed.
    private static bool TryGetWeaponFramePosition(Transform transform, out double x, out double y, out double z)
    {
        x = 0;
        y = 0;
        z = 0;
        Transform[] chain = QueryChain;
        int depth = 0;
        int node = -1;
        Transform t = transform;
        while (t != _weaponRoot)
        {
            if (t == null) return false;
            if (NodeIndex.TryGetValue(t, out int found))
            {
                node = found;
                break;
            }

            if (depth == chain.Length) return false;
            chain[depth++] = t;
            t = t.parent;
        }

        bool ok = TryComposeWeaponChain(node, depth, out x, out y, out z);
        Array.Clear(chain, 0, depth);
        return ok;
    }

    private static bool TryComposeWeaponChain(int node, int depth, out double x, out double y, out double z)
    {
        x = 0;
        y = 0;
        z = 0;
        if (node >= 0)
        {
            if (!UpdateNodeChain(node)) return false;
            int top = node;
            while (_nodeParent[top] >= 0) top = _nodeParent[top];
            if (_nodeTransform[top].parent != _weaponRoot) return false;
        }

        double[] source = _nodeAffine;
        int sourceOffset = node >= 0 ? node * 12 : -1;
        double[] pose = QueryPose;
        int destination = 0;
        for (int i = depth - 1; i >= 0; i--)
        {
            if (!ComposeLocal(QueryChain[i], source, sourceOffset, pose, destination)) return false;
            source = pose;
            sourceOffset = destination;
            destination = 12 - destination;
        }

        if (sourceOffset < 0) return true;
        x = source[sourceOffset + 9];
        y = source[sourceOffset + 10];
        z = source[sourceOffset + 11];
        return true;
    }

    private static void LoadLinear(Matrix4x4 m, double[] linear)
    {
        linear[0] = m.m00;
        linear[1] = m.m01;
        linear[2] = m.m02;
        linear[3] = m.m10;
        linear[4] = m.m11;
        linear[5] = m.m12;
        linear[6] = m.m20;
        linear[7] = m.m21;
        linear[8] = m.m22;
    }

    private static void Rotate(double[] linear, double x, double y, double z, out double rx, out double ry, out double rz)
    {
        rx = linear[0] * x + linear[1] * y + linear[2] * z;
        ry = linear[3] * x + linear[4] * y + linear[5] * z;
        rz = linear[6] * x + linear[7] * y + linear[8] * z;
    }

    // Recomputes every node's pose in its frame root's local space from the local TRS of the chain, in double. Returns false when a
    // node or a frame root was destroyed (the table must be rebuilt).
    private static bool UpdateNodes()
    {
        if (!NodeRootsAlive()) return false;
        for (int i = 0; i < _nodeCount; i++)
        {
            if (!UpdateNode(i)) return false;
        }

        return true;
    }

    // The node and its ancestors below the frame root, parents first (a node's parent always has the lower index). Shared ancestors of
    // several chains are recomputed per call; the chains are a handful of nodes deep.
    private static bool UpdateNodeChain(int node)
    {
        return node < 0 || (UpdateNodeChain(_nodeParent[node]) && UpdateNode(node));
    }

    private static bool NodeRootsAlive()
    {
        if (_handsTreeOk && _handsRoot == null) return false;
        if (_weaponRoot == null && _tableWeapon > 0) return false;
        return _ribNode < 0 || _ribcage != null;
    }

    // Recomputes one node from its local TRS and its parent's (already current) pose. False when the transform was destroyed.
    private static bool UpdateNode(int i)
    {
        int parent = _nodeParent[i];
        return ComposeLocal(_nodeTransform[i], _nodeAffine, parent < 0 ? -1 : parent * 12, _nodeAffine, i * 12);
    }

    // Writes the pose of transform (12 doubles at affine[o]) from its local TRS on top of the parent pose at parentAffine[q]; q < 0:
    // the parent is the frame root (identity). parentAffine and affine may be the same array, the ranges must not overlap. False
    // when the transform was destroyed.
    private static bool ComposeLocal(Transform transform, double[] parentAffine, int q, double[] affine, int o)
    {
        if (transform == null) return false;
        transform.GetLocalPositionAndRotation(out Vector3 position, out Quaternion rotation);
        Vector3 scale = transform.localScale;
        double qx = rotation.x, qy = rotation.y, qz = rotation.z, qw = rotation.w;
        double norm = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
        if (norm > 0)
        {
            qx /= norm;
            qy /= norm;
            qz /= norm;
            qw /= norm;
        }

        double xx = qx * qx, yy = qy * qy, zz = qz * qz, xy = qx * qy, xz = qx * qz, yz = qy * qz, wx = qw * qx, wy = qw * qy, wz = qw * qz;
        double l00 = (1 - 2 * (yy + zz)) * scale.x, l01 = 2 * (xy - wz) * scale.y, l02 = 2 * (xz + wy) * scale.z;
        double l10 = 2 * (xy + wz) * scale.x, l11 = (1 - 2 * (xx + zz)) * scale.y, l12 = 2 * (yz - wx) * scale.z;
        double l20 = 2 * (xz - wy) * scale.x, l21 = 2 * (yz + wx) * scale.y, l22 = (1 - 2 * (xx + yy)) * scale.z;
        if (q < 0)
        {
            affine[o] = l00;
            affine[o + 1] = l01;
            affine[o + 2] = l02;
            affine[o + 3] = l10;
            affine[o + 4] = l11;
            affine[o + 5] = l12;
            affine[o + 6] = l20;
            affine[o + 7] = l21;
            affine[o + 8] = l22;
            affine[o + 9] = position.x;
            affine[o + 10] = position.y;
            affine[o + 11] = position.z;
            return true;
        }

        double a00 = parentAffine[q], a01 = parentAffine[q + 1], a02 = parentAffine[q + 2];
        double a10 = parentAffine[q + 3], a11 = parentAffine[q + 4], a12 = parentAffine[q + 5];
        double a20 = parentAffine[q + 6], a21 = parentAffine[q + 7], a22 = parentAffine[q + 8];
        affine[o] = a00 * l00 + a01 * l10 + a02 * l20;
        affine[o + 1] = a00 * l01 + a01 * l11 + a02 * l21;
        affine[o + 2] = a00 * l02 + a01 * l12 + a02 * l22;
        affine[o + 3] = a10 * l00 + a11 * l10 + a12 * l20;
        affine[o + 4] = a10 * l01 + a11 * l11 + a12 * l21;
        affine[o + 5] = a10 * l02 + a11 * l12 + a12 * l22;
        affine[o + 6] = a20 * l00 + a21 * l10 + a22 * l20;
        affine[o + 7] = a20 * l01 + a21 * l11 + a22 * l21;
        affine[o + 8] = a20 * l02 + a21 * l12 + a22 * l22;
        affine[o + 9] = a00 * position.x + a01 * position.y + a02 * position.z + parentAffine[q + 9];
        affine[o + 10] = a10 * position.x + a11 * position.y + a12 * position.z + parentAffine[q + 10];
        affine[o + 11] = a20 * position.x + a21 * position.y + a22 * position.z + parentAffine[q + 11];
        return true;
    }

    // ---------------------------------------------------------------- renderer table

    // Runs when the player, the eye, the controller object or a table entry changed, and every RefreshIntervalFrames frames (weapon
    // parts are re-instantiated in place when the weapon is modified, and the hands skin is only looked up here). Allocates; rare.
    private static void Rebuild(Player player, Transform eye, GameObject controllerObject, int frame)
    {
        // A new owner (player, eye or weapon controller) has no previous render; a periodic rebuild keeps the ids, so the entries keep theirs.
        if (_tablePlayer != player || _tableEye != eye || _tableController != controllerObject) MotionVectors.ResetAll();
        _tablePlayer = player;
        _tableEye = eye;
        _tableController = controllerObject;
        _tableFrame = frame;
        _tableDirty = false;
        _refreshCount++;
        V4.BeforeRebuild();
        _entryCount = 0;
        _nodeCount = 0;
        _tableHands = 0;
        _tableWeapon = 0;
        _tableDropped = 0;
        NodeIndex.Clear();
        Seen.Clear();
        _handsRoot = null;
        _weaponRoot = null;
        _ribcage = null;
        _handsTreeOk = false;
        _eyeNode = NodeInvalid;
        _ribNode = NodeInvalid;
        _rootAnimNode = NodeInvalid;
        _opticPivot = null;
        _opticPivotNode = NodeInvalid;
        _handsContainerRoot = null;
        _handsRootName = "-";
        _weaponRootName = "-";

        PlayerBody body = player.PlayerBody;
        LoddedSkin handsSkin = null;
        if (body != null && body.BodySkins != null) body.BodySkins.TryGetValue(EBodyModelPart.Hands, out handsSkin);
        if (handsSkin != null)
        {
            foreach (Renderer renderer in handsSkin.GetRenderers()) AddEntry(renderer, GroupHands);
        }

        if (controllerObject != null)
        {
            _weaponRoot = controllerObject.transform;
            _weaponRootName = controllerObject.name;
            Scratch.Clear();
            controllerObject.GetComponentsInChildren(true, Scratch);
            for (int i = 0; i < Scratch.Count; i++) AddEntry(Scratch[i], GroupWeapon);
            Scratch.Clear();
        }

        PlayerBones bones = player.PlayerBones;
        if (bones != null && bones.Ribcage != null) _ribcage = bones.Ribcage.Original;
        _eyeIsHandsCameraTransform = IsHandsCameraTransform(player, eye);
        var spring = player.ProceduralWeaponAnimation == null ? null : player.ProceduralWeaponAnimation.HandsContainer;
        _handsContainerRoot = spring == null ? null : spring.WeaponRootAnim;

        // Frame root of the player side: an ancestor of the eye and of every hands renderer, and of the ribcage when it shares one.
        Transform root = eye.parent;
        for (int i = 0; i < _entryCount && root != null; i++)
        {
            if (EntryGroup[i] == GroupHands) root = CommonAncestor(root, EntrySource[i].parent);
        }

        if (root != null && _ribcage != null)
        {
            Transform withRibcage = CommonAncestor(root, _ribcage.parent);
            if (withRibcage != null) root = withRibcage;
        }

        if (root != null)
        {
            _handsRoot = root;
            _handsRootName = root.name;
            _eyeNode = AddChain(eye, root);
            _handsTreeOk = _eyeNode >= 0;
            if (_ribcage != null) _ribNode = AddChain(_ribcage, root);
            if (bones != null && bones.Weapon_Root_Anim != null) _rootAnimNode = AddChain(bones.Weapon_Root_Anim, root);
        }

        for (int i = 0; i < _entryCount; i++)
        {
            if (EntryGroup[i] == GroupHands) EntryNode[i] = _handsTreeOk ? AddChain(EntrySource[i], _handsRoot) : NodeInvalid;
            else EntryNode[i] = AddChain(EntrySource[i], _weaponRoot);
        }

        OpticFrames.AfterRebuild();
        SortEntries();
        V4.AfterRebuild(eye);
        V5.AfterRebuild();
    }

    // Whether the hands container's camera transform is the transform the FPS camera follows (reported only).
    private static bool IsHandsCameraTransform(Player player, Transform eye)
    {
        var hands = player.ProceduralWeaponAnimation == null ? null : player.ProceduralWeaponAnimation.HandsContainer;
        return hands != null && hands.CameraTransform == eye;
    }

    private static void AddEntry(Renderer renderer, byte group)
    {
        if (renderer == null || !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer)) return;
        int id = renderer.GetInstanceID();
        if (!Seen.Add(id)) return;
        if (_entryCount >= MaxEntries)
        {
            _tableDropped++;
            return;
        }

        // The actual root bone of a skinned renderer is rootBone, or the renderer's transform when none is set. A mesh with bind
        // poses is skinned with bone weights; its node matrix has no scale (docs/design.md, "Camera-relative viewmodel spike").
        Transform source = renderer.transform;
        byte kind = KindPlain;
        if (renderer is SkinnedMeshRenderer skinned)
        {
            if (skinned.rootBone != null) source = skinned.rootBone;
            Mesh mesh = skinned.sharedMesh;
            kind = mesh != null && mesh.bindposeCount > 0 ? KindSkinnedNoScale : KindSkinnedFull;
        }

        EntryRenderer[_entryCount] = renderer;
        EntryId[_entryCount] = id;
        EntryGroup[_entryCount] = group;
        EntryKind[_entryCount] = kind;
        EntrySource[_entryCount] = source;
        EntrySourceDelta[_entryCount] = 0;
        EntryNode[_entryCount] = NodeInvalid;
        V4.Classify(renderer, id, out EntryExpect[_entryCount], out EntryTag[_entryCount]);
        _entryCount++;
        if (group == GroupHands) _tableHands++;
        else _tableWeapon++;
    }

    private static void SortEntries()
    {
        for (int i = 1; i < _entryCount; i++)
        {
            Renderer renderer = EntryRenderer[i];
            int id = EntryId[i];
            byte group = EntryGroup[i];
            byte kind = EntryKind[i];
            Transform source = EntrySource[i];
            byte expect = EntryExpect[i];
            byte tag = EntryTag[i];
            int node = EntryNode[i];
            int j = i - 1;
            while (j >= 0 && EntryId[j] > id)
            {
                EntryRenderer[j + 1] = EntryRenderer[j];
                EntryId[j + 1] = EntryId[j];
                EntryGroup[j + 1] = EntryGroup[j];
                EntryKind[j + 1] = EntryKind[j];
                EntrySource[j + 1] = EntrySource[j];
                EntryExpect[j + 1] = EntryExpect[j];
                EntryTag[j + 1] = EntryTag[j];
                EntryNode[j + 1] = EntryNode[j];
                j--;
            }

            EntryRenderer[j + 1] = renderer;
            EntryId[j + 1] = id;
            EntryGroup[j + 1] = group;
            EntryKind[j + 1] = kind;
            EntrySource[j + 1] = source;
            EntryExpect[j + 1] = expect;
            EntryTag[j + 1] = tag;
            EntryNode[j + 1] = node;
        }
    }

    // Adds the chain of transforms strictly below root down to leaf (parents first, shared ancestors once) and returns the leaf's
    // node: -1 when the leaf is the root itself, NodeInvalid when it is not below the root.
    private static int AddChain(Transform leaf, Transform root)
    {
        Chain.Clear();
        Transform t = leaf;
        while (t != null && t != root)
        {
            Chain.Add(t);
            t = t.parent;
        }

        if (t == null && root != null) return NodeInvalid;
        int parent = -1;
        for (int i = Chain.Count - 1; i >= 0; i--)
        {
            Transform link = Chain[i];
            if (!NodeIndex.TryGetValue(link, out int index))
            {
                index = AddNode(link, parent);
                NodeIndex.Add(link, index);
            }

            parent = index;
        }

        return parent;
    }

    private static int AddNode(Transform transform, int parent)
    {
        if (_nodeCount == _nodeTransform.Length)
        {
            int size = _nodeCount * 2;
            Array.Resize(ref _nodeTransform, size);
            Array.Resize(ref _nodeParent, size);
            Array.Resize(ref _nodeAffine, size * 12);
        }

        _nodeTransform[_nodeCount] = transform;
        _nodeParent[_nodeCount] = parent;
        return _nodeCount++;
    }

    private static Transform CommonAncestor(Transform a, Transform b)
    {
        if (a == null || b == null) return null;
        int depthA = Depth(a);
        int depthB = Depth(b);
        while (depthA > depthB)
        {
            a = a.parent;
            depthA--;
        }

        while (depthB > depthA)
        {
            b = b.parent;
            depthB--;
        }

        while (a != b)
        {
            a = a.parent;
            b = b.parent;
            if (a == null || b == null) return null;
        }

        return a;
    }

    private static int Depth(Transform transform)
    {
        int depth = 0;
        for (Transform t = transform.parent; t != null; t = t.parent) depth++;
        return depth;
    }

    // ---------------------------------------------------------------- report

    private static void ResetStatistics()
    {
        _framesPublished = 0;
        _framesSkipped = 0;
        _chainFallbacks = 0;
        Array.Clear(SkipCounts, 0, SkipCounts.Length);
        _lastSkip = -1;
        _lastCount = _lastHandsValid = _lastWeaponValid = _lastFallbackEntries = 0;
        _lastHandsMode = _lastWeaponMode = 0;
        _lastCameraOffset = _maxCameraOffset = _lastLinkDistance = 0f;
        _maxDevHands = _maxDevWeapon = 0;
        _tablePlayer = null;
        _tableEye = null;
        _tableController = null;
        _entryCount = 0;
        _nodeCount = 0;
        _refreshCount = 0;
        V4.Reset();
        OpticFrames.Reset();
        MotionVectors.ResetAll();
        MotionVectors.ResetWindow();
    }

    internal static void Write(StringBuilder sb)
    {
        if (_setting == null)
        {
            sb.AppendLine("Camera-relative viewmodel spike is not installed.");
            return;
        }

        if (_failed) sb.Append("DISABLED after failure: ").AppendLine(_failure);
        sb.Append("setting: ").AppendLine(_setting.Value ? "on" : "off");
        sb.Append("install: ").AppendLine(_installStatus);
        sb.Append("uninstall: ").AppendLine(_uninstallStatus);
        sb.Append("native library: ").Append(_nativePath).Append(_module == IntPtr.Zero ? " (not loaded)" : " (loaded)").AppendLine();
        if (_shared == null) return;
        string nativeError = LastNativeError();
        sb.Append("native last error: ").AppendLine(nativeError.Length == 0 ? "(none)" : nativeError);
        sb.Append("shared block: size=").Append(sizeof(Shared)).Append(" (frame size ").Append(sizeof(Frame)).Append("; offsets verified at load), version=").Append(_shared->version)
            .Append(", enabled=").Append(Volatile.Read(ref _shared->enabled)).Append(", writeIndex=").Append(Volatile.Read(ref _shared->writeIndex))
            .Append(", opticWriteIndex=").Append(Volatile.Read(ref _shared->opticWriteIndex)).AppendLine();
        sb.Append("frames (0/1 FPS pair, 2/3 optic pair):");
        for (int k = 0; k < FrameCountTotal; k++)
        {
            Frame* shown = FrameAt(_shared, k);
            sb.Append(" [").Append(k).Append("] ready=").Append(Volatile.Read(ref shown->ready)).Append(" count=").Append(shown->count).Append(" frameId=").Append(shown->frameId).Append(k + 1 < FrameCountTotal ? ";" : string.Empty);
        }

        sb.AppendLine();
        sb.Append("frame flags: [0] ").Append(DescribeFlags(_shared->frame0.flags)).Append("; [1] ").Append(DescribeFlags(_shared->frame1.flags)).Append("; [2] ").Append(DescribeFlags(_shared->frame2.flags))
            .Append("; [3] ").Append(DescribeFlags(_shared->frame3.flags)).AppendLine();
        sb.Append("frame eyeWorld (camera.transform.position as published): [0] ").Append(FormatEye(_shared->frame0.eyeWorld)).Append("; [1] ").Append(FormatEye(_shared->frame1.eyeWorld))
            .Append("; [2] ").Append(FormatEye(_shared->frame2.eyeWorld)).Append("; [3] ").Append(FormatEye(_shared->frame3.eyeWorld)).AppendLine();
        if (!_hookInstalled)
        {
            sb.AppendLine("hook not installed: nothing else to report.");
            return;
        }

        sb.AppendLine();
        sb.Append("renderer table: ").Append(_entryCount).Append(" entries (hands ").Append(_tableHands).Append(", weapon ").Append(_tableWeapon)
            .Append("), dropped over ").Append(MaxEntries).Append(": ").Append(_tableDropped).Append(", transform nodes ").Append(_nodeCount)
            .Append(", rebuilds ").Append(_refreshCount).Append(", last at frame ").Append(_tableFrame).AppendLine();
        sb.Append("last published frame: ").Append(_lastCount).Append(" renderers (hands ").Append(_lastHandsValid).Append(", weapon ").Append(_lastWeaponValid)
            .Append("), entries on float fallback in that frame: ").Append(_lastFallbackEntries).AppendLine();
        sb.Append("frames published ").Append(_framesPublished).Append(", empty ").Append(_framesSkipped);
        for (int i = 0; i < SkipCounts.Length; i++)
        {
            if (SkipCounts[i] > 0) sb.Append("; ").Append(SkipNames[i]).Append(": ").Append(SkipCounts[i]);
        }

        sb.AppendLine(_lastSkip >= 0 ? " (last skip: " + SkipNames[_lastSkip] + ")" : string.Empty);
        sb.Append("mode hands: ").Append(HandsModes[_lastHandsMode]).Append("; frame root \"").Append(_handsRootName).Append('"').AppendLine();
        sb.Append("mode weapon: ").Append(WeaponModes[_lastWeaponMode]).Append("; container \"").Append(_weaponRootName).Append('"').AppendLine();
        sb.Append("eye E = Player.CameraPosition, same transform as HandsContainer.CameraTransform: ").AppendLine(_eyeIsHandsCameraTransform ? "yes" : "no");
        sb.Append("camera offset |camera.position - E|: last ").Append((_lastCameraOffset * 1000f).ToString("F3", Inv)).Append(" mm, max ")
            .Append((_maxCameraOffset * 1000f).ToString("F3", Inv)).AppendLine(" mm (non-zero = CalculateSafePosition moved the camera; the offset is subtracted from every translation)");
        sb.Append("weapon container vs PlayerBones.Ribcage.Original (float): ").Append((_lastLinkDistance * 1000f).ToString("F3", Inv))
            .Append(" mm, link tolerance ").Append((LinkTolerance * 1000f).ToString("F3", Inv)).AppendLine(" mm");
        sb.Append("double chain vs float world difference (max since last report): hands ").Append((_maxDevHands * 1000).ToString("F3", Inv))
            .Append(" mm, weapon ").Append((_maxDevWeapon * 1000).ToString("F3", Inv)).Append(" mm; entries that fell back to the float difference (chain further than ")
            .Append((ChainDeviationLimit * 1000).ToString("F0", Inv)).Append(" mm): ").Append(_chainFallbacks).AppendLine();
        WriteEntryKinds(sb);

        Shared* s = _shared;
        sb.AppendLine();
        sb.AppendLine("native counters since the last report:");
        sb.Append("  callsArmed=").Append(Interlocked.Read(ref s->callsArmed)).Append(" swapsGBuffer=").Append(Interlocked.Read(ref s->swapsGBuffer))
            .Append(" swapsForward=").Append(Interlocked.Read(ref s->swapsForward)).Append(" skippedInstanced=").Append(Interlocked.Read(ref s->skippedInstanced))
            .Append(" skippedOtherCaller=").Append(Interlocked.Read(ref s->skippedOtherCaller)).Append(" viewRestoreFailures=").Append(Interlocked.Read(ref s->viewRestoreFailures))
            .Append(" skippedNoFrameMatch=").Append(Interlocked.Read(ref s->skippedNoFrameMatch)).Append(" skippedBusy=").Append(Interlocked.Read(ref s->skippedBusy)).AppendLine();
        sb.Append("  skippedNoFrameMatch by caller: G-buffer ").Append(Interlocked.Read(ref s->noMatchGBuffer)).Append(", forward ").Append(Interlocked.Read(ref s->noMatchForward))
            .Append("; view matched a frame that lacks the id (noMatchIdMissing) ").Append(Interlocked.Read(ref s->noMatchIdMissing)).AppendLine();
        sb.Append("  builtinOverrides=").Append(Interlocked.Read(ref s->builtinOverrides)).Append(" builtinSkipped=").Append(Interlocked.Read(ref s->builtinSkipped)).AppendLine();
        sb.Append("  maxNodeVsOrigDelta=").Append((s->maxNodeVsOrigDelta * 1000f).ToString("F4", Inv)).Append(" mm, lastSwapId=").Append(s->lastSwapId).Append(", swapsOptic (of swapsGBuffer + swapsForward, drawn with an optic frame)=")
            .Append(Interlocked.Read(ref s->swapsOptic)).AppendLine();
        WriteNoMatch(sb, s);
        OpticFrames.Write(sb, s);
        MotionVectors.Write(sb, s);
        V4.Write(sb, s);
        V5.Write(sb);

        // The next report starts a new window for the native counters and for the managed maxima.
        _nativeResetCounters();
        V4.ResetWindow();
        OpticFrames.ResetWindow();
        MotionVectors.ResetWindow();
        _maxCameraOffset = 0f;
        _maxDevHands = 0;
        _maxDevWeapon = 0;
        _chainFallbacks = 0;
    }

    private static string DescribeFlags(int flags)
    {
        var text = new StringBuilder();
        text.Append(flags.ToString(Inv)).Append(" (");
        bool any = false;
        AppendFlag(text, flags, FlagGBuffer, "G-buffer swap", ref any);
        AppendFlag(text, flags, FlagForward, "forward swap", ref any);
        AppendFlag(text, flags, FlagCameraPosition, "_WorldSpaceCameraPos", ref any);
        AppendFlag(text, flags, FlagProbeBoxes, "probe boxes", ref any);
        AppendFlag(text, flags, FlagLightPositions, "light positions", ref any);
        AppendFlag(text, flags, FlagMotionVectors, "motion vectors", ref any);
        if (!any) text.Append("none");
        return text.Append(')').ToString();
    }

    private static void AppendFlag(StringBuilder text, int flags, int bit, string name, ref bool any)
    {
        if ((flags & bit) == 0) return;
        if (any) text.Append(", ");
        text.Append(name);
        any = true;
    }

    private static string FormatEye(float* eye)
    {
        return "(" + eye[0].ToString("F3", Inv) + ", " + eye[1].ToString("F3", Inv) + ", " + eye[2].ToString("F3", Inv) + ")";
    }

    private static string PathOf(Transform transform)
    {
        if (transform == null) return "(destroyed)";
        var path = new StringBuilder(transform.name);
        for (Transform t = transform.parent; t != null; t = t.parent) path.Insert(0, '/').Insert(0, t.name);
        return path.ToString();
    }

    // One line per skinned entry: which transform Unity's node matrix comes from and how far its translation is from the renderer's
    // own localToWorldMatrix (a plain renderer has no difference by definition).
    private static void WriteEntryKinds(StringBuilder sb)
    {
        int plain = 0, boneWeights = 0, noBoneWeights = 0;
        for (int i = 0; i < _entryCount; i++)
        {
            if (EntryKind[i] == KindPlain) plain++;
            else if (EntryKind[i] == KindSkinnedNoScale) boneWeights++;
            else noBoneWeights++;
        }

        sb.Append("entry kinds: plain MeshRenderer ").Append(plain).Append(", skinned with bone weights (node = rotation + position of the root bone, scale 1) ").Append(boneWeights)
            .Append(", skinned without bone weights (node = root bone localToWorldMatrix) ").Append(noBoneWeights).AppendLine();
        for (int i = 0; i < _entryCount; i++)
        {
            if (EntryKind[i] == KindPlain) continue;
            Renderer renderer = EntryRenderer[i];
            Transform source = EntrySource[i];
            if (renderer == null || source == null) continue;
            double delta = EntrySourceDelta[i];
            sb.Append("  skinned id ").Append(EntryId[i]).Append(' ').Append(PathOf(renderer.transform)).Append(" (").Append(EntryGroup[i] == GroupHands ? "hands" : "weapon")
                .Append("): source transform ").Append(source == renderer.transform ? "= the renderer's own (no rootBone)" : "= rootBone").Append(" \"").Append(PathOf(source))
                .Append("\"; origMatrix translation vs renderer.localToWorldMatrix translation: ").Append((delta * 1000).ToString("F3", Inv)).AppendLine(delta > 1e-4 ? " mm (differs)" : " mm (same)");
        }
    }

    // The last draw whose device view matched no published frame (native record, copied under the sequence counter) against the
    // frame it was nearest to, as two 4x4 blocks (rows of Matrix4x4, m_row_column), plus the maximum element deviation seen.
    private static void WriteNoMatch(StringBuilder sb, Shared* s)
    {
        sb.Append("  max element deviation of a no-match device view from the nearest frame viewOrig (since the last report): ").Append(s->maxNoMatchDelta.ToString("F6", Inv)).AppendLine();
        int sequence = Volatile.Read(ref s->noMatchSeq);
        if (sequence == 0)
        {
            sb.AppendLine("  last no-match record: none");
            return;
        }

        float delta = s->lastNoMatchDelta;
        int caller = s->lastNoMatchCaller;
        int nearest = s->lastNoMatchFrame;
        int recordedFrameId = s->lastNoMatchFrameId;
        int id = s->lastNoMatchId;
        int reason = s->lastNoMatchReason;
        float* device = stackalloc float[16];
        for (int i = 0; i < 16; i++) device[i] = s->lastNoMatchView[i];
        bool consistent = Volatile.Read(ref s->noMatchSeq) == sequence;

        sb.Append("  last no-match record #").Append(sequence).Append(consistent ? string.Empty : " (changed while copying: fields may mix two records)").Append(": caller ")
            .Append(caller == 1 ? "G-buffer" : caller == 2 ? "forward" : caller.ToString(Inv)).Append(", renderer id ").Append(id).Append(", ")
            .Append(reason == 1 ? "device view differs from every ready frame" : reason == 2 ? "device view matched a frame that lacks the id" : "reason " + reason.ToString(Inv))
            .Append(", smallest max element difference ").Append(delta.ToString("F6", Inv)).AppendLine();
        if (s->lastNoMatchOpticDelta >= 0f) sb.Append("  smallest max element difference of that draw's device view to an optic view published with a ready frame: ").Append(s->lastNoMatchOpticDelta.ToString("F6", Inv)).AppendLine();
        else sb.AppendLine("  no optic view was published with a ready frame at that draw");
        sb.AppendLine("  device view at that draw:");
        AppendMatrix(sb, device);
        if (nearest < 0 || nearest >= FrameCountTotal)
        {
            sb.AppendLine("  nearest frame: none was ready");
            return;
        }

        Frame* frame = FrameAt(s, nearest);
        int frameIdNow = frame->frameId;
        bool same = frameIdNow == recordedFrameId;
        sb.Append("  nearest frame [").Append(nearest).Append("] viewOrig (frameId then ").Append(recordedFrameId).Append(", now ").Append(frameIdNow)
            .AppendLine(same ? ": same frame, this is what the hook compared against):" : ": the frame was rewritten since, shown for reference only):");
        AppendMatrix(sb, frame->viewOrig);
        if (!same) return;
        int worst = 0;
        float worstDelta = 0f;
        for (int i = 0; i < 16; i++)
        {
            float difference = Math.Abs(device[i] - frame->viewOrig[i]);
            if (difference > worstDelta)
            {
                worstDelta = difference;
                worst = i;
            }
        }

        sb.Append("  largest element difference: m").Append(worst % 4).Append(worst / 4).Append(" = ").Append(worstDelta.ToString("F6", Inv)).AppendLine();
    }

    private static void AppendMatrix(StringBuilder sb, float* column)
    {
        for (int row = 0; row < 4; row++)
        {
            sb.Append("    [");
            for (int c = 0; c < 4; c++) sb.Append(' ').Append(column[c * 4 + row].ToString("F6", Inv).PadLeft(14));
            sb.AppendLine(" ]");
        }
    }

    // ---------------------------------------------------------------- v4 diagnostics

    // Diagnostics for the eyepiece and receiver jumps that remain with the swap working (docs/design.md, "v4 diagnostics").
    // Nothing here changes what is swapped.
    //   A. FPS draws of table renderers missed in some frames (the draw stays vanilla): the per-entry swap counts of a frame are
    //      harvested when the frame is about to be reused (two FPS renders after its publication), against the entry's Renderer.
    //      isVisible at publish and the pass its materials expect (LightMode tags).
    //   B. jitter already baked into the CPU pose that is chained here: a camera-space step trace of the eyepiece and receiver
    //      entries and of two player-side nodes (ribcage, PlayerBones.Weapon_Root_Anim), the HandsContainer.WeaponRootAnim local
    //      pose change, the state of PlayerBones.ShiftWeaponRoot's world-space write, and two float-grid quantisation tests.
    //   C. secondary passes drawn unswapped: the native per-class counters of skippedOtherCaller, printed here.
    // The optic camera's view is stored in a static from its onPreRender (it renders before the FPS camera in the same Unity frame)
    // and copied into the FPS frame at publish; the shared block is never touched from that callback. The per-frame work does not
    // allocate. An exception latches the diagnostics (not the spike) off and is logged once.
    private static class V4
    {
        private const int RingCapacity = 512;
        private const int RingMask = RingCapacity - 1;
        private const int RowsShown = 256;
        private const int Channels = 4;                 // world-position channels, camera-relative: the entries and two nodes of the player-side chain
        private const int ChannelEyepiece = 0;
        private const int ChannelReceiver = 1;
        private const int ChannelRibcage = 2;
        private const int ChannelRootAnim = 3;
        private const byte ExpectG = 1;
        private const byte ExpectF = 2;
        private const byte TagScope = 1;
        private const byte TagReceiver = 2;
        private const byte TagLod0 = 4;
        private const double StallLimit = 1e-6;         // metres: a camera-space step below this is a stall
        private const double JumpLimit = 20e-6;         // metres: a step above this is a jump while the median step is below JumpMedianLimit
        private const double JumpMedianLimit = 10e-6;
        private const double GridTolerance = 0.05;      // of one ulp
        private const int BranchNone = 0;
        private const int BranchLeftStance = 1;
        private const int BranchPositionCache = 2;
        private const int BranchIdentity = 3;
        private const int BranchBlend = 4;
        private const int MissRowsShown = 24;
        private const int EntryLinesShown = 40;

        private static readonly string[] ChannelNames = { "eyepiece", "receiver", "ribcage", "Weapon_Root_Anim" };
        private static readonly string[] BranchNames =
        {
            "not first person / no player",
            "left stance (curve >= 1, not sprinting): .position and .localPosition writes",
            "position cache > 0: SetPositionAndRotation(Lerp toward Weapon_Root_Third by the cache value)",
            "position cache 0, blend factor 0: SetPositionAndRotation with the pose it just read (identity write)",
            "position cache 0, blend factor > 0: SetPositionAndRotation(Lerp toward Weapon_Root_Third by max(left stance, third-person authority))"
        };

        private struct Row
        {
            public int frameId;
            public int skip;                        // SkipNames index when nothing was published, -1 otherwise
            public float dtMs;
            public int count;                       // entries in the published frame
            public int visible;                     // of those, Renderer.isVisible at publish
            public int visG, zeroG, visF, zeroF;    // harvest: visible entries expecting a G-buffer / forward draw, and how many got none
            public int drawsG, drawsF;              // harvest: swapped draws of the whole frame
            public bool harvested, eyepieceMissed, receiverMissed, opticValid, linkHolds;
            public float linkDistance;              // |weapon container - ribcage| (float), metres
            public float posCache, leftStance;
            public byte branch;
            public float rootAnimMove, rootAnimTurn; // HandsContainer.WeaponRootAnim local pose change since the previous row: metres, degrees; NaN: none
        }

        private struct EntryStats
        {
            public int published, visible, missG, missF, drawsG, drawsF, drawnInvisible, lastMissFrame;
        }

        private struct Summary
        {
            public int n, stalls, jumps;
            public double median, p95, max;
        }

        private static readonly Row[] Ring = new Row[RingCapacity];
        private static readonly double[] CamX = new double[RingCapacity * Channels];    // camera-space translation per row and channel, metres (NaN: not recorded)
        private static readonly double[] CamY = new double[RingCapacity * Channels];
        private static readonly double[] CamZ = new double[RingCapacity * Channels];
        private static readonly double[] Step = new double[RingCapacity * Channels];    // |change of the camera-space translation| since the previous row, metres (NaN: none)
        private static readonly double[] SortBuffer = new double[RingCapacity];
        private static int _head;                                                         // rows recorded since attach
        private static readonly int[] PubRow = new int[2];
        private static readonly bool[] PubValid = new bool[2];
        private static readonly bool[] PubVisible = new bool[2 * MaxEntries];
        private static int _visibleBase;
        private static readonly EntryStats[] Stats = new EntryStats[MaxEntries];
        private static readonly EntryStats[] OldStats = new EntryStats[MaxEntries];
        private static readonly int[] OldIds = new int[MaxEntries];
        private static readonly byte[] OldExpect = new byte[MaxEntries];
        private static readonly byte[] OldTag = new byte[MaxEntries];
        private static int _oldCount;
        private static readonly List<Material> Materials = new List<Material>(8);

        internal static int trace0 = -1, trace1 = -1;                            // table indices of the traced eyepiece / receiver entries
        private static int _traceId0, _traceId1;
        private static readonly string[] TraceNote = { "none", "none" };
        private static readonly bool[] CapValid = new bool[Channels];
        private static readonly int[] CapId = new int[Channels];
        private static readonly double[] CapX = new double[Channels];
        private static readonly double[] CapY = new double[Channels];
        private static readonly double[] CapZ = new double[Channels];
        private static readonly bool[] PrevValid = new bool[Channels];
        private static readonly int[] PrevId = new int[Channels];
        private static readonly double[] PrevCam = new double[Channels * 3];
        private static readonly double[] PrevAbs = new double[Channels * 3];
        private static bool _wraPrevValid;
        private static Vector3 _wraPrevPosition;
        private static Quaternion _wraPrevRotation;

        private static Matrix4x4 _opticView;
        private static int _opticFrame = -1, _fpsFrame = -1;
        private static long _opticRenders, _opticBefore, _opticAfter, _opticPublishes, _publishes;
        private static float _maxOpticStep;

        private static long _framesHarvested, _framesWithVisible, _framesWithMiss, _framesAllMissed;
        private static long _entryFramesVisG, _entryFramesMissG, _entryFramesVisF, _entryFramesMissF, _orphanEntries, _drawnInvisible;
        private static readonly long[] AbsOn = new long[Channels];
        private static readonly long[] AbsN = new long[Channels];
        private static readonly long[] StepOn = new long[Channels];
        private static readonly long[] StepN = new long[Channels];
        private static readonly long[] BranchFrames = new long[5];
        private static long _shiftUnavailable;
        private static float _minPositionCache = float.MaxValue, _maxPositionCache, _maxLeftStance;

        private static bool _diagFailed;
        private static string _diagFailure;

        internal static void Reset()
        {
            Array.Clear(Ring, 0, Ring.Length);
            _head = 0;
            PubValid[0] = false;
            PubValid[1] = false;
            _oldCount = 0;
            trace0 = -1;
            trace1 = -1;
            _traceId0 = 0;
            _traceId1 = 0;
            TraceNote[0] = "none";
            TraceNote[1] = "none";
            for (int k = 0; k < Channels; k++)
            {
                CapValid[k] = false;
                PrevValid[k] = false;
            }

            _wraPrevValid = false;
            _opticFrame = -1;
            _fpsFrame = -1;
            V5.Reset();
            ResetWindow();
        }

        // The managed counters of the report window (per-entry stats, optic counts, quantisation tests, branch counts); the ring keeps its rows.
        internal static void ResetWindow()
        {
            Array.Clear(Stats, 0, Stats.Length);
            _framesHarvested = _framesWithVisible = _framesWithMiss = _framesAllMissed = 0;
            _entryFramesVisG = _entryFramesMissG = _entryFramesVisF = _entryFramesMissF = _orphanEntries = _drawnInvisible = 0;
            _opticRenders = _opticBefore = _opticAfter = _opticPublishes = _publishes = 0;
            _maxOpticStep = 0f;
            Array.Clear(AbsOn, 0, Channels);
            Array.Clear(AbsN, 0, Channels);
            Array.Clear(StepOn, 0, Channels);
            Array.Clear(StepN, 0, Channels);
            Array.Clear(BranchFrames, 0, BranchFrames.Length);
            _shiftUnavailable = 0;
            _minPositionCache = float.MaxValue;
            _maxPositionCache = 0f;
            _maxLeftStance = 0f;
        }

        private static void Latch(string where, Exception error)
        {
            if (_diagFailed) return;
            _diagFailed = true;
            _diagFailure = where + ": " + error.Message;
            Plugin.Log?.LogWarning("Camera-relative viewmodel: v4 diagnostics " + where + " failed, diagnostics off until restart (logged once): " + error);
        }

        // ------------------------------------------------------------ optic camera

        // Camera.onPreRender of a camera other than the FPS camera. The optic camera (OpticCameraManager.Camera) renders before the
        // FPS camera of the same Unity frame; its view is only stored here, Publish copies it into the FPS frame.
        internal static void OnOtherCamera(Camera camera, CameraManager manager)
        {
            OpticCameraManager optic = manager.OpticCameraManager;
            if (optic == null) return;
            Camera opticCamera = optic.Camera;
            if (opticCamera == null || camera != opticCamera) return;
            Matrix4x4 view = camera.worldToCameraMatrix;
            int frame = Time.frameCount;
            if (_opticFrame >= 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    float difference = Math.Abs(view[i] - _opticView[i]);
                    if (difference > _maxOpticStep) _maxOpticStep = difference;
                }
            }

            _opticView = view;
            _opticFrame = frame;
            _opticRenders++;
            if (_fpsFrame == frame) _opticAfter++;
            else _opticBefore++;
        }

        // Before ready = 1: the optic view of this Unity frame, when the optic camera rendered in it.
        internal static void PublishOptic(Frame* frame)
        {
            _publishes++;
            if (_opticFrame != Time.frameCount)
            {
                frame->opticViewValid = 0;
                return;
            }

            *(Matrix4x4*)frame->opticView = _opticView;
            frame->opticViewValid = 1;
            _opticPublishes++;
        }

        // ------------------------------------------------------------ per frame

        internal static void BeginFill(int w)
        {
            _visibleBase = w * MaxEntries;
            for (int k = 0; k < Channels; k++) CapValid[k] = false;
            V5.BeginFrame();
        }

        // From WriteEntries, for every entry written into the frame: its visibility, and the published translation of the traced entries.
        internal static void NoteEntry(int index, int written, Renderer renderer, double x, double y, double z)
        {
            PubVisible[_visibleBase + written] = renderer.isVisible;
            if (index == trace0) Capture(ChannelEyepiece, EntryId[index], x, y, z);
            if (index == trace1) Capture(ChannelReceiver, EntryId[index], x, y, z);
        }

        // The player-side nodes, with the same chain arithmetic the hands entries use (frame-local difference to the eye, rotated by
        // the hands root's world linear part, minus the camera offset).
        internal static void CaptureNodes(double eyeX, double eyeY, double eyeZ, double offsetX, double offsetY, double offsetZ)
        {
            CaptureNode(ChannelRibcage, _ribNode, eyeX, eyeY, eyeZ, offsetX, offsetY, offsetZ);
            CaptureNode(ChannelRootAnim, _rootAnimNode, eyeX, eyeY, eyeZ, offsetX, offsetY, offsetZ);
        }

        private static void CaptureNode(int channel, int node, double eyeX, double eyeY, double eyeZ, double offsetX, double offsetY, double offsetZ)
        {
            if (node < 0) return;
            double[] affine = _nodeAffine;
            int o = node * 12 + 9;
            Rotate(LinkA, affine[o] - eyeX, affine[o + 1] - eyeY, affine[o + 2] - eyeZ, out double x, out double y, out double z);
            Capture(channel, -channel, x - offsetX, y - offsetY, z - offsetZ);
        }

        private static void Capture(int channel, int id, double x, double y, double z)
        {
            CapValid[channel] = true;
            CapId[channel] = id;
            CapX[channel] = x;
            CapY[channel] = y;
            CapZ[channel] = z;
        }

        internal static void EndFill(Frame* frame, int w, int count, Vector3 cameraPosition, in Matrix4x4 view)
        {
            _fpsFrame = frame->frameId;
            if (_diagFailed) return;
            try { Record(frame, w, count, cameraPosition, view); }
            catch (Exception error) { Latch("record", error); }
            if (_diagFailed) return;
            int row = ((_head - 1) & RingMask) * Channels;
            V5.EndFrame(Step[row + ChannelEyepiece], Step[row + ChannelReceiver]);
        }

        private static void Record(Frame* frame, int w, int count, Vector3 cameraPosition, in Matrix4x4 view)
        {
            int index = _head++;
            PubRow[w] = index;
            int slot = index & RingMask;
            ref Row row = ref Ring[slot];
            row = default;
            row.frameId = frame->frameId;
            row.skip = count > 0 ? -1 : _lastSkip;
            row.dtMs = Time.unscaledDeltaTime * 1000f;
            row.count = count;
            row.opticValid = frame->opticViewValid != 0;
            row.linkDistance = _lastLinkDistance;
            row.linkHolds = _lastLinkHolds;
            int visible = 0;
            for (int j = 0; j < count; j++)
            {
                if (PubVisible[_visibleBase + j]) visible++;
            }

            row.visible = visible;
            PubValid[w] = count > 0;
            for (int k = 0; k < Channels; k++) RecordChannel(k, slot * Channels + k, cameraPosition, view);
            RecordRootAnim(ref row);
            ReadShiftState(ref row);
        }

        private static void RecordChannel(int k, int cell, Vector3 cameraPosition, in Matrix4x4 view)
        {
            CamX[cell] = double.NaN;
            CamY[cell] = double.NaN;
            CamZ[cell] = double.NaN;
            Step[cell] = double.NaN;
            if (!CapValid[k])
            {
                PrevValid[k] = false;
                return;
            }

            double x = CapX[k], y = CapY[k], z = CapZ[k];
            double cx = view.m00 * x + view.m01 * y + view.m02 * z;
            double cy = view.m10 * x + view.m11 * y + view.m12 * z;
            double cz = view.m20 * x + view.m21 * y + view.m22 * z;
            CamX[cell] = cx;
            CamY[cell] = cy;
            CamZ[cell] = cz;
            int p = k * 3;
            bool continuing = PrevValid[k] && PrevId[k] == CapId[k];
            double ax = x + cameraPosition.x, ay = y + cameraPosition.y, az = z + cameraPosition.z;
            if (continuing)
            {
                double dx = cx - PrevCam[p], dy = cy - PrevCam[p + 1], dz = cz - PrevCam[p + 2];
                Step[cell] = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }

            TestGrid(k, ax, PrevAbs[p], continuing);
            TestGrid(k, ay, PrevAbs[p + 1], continuing);
            TestGrid(k, az, PrevAbs[p + 2], continuing);
            PrevValid[k] = true;
            PrevId[k] = CapId[k];
            PrevCam[p] = cx;
            PrevCam[p + 1] = cy;
            PrevCam[p + 2] = cz;
            PrevAbs[p] = ax;
            PrevAbs[p + 1] = ay;
            PrevAbs[p + 2] = az;
        }

        // The quantisation test, per world axis, on the absolute double position A (camera-relative translation + the float camera
        // position, which lies on the float grid): is A within 5 % of an ulp of the float grid (chance 10 %), and is the step since the
        // previous frame (when at least half an ulp) an integer number of ulps within 5 % (chance 10 %). A pose that was written as a
        // float world position upstream lands on that grid.
        private static void TestGrid(int k, double now, double previous, bool havePrevious)
        {
            double ulp = Ulp(now);
            if (ulp <= 0) return;
            AbsN[k]++;
            if (NearInteger(now / ulp)) AbsOn[k]++;
            if (!havePrevious) return;
            double delta = now - previous;
            if (Math.Abs(delta) < 0.5 * ulp) return;
            StepN[k]++;
            if (NearInteger(delta / ulp)) StepOn[k]++;
        }

        internal static double Ulp(double value)
        {
            int exponent = (BitConverter.SingleToInt32Bits((float)Math.Abs(value)) >> 23) & 0xFF;
            if (exponent < 24 || exponent == 255) return 0;
            return BitConverter.Int32BitsToSingle((exponent - 23) << 23);
        }

        private static bool NearInteger(double ratio) => Math.Abs(ratio - Math.Round(ratio)) <= GridTolerance;

        private static void RecordRootAnim(ref Row row)
        {
            row.rootAnimMove = float.NaN;
            row.rootAnimTurn = float.NaN;
            Transform root = _handsContainerRoot;
            if (root == null)
            {
                _wraPrevValid = false;
                return;
            }

            root.GetLocalPositionAndRotation(out Vector3 position, out Quaternion rotation);
            if (_wraPrevValid)
            {
                row.rootAnimMove = (position - _wraPrevPosition).magnitude;
                row.rootAnimTurn = Quaternion.Angle(rotation, _wraPrevRotation);
            }

            _wraPrevValid = true;
            _wraPrevPosition = position;
            _wraPrevRotation = rotation;
        }

        // The inputs of PlayerBones.ShiftWeaponRoot as Player.VisualPass computes them (animator curves, read here after the animator
        // update, so they are the values of the frame being rendered), and which branch of it they select.
        private static void ReadShiftState(ref Row row)
        {
            Player player = MainPlayer();
            if (player == null || !player.FirstPersonPointOfView)
            {
                row.branch = BranchNone;
                _shiftUnavailable++;
                return;
            }

            float firstPerson = player.GetCurveValue(PlayerAnimator.FIRST_PERSON_CURVE_WEIGHT);
            float positionCache = player.GetCurveValue(PlayerAnimator.POSITION_CACHE_FOR_WEAPON_PROCEDURAL) * firstPerson;
            float leftStance = player.GetCurveValue(PlayerAnimator.LEFT_STANCE_CURVE);
            MovementContext movement = player.MovementContext;
            bool inSprint = movement != null && movement.CurrentState != null && movement.CurrentState.Name == EPlayerState.Sprint;
            float authority = movement != null && movement.IsInMountedState ? 0f : player.GetCurveValue(PlayerAnimator.WEAPON_ROOT_3RD) * firstPerson;
            int branch;
            if (leftStance >= 1f && !inSprint) branch = BranchLeftStance;
            else if (positionCache > 0f) branch = BranchPositionCache;
            else branch = Math.Max(leftStance, authority) > 0f ? BranchBlend : BranchIdentity;
            row.branch = (byte)branch;
            row.posCache = positionCache;
            row.leftStance = leftStance;
            BranchFrames[branch]++;
            if (positionCache < _minPositionCache) _minPositionCache = positionCache;
            if (positionCache > _maxPositionCache) _maxPositionCache = positionCache;
            if (leftStance > _maxLeftStance) _maxLeftStance = leftStance;
        }

        // ------------------------------------------------------------ harvest (cause A)

        // The frame is about to be reused (ready is already 0): read the swap counts native wrote while it was the frame of its render.
        internal static void Harvest(Frame* frame, int w)
        {
            if (_diagFailed || !PubValid[w]) return;
            PubValid[w] = false;
            try { HarvestFrame(frame, w); }
            catch (Exception error) { Latch("harvest", error); }
        }

        private static void HarvestFrame(Frame* frame, int w)
        {
            int index = PubRow[w];
            if (_head - index > RingCapacity) return;
            ref Row row = ref Ring[index & RingMask];
            int count = frame->count;
            int flags = frame->flags;
            if (row.frameId != frame->frameId || row.count != count) return;
            Thread.MemoryBarrier();
            int visG = 0, zeroG = 0, visF = 0, zeroF = 0, drawsG = 0, drawsF = 0;
            int visibleOffset = w * MaxEntries;
            for (int j = 0; j < count; j++)
            {
                int id = frame->ids[j];
                int g = frame->swapsG[j];
                int f = frame->swapsF[j];
                drawsG += g;
                drawsF += f;
                int e = IndexIn(EntryId, _entryCount, id);
                if (e < 0)
                {
                    _orphanEntries++;
                    continue;
                }

                ref EntryStats entry = ref Stats[e];
                entry.published++;
                entry.drawsG += g;
                entry.drawsF += f;
                if (!PubVisible[visibleOffset + j])
                {
                    if (g + f > 0)
                    {
                        entry.drawnInvisible++;
                        _drawnInvisible++;
                    }

                    continue;
                }

                entry.visible++;
                byte expect = EntryExpect[e];
                bool missed = false;
                if ((expect & ExpectG) != 0 && (flags & FlagGBuffer) != 0)
                {
                    visG++;
                    if (g == 0)
                    {
                        zeroG++;
                        entry.missG++;
                        missed = true;
                    }
                }

                if ((expect & ExpectF) != 0 && (flags & FlagForward) != 0)
                {
                    visF++;
                    if (f == 0)
                    {
                        zeroF++;
                        entry.missF++;
                        missed = true;
                    }
                }

                if (!missed) continue;
                entry.lastMissFrame = row.frameId;
                if (id == _traceId0) row.eyepieceMissed = true;
                if (id == _traceId1) row.receiverMissed = true;
            }

            row.visG = visG;
            row.zeroG = zeroG;
            row.visF = visF;
            row.zeroF = zeroF;
            row.drawsG = drawsG;
            row.drawsF = drawsF;
            row.harvested = true;
            _framesHarvested++;
            _entryFramesVisG += visG;
            _entryFramesMissG += zeroG;
            _entryFramesVisF += visF;
            _entryFramesMissF += zeroF;
            if (visG + visF > 0) _framesWithVisible++;
            if (zeroG + zeroF > 0) _framesWithMiss++;
            if (visG + visF > 0 && zeroG == visG && zeroF == visF) _framesAllMissed++;
        }

        // ------------------------------------------------------------ table hooks

        internal static void BeforeRebuild()
        {
            _oldCount = _entryCount;
            Array.Copy(EntryId, OldIds, _oldCount);
            Array.Copy(EntryExpect, OldExpect, _oldCount);
            Array.Copy(EntryTag, OldTag, _oldCount);
            Array.Copy(Stats, OldStats, _oldCount);
        }

        // The entry's expected pass and tags; known ids keep what they had (materials and paths of a live renderer do not change).
        internal static void Classify(Renderer renderer, int id, out byte expect, out byte tag)
        {
            int known = IndexIn(OldIds, _oldCount, id);
            if (known >= 0)
            {
                expect = OldExpect[known];
                tag = OldTag[known];
                return;
            }

            expect = ExpectOf(renderer);
            tag = TagOf(renderer);
        }

        private static byte ExpectOf(Renderer renderer)
        {
            var lightMode = new UnityEngine.Rendering.ShaderTagId("LightMode");
            renderer.GetSharedMaterials(Materials);
            byte expect = 0;
            for (int m = 0; m < Materials.Count; m++)
            {
                Material material = Materials[m];
                Shader shader = material == null ? null : material.shader;
                if (shader == null) continue;
                bool deferred = false, forward = false;
                int passes = Math.Min(material.passCount, shader.passCount);
                for (int pass = 0; pass < passes; pass++)
                {
                    string mode = shader.FindPassTagValue(pass, lightMode).name;
                    if (string.Equals(mode, "Deferred", StringComparison.OrdinalIgnoreCase)) deferred = true;
                    else if (string.Equals(mode, "ForwardBase", StringComparison.OrdinalIgnoreCase)) forward = true;
                }

                if (deferred) expect |= ExpectG;
                else if (forward) expect |= ExpectF;
            }

            Materials.Clear();
            return expect;
        }

        private static byte TagOf(Renderer renderer)
        {
            string path = PathOf(renderer.transform);
            byte tag = 0;
            if (path.IndexOf("scope", StringComparison.OrdinalIgnoreCase) >= 0) tag |= TagScope;
            if (path.IndexOf("reciever", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("receiver", StringComparison.OrdinalIgnoreCase) >= 0) tag |= TagReceiver;
            if (path.IndexOf("lod0", StringComparison.OrdinalIgnoreCase) >= 0) tag |= TagLod0;
            return tag;
        }

        // Carries the per-entry stats over to the new table order and resolves the traced entries. A selection is kept until its
        // renderer leaves the table (a weapon change), so the step series is not cut by rebuilds.
        internal static void AfterRebuild(Transform eye)
        {
            Array.Clear(Stats, 0, Stats.Length);
            for (int i = 0; i < _entryCount; i++)
            {
                int old = IndexIn(OldIds, _oldCount, EntryId[i]);
                if (old >= 0) Stats[i] = OldStats[old];
            }

            trace0 = IndexIn(EntryId, _entryCount, _traceId0);
            if (trace0 < 0)
            {
                trace0 = ChooseEyepiece(eye);
                _traceId0 = trace0 < 0 ? 0 : EntryId[trace0];
            }

            trace1 = IndexIn(EntryId, _entryCount, _traceId1);
            if (trace1 < 0)
            {
                trace1 = ChooseReceiver();
                _traceId1 = trace1 < 0 ? 0 : EntryId[trace1];
            }
        }

        // The weapon entry nearest to the eye among those whose path contains "scope" (all weapon entries when none does).
        private static int ChooseEyepiece(Transform eye)
        {
            int best = -1;
            float bestDistance = float.MaxValue;
            bool bestScope = false;
            Vector3 eyePosition = eye.position;
            for (int i = 0; i < _entryCount; i++)
            {
                if (EntryGroup[i] != GroupWeapon || EntrySource[i] == null) continue;
                bool scope = (EntryTag[i] & TagScope) != 0;
                if (best >= 0 && bestScope && !scope) continue;
                float distance = (EntrySource[i].position - eyePosition).sqrMagnitude;
                if (best >= 0 && scope == bestScope && distance >= bestDistance) continue;
                best = i;
                bestDistance = distance;
                bestScope = scope;
            }

            TraceNote[0] = best < 0
                ? "none (no weapon entry)"
                : (bestScope ? "nearest scope-tagged weapon entry to the eye" : "nearest weapon entry to the eye (none has \"scope\" in its path)") + ", "
                    + (Math.Sqrt(bestDistance) * 1000).ToString("F0", Inv) + " mm from the eye when selected";
            return best;
        }

        // The weapon entry whose path contains "reciever"/"receiver" and "lod0"; failing that, the first with only the receiver name.
        private static int ChooseReceiver()
        {
            int best = -1;
            for (int i = 0; i < _entryCount; i++)
            {
                if (EntryGroup[i] != GroupWeapon || (EntryTag[i] & TagReceiver) == 0) continue;
                if ((EntryTag[i] & TagLod0) != 0)
                {
                    best = i;
                    TraceNote[1] = "first weapon entry with \"reciever\"/\"receiver\" and \"lod0\" in its path";
                    return best;
                }

                if (best < 0) best = i;
            }

            TraceNote[1] = best < 0 ? "none (no weapon entry has \"reciever\"/\"receiver\" in its path)" : "first weapon entry with \"reciever\"/\"receiver\" in its path (none has \"lod0\")";
            return best;
        }

        // Binary search in an ascending id array; -1 when absent.
        internal static int IndexIn(int[] ids, int count, int id)
        {
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int middle = (low + high) >> 1;
                int value = ids[middle];
                if (value == id) return middle;
                if (value < id) low = middle + 1;
                else high = middle - 1;
            }

            return -1;
        }

        // ------------------------------------------------------------ report

        internal static string Micro(double metres) => double.IsNaN(metres) ? "-" : (metres * 1e6).ToString("F1", Inv);

        private static string Milli(double metres) => double.IsNaN(metres) ? "-" : (metres * 1e3).ToString("F3", Inv);

        internal static string Percent(long part, long whole) => whole == 0 ? "n/a" : (100.0 * part / whole).ToString("F1", Inv) + " %";

        private static bool IsJump(double value, double median) => value > JumpLimit && median < JumpMedianLimit;

        internal static void Write(StringBuilder sb, Shared* s)
        {
            sb.AppendLine();
            sb.AppendLine("== v4 diagnostics ==");
            sb.AppendLine("Causes: A = FPS draws of table renderers missed in some frames (they stay vanilla); B = jitter already in the CPU pose chained here (upstream world-space writes quantise the local TRS); C = a secondary pass (depth / depth-normals / shadows / motion vectors) drawn unswapped and visible.");
            if (_diagFailed) sb.Append("DIAGNOSTICS DISABLED after a failure: ").AppendLine(_diagFailure);
            WriteNative(sb, s);
            WriteOptic(sb);
            WriteCoverage(sb);
            WriteShiftState(sb);
            WritePose(sb);
        }

        private static void WriteNative(StringBuilder sb, Shared* s)
        {
            long noMatch = Interlocked.Read(ref s->skippedNoFrameMatch);
            long other = Interlocked.Read(ref s->skippedOtherCaller);
            sb.AppendLine();
            sb.AppendLine("-- native split counters (since the last report)");
            sb.Append("  skippedNoFrameMatch ").Append(noMatch).Append(" = noMatchOptic ").Append(Interlocked.Read(ref s->noMatchOptic)).Append(" + noMatchOther ").Append(Interlocked.Read(ref s->noMatchOther))
                .Append(" (A: noMatchOther is what could still be an FPS draw left vanilla; noMatchIdMissing ").Append(Interlocked.Read(ref s->noMatchIdMissing)).AppendLine(" of it is a matched FPS view whose frame lacks the id)");
            sb.Append("  skippedOtherCaller ").Append(other).Append(" = shadow casters ").Append(Interlocked.Read(ref s->skippedShadow)).Append(" + depth pass ").Append(Interlocked.Read(ref s->skippedDepth))
                .Append(" + motion vectors ").Append(Interlocked.Read(ref s->skippedMotionVectors)).Append(" + other jobs (replacement pass / scriptable loop) ").Append(Interlocked.Read(ref s->skippedOtherJob))
                .Append(" + unclassified ").Append(Interlocked.Read(ref s->skippedUnclassified)).Append(" (stack buffer full in ").Append(Interlocked.Read(ref s->unclassifiedTruncated)).Append("; last unclassified RenderBatch return RVA 0x")
                .Append(((uint)s->lastUnclassifiedRva).ToString("X", Inv)).AppendLine(")");
            sb.AppendLine("  C: the depth pass and motion-vector counts are draws of table renderers by passes this hook does not swap (what feeds depth-normals / AO / TAA); shadow casters are drawn vanilla by design and need no swap here.");
        }

        private static void WriteOptic(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("-- optic camera");
            sb.Append("identified as CameraManager.Instance.OpticCameraManager.Camera (OpticCameraManager.Init instantiates the \"BaseOpticCamera\" resource, tag OpticCamera, inactive until an optic sight is enabled): ");
            OpticCameraManager manager = CameraManager.Exist ? CameraManager.Instance.OpticCameraManager : null;
            Camera optic = manager == null ? null : manager.Camera;
            if (optic == null) sb.AppendLine("none now");
            else
            {
                sb.Append('"').Append(optic.name).Append("\" id=").Append(optic.GetInstanceID().ToString(Inv)).Append(", activeInHierarchy=").Append(optic.gameObject.activeInHierarchy ? "yes" : "no")
                    .Append(", enabled=").Append(optic.enabled ? "yes" : "no").AppendLine();
            }

            sb.Append("optic renders seen (Camera.onPreRender): ").Append(_opticRenders).Append(", before the FPS publish of the same Unity frame ").Append(_opticBefore)
                .Append(", after it ").Append(_opticAfter).AppendLine(" (after = its view reaches the hook only through a later frame)");
            sb.Append("FPS frames published ").Append(_publishes).Append(", with opticViewValid = 1: ").Append(_opticPublishes).Append("; largest element change of the optic view between two renders ")
                .Append(_maxOpticStep.ToString("F6", Inv)).AppendLine(" (a static optic view also matches the previous frame's copy)");
        }

        private static void WriteCoverage(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("-- A: swapped draws per entry, harvested two FPS renders after each publish");
            sb.AppendLine("expected pass per entry from its sharedMaterials: a G-buffer draw when a material has a pass tagged LightMode Deferred, a forward draw when it has ForwardBase and no Deferred pass. An entry counts as visible when Renderer.isVisible was true at publish (any camera, read after the FPS cull). A frame whose flags lack the pass's bit is not counted for it.");
            sb.Append("frames harvested ").Append(_framesHarvested).Append(" (with a visible expected entry ").Append(_framesWithVisible).Append("; with at least one missed draw ").Append(_framesWithMiss).Append(" = ")
                .Append(Percent(_framesWithMiss, _framesWithVisible)).Append("; every expected visible draw missed ").Append(_framesAllMissed).AppendLine(")");
            sb.Append("visible entries expecting a G-buffer draw: ").Append(_entryFramesVisG).Append(", with zero swapped G-buffer draws ").Append(_entryFramesMissG).Append(" (").Append(Percent(_entryFramesMissG, _entryFramesVisG))
                .Append("); expecting a forward draw: ").Append(_entryFramesVisF).Append(", with zero ").Append(_entryFramesMissF).Append(" (").Append(Percent(_entryFramesMissF, _entryFramesVisF)).AppendLine(")");
            sb.Append("swapped draws of entries not visible at publish: ").Append(_drawnInvisible).Append(" entry-frames (the visible bit is only a hint when this is not 0); entries no longer in the table when harvested: ").Append(_orphanEntries).AppendLine();

            int n = Math.Min(_head, RingCapacity);
            int first = _head - n;
            int rowsHarvested = 0, rowsMissed = 0;
            for (int r = first; r < _head; r++)
            {
                ref Row row = ref Ring[r & RingMask];
                if (!row.harvested) continue;
                rowsHarvested++;
                if (row.zeroG + row.zeroF > 0) rowsMissed++;
            }

            sb.Append("ring (last ").Append(n).Append(" FPS renders): harvested ").Append(rowsHarvested).Append(", with a missed draw ").Append(rowsMissed).AppendLine();
            int listed = 0;
            for (int r = _head - 1; r >= first && listed < MissRowsShown; r--)
            {
                ref Row row = ref Ring[r & RingMask];
                if (!row.harvested || row.zeroG + row.zeroF == 0) continue;
                if (listed == 0) sb.AppendLine("  latest frames with a missed draw (newest first): frame, entries published / visible, G zero/visible, F zero/visible, swapped draws G/F, eyepiece missed, receiver missed");
                sb.Append("  ").Append(row.frameId).Append(": ").Append(row.count).Append('/').Append(row.visible).Append(", G ").Append(row.zeroG).Append('/').Append(row.visG).Append(", F ").Append(row.zeroF).Append('/').Append(row.visF)
                    .Append(", draws ").Append(row.drawsG).Append('/').Append(row.drawsF).Append(row.eyepieceMissed ? ", eyepiece" : string.Empty).Append(row.receiverMissed ? ", receiver" : string.Empty).AppendLine();
                listed++;
            }

            int lines = 0, clean = 0;
            for (int i = 0; i < _entryCount; i++)
            {
                EntryStats entry = Stats[i];
                if (entry.published == 0) continue;
                bool traced = i == trace0 || i == trace1;
                if (entry.missG + entry.missF + entry.drawnInvisible == 0 && !traced)
                {
                    clean++;
                    continue;
                }

                if (lines == 0) sb.AppendLine("  entries with a missed draw, a draw while not visible, or traced (window since the last report): id path [group, expect] frames published / visible, draws G/F, missed G / F, drawn while not visible, last missed frame");
                if (lines++ >= EntryLinesShown) continue;
                Renderer renderer = EntryRenderer[i];
                sb.Append("  ").Append(EntryId[i]).Append(' ').Append(renderer == null ? "(destroyed)" : PathOf(renderer.transform)).Append(" [").Append(EntryGroup[i] == GroupHands ? "hands" : "weapon").Append(", expect ")
                    .Append((EntryExpect[i] & ExpectG) != 0 ? "G" : string.Empty).Append((EntryExpect[i] & ExpectF) != 0 ? "F" : string.Empty).Append(EntryExpect[i] == 0 ? "none" : string.Empty).Append("] ")
                    .Append(entry.published).Append('/').Append(entry.visible).Append(", draws ").Append(entry.drawsG).Append('/').Append(entry.drawsF).Append(", missed ").Append(entry.missG).Append(" / ").Append(entry.missF)
                    .Append(", invisible ").Append(entry.drawnInvisible).Append(", last ").Append(entry.lastMissFrame).Append(i == trace0 ? " <- eyepiece trace" : string.Empty).Append(i == trace1 ? " <- receiver trace" : string.Empty).AppendLine();
            }

            if (lines > EntryLinesShown) sb.Append("  ... ").Append(lines - EntryLinesShown).AppendLine(" more entries");
            sb.Append("  entries published in the window with no miss and none traced: ").Append(clean).AppendLine();
        }

        private static void WriteShiftState(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("-- B: PlayerBones.ShiftWeaponRoot (EFT 0.16.9.40743, Assembly-CSharp 060035A7; called by Player.VisualPass 0600813A when the IK animator layer is enabled)");
            sb.AppendLine("every first-person branch writes PlayerBones.Weapon_Root_Anim in WORLD space: left stance (curve >= 1, not sprinting) .position = ... and .localPosition = ...; otherwise SetPositionAndRotation(Lerp(own world pose, Weapon_Root_Third pose + Offset, f)) with f = positionCacheValue when > 0, else max(left stance, third-person authority) (the authority alone during an animated interaction or left-hand use). With f = 0 the written pose is the one just read; [INFERENCE] the write still converts the float world pose back to the local TRS, so the local pose is re-quantised at the world ulp.");
            sb.AppendLine("positionCacheValue = animator curve POSITION_CACHE_FOR_WEAPON_PROCEDURAL * (FIRST_PERSON_CURVE_WEIGHT in first person), read with Player.GetCurveValue at FPS onPreRender (the animator was updated before); the branch below is derived from these curves (sprint from MovementContext.CurrentState.Name, authority from WEAPON_ROOT_3RD, 0 when mounted).");
            long total = 0;
            for (int i = 0; i < BranchFrames.Length; i++) total += BranchFrames[i];
            sb.Append("frames by branch (").Append(total).Append(" first-person frames, ").Append(_shiftUnavailable).AppendLine(" without a first-person player):");
            for (int i = 1; i < BranchFrames.Length; i++) sb.Append("  ").Append(BranchFrames[i]).Append(" (").Append(Percent(BranchFrames[i], total)).Append(")  ").AppendLine(BranchNames[i]);
            if (total > 0)
            {
                sb.Append("position cache curve: min ").Append(_minPositionCache.ToString("F3", Inv)).Append(", max ").Append(_maxPositionCache.ToString("F3", Inv)).Append("; left stance curve max ").Append(_maxLeftStance.ToString("F3", Inv))
                    .AppendLine(". The world write of Weapon_Root_Anim is active in every branch above; whether it reaches the weapon pose is what the traces below decide.");
            }
        }

        private static void WritePose(StringBuilder sb)
        {
            int n = Math.Min(_head, RingCapacity);
            int first = _head - n;
            sb.AppendLine();
            sb.AppendLine("-- B: pose trace of the published camera-relative translation (double chain), per FPS frame");
            sb.Append("traced eyepiece: ").AppendLine(DescribeTrace(0, trace0));
            sb.Append("traced receiver: ").AppendLine(DescribeTrace(1, trace1));
            WriteRootAnimIdentity(sb);
            sb.AppendLine("channels: eyepiece / receiver = the entries' published translation; ribcage = PlayerBones.Ribcage.Original and Weapon_Root_Anim = PlayerBones.Weapon_Root_Anim, both rebuilt in double from the hands-tree chain like the hands entries. step = |change of the camera-space translation since the previous published frame| (view rotation of that frame applied). stall < 1 um; jump > 20 um while the median step < 10 um.");
            if (_head == 0)
            {
                sb.AppendLine("no frame recorded yet.");
                return;
            }

            var medians = new double[Channels];
            for (int k = 0; k < Channels; k++)
            {
                int count = 0;
                for (int r = first; r < _head; r++)
                {
                    double value = Step[(r & RingMask) * Channels + k];
                    if (!double.IsNaN(value)) SortBuffer[count++] = value;
                }

                Summary summary = Summarise(count);
                medians[k] = summary.median;
                sb.Append("  ").Append(ChannelNames[k].PadRight(17)).Append(" n=").Append(summary.n).Append(" median ").Append(Micro(summary.median)).Append(" um, p95 ").Append(Micro(summary.p95)).Append(" um, max ").Append(Micro(summary.max))
                    .Append(" um, stalls ").Append(summary.stalls).Append(" (").Append(Percent(summary.stalls, summary.n)).Append("), jumps ").Append(summary.jumps).Append(" (").Append(Percent(summary.jumps, summary.n)).AppendLine(")");
            }

            int rootCount = 0;
            for (int r = first; r < _head; r++)
            {
                float value = Ring[r & RingMask].rootAnimMove;
                if (!float.IsNaN(value)) SortBuffer[rootCount++] = value;
            }

            Summary root = Summarise(rootCount);
            sb.Append("  ").Append("HC.WeaponRootAnim".PadRight(17)).Append(" n=").Append(root.n).Append(" local position change: median ").Append(Micro(root.median)).Append(" um, p95 ").Append(Micro(root.p95)).Append(" um, max ").Append(Micro(root.max))
                .Append(" um, stalls ").Append(root.stalls).Append(" (").Append(Percent(root.stalls, root.n)).Append("), jumps ").Append(root.jumps).Append(" (").Append(Percent(root.jumps, root.n)).AppendLine(")");
            double medianRoot = root.median;

            sb.AppendLine("quantisation test, since the last report: world-axis components of the absolute position A = camera-relative translation + float camera position;");
            sb.AppendLine("  'on grid' = A within 5 % of an integer number of ulp(A) (chance 10 %); 'steps' = frame-to-frame change of A, counted when at least half an ulp, within 5 % of an integer number of ulps (chance 10 %). A pose written as a float world position upstream is on the grid.");
            for (int k = 0; k < Channels; k++)
            {
                sb.Append("  ").Append(ChannelNames[k].PadRight(17)).Append(" on grid ").Append(Percent(AbsOn[k], AbsN[k])).Append(" of ").Append(AbsN[k]).Append(" components; steps on grid ").Append(Percent(StepOn[k], StepN[k])).Append(" of ").Append(StepN[k]).AppendLine();
            }

            WriteCorrelation(sb, ChannelEyepiece, first, medians, medianRoot);
            WriteCorrelation(sb, ChannelReceiver, first, medians, medianRoot);

            sb.AppendLine();
            sb.Append("rows (last ").Append(Math.Min(n, RowsShown)).AppendLine(", oldest first). cam = camera-space translation mm (x right, y up, z forward); step um, '*' marks a jump;");
            sb.AppendLine("HC = HandsContainer.WeaponRootAnim local pose change (um, mdeg); pc / ls = position cache / left stance curve, br = ShiftWeaponRoot branch (1 left stance, 2 cache, 3 identity, 4 blend); link = |container - ribcage| mm;");
            sb.AppendLine("zG zF = visible expected draws with none, over visible expected (harvested two frames later); flags: S<n> nothing published (reason: 0 no player, 1 not first person, 2 camera > 1 m from the eye, 3 table unavailable, 4 no visible entry), M missed draw, E eyepiece missed, R receiver missed, O optic view published, L ribcage link holds");
            sb.AppendLine("   frame   dt  n vis   zG   zF | eyepiece cam x y z, step | receiver cam x y z, step | ribcage step | rootAnim step | HC move turn | pc ls br | link | flags");
            int shown = Math.Min(n, RowsShown);
            for (int r = _head - shown; r < _head; r++)
            {
                ref Row row = ref Ring[r & RingMask];
                int cell = (r & RingMask) * Channels;
                sb.Append(row.frameId.ToString(Inv).PadLeft(8)).Append(row.dtMs.ToString("F1", Inv).PadLeft(5)).Append(row.count.ToString(Inv).PadLeft(4)).Append(row.visible.ToString(Inv).PadLeft(4));
                if (row.harvested) sb.Append((row.zeroG + "/" + row.visG).PadLeft(6)).Append((row.zeroF + "/" + row.visF).PadLeft(6));
                else sb.Append("     -     -");
                sb.Append(" |");
                AppendEntryColumns(sb, cell + ChannelEyepiece, medians[ChannelEyepiece]);
                sb.Append(" |");
                AppendEntryColumns(sb, cell + ChannelReceiver, medians[ChannelReceiver]);
                sb.Append(" |");
                AppendStep(sb, Step[cell + ChannelRibcage], medians[ChannelRibcage]);
                sb.Append(" |");
                AppendStep(sb, Step[cell + ChannelRootAnim], medians[ChannelRootAnim]);
                sb.Append(" |");
                AppendStep(sb, row.rootAnimMove, medianRoot);
                sb.Append((float.IsNaN(row.rootAnimTurn) ? "-" : (row.rootAnimTurn * 1000f).ToString("F1", Inv)).PadLeft(8));
                sb.Append(" |").Append(row.posCache.ToString("F2", Inv).PadLeft(6)).Append(row.leftStance.ToString("F2", Inv).PadLeft(6)).Append(row.branch.ToString(Inv).PadLeft(3));
                sb.Append(" |").Append((row.linkDistance * 1000f).ToString("F2", Inv).PadLeft(7)).Append(" | ");
                if (row.count == 0) sb.Append('S').Append(row.skip >= 0 ? row.skip.ToString(Inv) : "?");
                if (row.harvested && row.zeroG + row.zeroF > 0) sb.Append('M');
                if (row.eyepieceMissed) sb.Append('E');
                if (row.receiverMissed) sb.Append('R');
                if (row.opticValid) sb.Append('O');
                if (row.linkHolds) sb.Append('L');
                sb.AppendLine();
            }
        }

        private static void AppendEntryColumns(StringBuilder sb, int cell, double median)
        {
            sb.Append(Milli(CamX[cell]).PadLeft(9)).Append(Milli(CamY[cell]).PadLeft(9)).Append(Milli(CamZ[cell]).PadLeft(9));
            AppendStep(sb, Step[cell], median);
        }

        private static void AppendStep(StringBuilder sb, double value, double median)
        {
            sb.Append((Micro(value) + (IsJump(value, median) ? "*" : string.Empty)).PadLeft(8));
        }

        private static string DescribeTrace(int slot, int index)
        {
            if (index < 0) return TraceNote[slot];
            Renderer renderer = EntryRenderer[index];
            return "id " + EntryId[index].ToString(Inv) + " " + (renderer == null ? "(destroyed)" : PathOf(renderer.transform)) + " (" + TraceNote[slot] + ")";
        }

        // Statistics of SortBuffer[0..count) (sorted in place).
        private static Summary Summarise(int count)
        {
            var summary = new Summary { n = count };
            if (count == 0) return summary;
            Array.Sort(SortBuffer, 0, count);
            summary.median = SortBuffer[count / 2];
            summary.p95 = SortBuffer[Math.Min(count - 1, (int)(count * 0.95))];
            summary.max = SortBuffer[count - 1];
            for (int i = 0; i < count; i++)
            {
                double value = SortBuffer[i];
                if (value < StallLimit) summary.stalls++;
                else if (IsJump(value, summary.median)) summary.jumps++;
            }

            return summary;
        }

        // What else happened in the frames where a traced entry jumped, against all frames. Cause A shows as a missed draw, B as a
        // simultaneous jump of the upstream nodes (or of HandsContainer.WeaponRootAnim), neither as a jump with no companion.
        private static void WriteCorrelation(StringBuilder sb, int channel, int first, double[] medians, double medianRoot)
        {
            const int Events = 8;
            string[] names =
            {
                "the other traced entry jumped", "ribcage jumped", "Weapon_Root_Anim jumped", "HandsContainer.WeaponRootAnim moved by a jump-sized step",
                "a visible expected draw was missed (harvested rows only)", "this entry's own draw was missed (harvested rows only)", "ribcage link broken (|container - ribcage| > tolerance)", "optic view published"
            };
            int other = channel == ChannelEyepiece ? ChannelReceiver : ChannelEyepiece;
            var inJump = new int[Events];
            var inAll = new int[Events];
            int jumpRows = 0, allRows = 0, jumpHarvested = 0, allHarvested = 0;
            var events = new bool[Events];
            for (int r = first; r < _head; r++)
            {
                int cell = (r & RingMask) * Channels;
                ref Row row = ref Ring[r & RingMask];
                events[0] = IsJump(Step[cell + other], medians[other]);
                events[1] = IsJump(Step[cell + ChannelRibcage], medians[ChannelRibcage]);
                events[2] = IsJump(Step[cell + ChannelRootAnim], medians[ChannelRootAnim]);
                events[3] = IsJump(row.rootAnimMove, medianRoot);
                events[4] = row.harvested && row.zeroG + row.zeroF > 0;
                events[5] = channel == ChannelEyepiece ? row.eyepieceMissed : row.receiverMissed;
                events[6] = !row.linkHolds;
                events[7] = row.opticValid;
                bool jump = IsJump(Step[cell + channel], medians[channel]);
                allRows++;
                if (row.harvested) allHarvested++;
                if (jump)
                {
                    jumpRows++;
                    if (row.harvested) jumpHarvested++;
                }

                for (int e = 0; e < Events; e++)
                {
                    if (!events[e]) continue;
                    inAll[e]++;
                    if (jump) inJump[e]++;
                }
            }

            sb.AppendLine();
            sb.Append("coincidence for ").Append(ChannelNames[channel]).Append(" jumps (").Append(jumpRows).Append(" of ").Append(allRows).AppendLine(" frames): in jump frames / in all frames");
            if (jumpRows == 0)
            {
                sb.AppendLine("  no jump frames in the ring.");
                return;
            }

            for (int e = 0; e < Events; e++)
            {
                bool harvestOnly = e == 4 || e == 5;
                long jumpBase = harvestOnly ? jumpHarvested : jumpRows;
                long allBase = harvestOnly ? allHarvested : allRows;
                sb.Append("  ").Append(names[e]).Append(": ").Append(inJump[e]).Append(" of ").Append(jumpBase).Append(" (").Append(Percent(inJump[e], jumpBase)).Append(") / ").Append(inAll[e]).Append(" of ").Append(allBase).Append(" (").Append(Percent(inAll[e], allBase)).AppendLine(")");
            }
        }

        // Where PlayerBones.Weapon_Root_Anim (the transform ShiftWeaponRoot writes in world space) lives relative to the traced chains.
        private static void WriteRootAnimIdentity(StringBuilder sb)
        {
            Player player = MainPlayer();
            PlayerBones bones = player == null ? null : player.PlayerBones;
            Transform bone = bones == null ? null : bones.Weapon_Root_Anim;
            sb.Append("PlayerBones.Weapon_Root_Anim: ");
            if (bone == null)
            {
                sb.AppendLine("not available");
                return;
            }

            sb.Append(PathOf(bone)).Append("; same transform as HandsContainer.WeaponRootAnim: ").Append(bone == _handsContainerRoot ? "yes" : "no")
                .Append("; below the weapon container: ").Append(_weaponRoot != null && bone.IsChildOf(_weaponRoot) ? "yes" : "no")
                .Append("; in the hands tree (the Weapon_Root_Anim channel is recorded only then): ").AppendLine(_rootAnimNode >= 0 ? "yes" : "no");
        }
    }

    // v5 chain snap trace (docs/design.md, "v5 chain snap trace"). Test 3: the published gun-versus-eye translation snaps by about
    // one world ulp in a few per cent of the frames while its parts look smooth, so some local pose that the double chain reads was
    // derived by EFT from a float world position. This class records, per published frame, the local position and rotation of every
    // node on the chains the double arithmetic composes (eye chain, ribcage chain, the root-bone chains of the hands renderers and
    // the chains from the weapon container down to the traced eyepiece and receiver) into preallocated per-node rings, and the
    // report says which node's step snaps in the frames where the gun jumps. The per-frame work reads at most MaxNodes transforms
    // and allocates nothing; the rings and the slot table change only in the table rebuild. What is swapped is unchanged. An
    // exception latches this part (not the spike) off and is logged once.
    private static class V5
    {
        private const int RingCapacity = 512;
        private const int RingMask = RingCapacity - 1;
        private const int MaxNodes = 48;
        private const int Window = 32;                   // steps in the running median
        private const int MinHistory = 8;                // steps of history before a snap can be flagged
        private const double SnapUlpFraction = 0.5;      // of the node's world ulp
        private const double RotationLever = 1.0;        // metres: a rotation step counts as the displacement it causes at this distance
        private const double GunJumpLimit = 20e-6;       // metres, camera space
        private const double GunJumpFactor = 3.0;        // times the running median of the previous Window steps
        private const byte ChainEye = 1;
        private const byte ChainRibcage = 2;
        private const byte ChainHands = 4;
        private const byte ChainWeapon = 8;
        private const byte Placed = 128;                 // rebuild scratch bit

        private const string WriterRibcage = "no first-person per-frame writer found; FirstPersonStrategy.ApplyFovAdjustments (06003F1F) writes Ribcage.Original.rotation = HandsRotation and localScale.z only while the FOV ribcage scale changes; the FBBIK spine mapping (IKMappingSpine.MapToSolverPositions 06006CD7: spine[last].transform.position = ikPosition, if the ribcage is its last bone) runs only with solver.Quick = false, which Player.InitVisuals (06008143) never clears and OnMakingShot / ShotReactions clear in third person only; the animator writes the local TRS";
        private const string WriterEye = "WORLD-DERIVED: PWA.LerpCamera (0600B827, via FirstPersonStrategy.ApplyCameraTransformations 06003F1D) CameraTransform.localPosition = Lerp(localPosition, _vCameraTarget) + CameraPosition spring; while aiming PWA.CalculateCameraPosition (0600B825) sets _vCameraTarget = HandsContainer.WeaponRoot.parent.InverseTransformPoint(CurrentScope.Bone.position), a float world position, so the world-ulp rounding of the scope bone lands in this local position; localRotation from CameraAnimatedFP/TP, the CameraRotation spring and AddHandRecoilRotateToCamera (0600B829)";
        private const string WriterCameraContainer = "MovementContext rotation action (default CG_Class1396.method_3 0601285A; vaulting method_4, stationary method_5/6, mounting method_7): CameraContainer.transform.rotation = HandsRotation (world ROTATION write every frame, no position write)";
        private const string WriterNeckHead = "PlayerBones.RotateHead (0600359D): Neck.transform.localRotation *= ..., Head.Original.transform.localRotation *= ... (local)";
        private const string WriterShoulders = "WORLD: PlayerBones.SetShoulders (060035A5) -> TransformTools.LerpPositionAndRotation (06003835): SetPositionAndRotation(Lerp(position, Shoulders_Anim[i].position, t), Slerp(rotation, Shoulders_Anim[i].rotation, t)) every first-person frame while the IK layer is on";
        private const string WriterUpperarms = "arm IK: Player.IkProcess / IkApply (LimbIK solvers, arm bone rotations), Player.AdjustElbows (PlayerBones.BendGoals[i].position, world), Player.RestoreIKPos (_markers[0] / _elbowBends[0] .position, world, while the interaction layer weight > 0.005)";
        private const string WriterRootAnim = "WORLD: PWA.ApplyComplexRotation (0600B819): _temporaryPosition = WeaponRootAnim.position and worldPivot = WeaponRootAnim.TransformPoint(pivot) in float world space, turned by DeferredRotate / DeferredRotateWithCustomOrder / ApplyAimingAlignment, then WeaponRootAnim.SetPositionAndRotation(_temporaryPosition, _temporaryRotation * _scopeRotation) every first-person frame; PlayerBones.ShiftWeaponRoot (060035A7) Weapon_Root_Anim.SetPositionAndRotation(Lerp(own world position, ...)) (identity write while the position cache curve is 0); PlayerBones.Kinematics (060035A6) when _firstPersonRightHand < 1; AvoidObstacles (0600B81D) localPosition += TurnAway.Position and RotateAround(world pivot); ApplyPosition (0600B814) localPosition = HandsPosition + recoil (local, before the world writes)";
        private const string WriterWeapon = "PWA.ApplyTacticalReloadTransformations (0600B81C): weapon.localRotation / localPosition and weapon.RotateAround(world pivot) only while the tactical reload blend > 0; no other writer traced";
        private const string WriterWeaponRoot = "no per-frame writer traced (HandsContainer.WeaponRoot is only read: PWA.CalculateCameraPosition uses WeaponRoot.parent.InverseTransformPoint)";
        private const string WriterNoneHands = "none traced (hands root-bone chain; the arm IK and shoulder writes listed above act on the bones named there)";
        private const string WriterNoneWeapon = "none traced (weapon part below the weapon root; moved by the weapon animator and the mod prefabs, not by a Player / PWA writer read here)";
        private const string WriterNone = "none traced";

        private static readonly string[] StaticWriters =
        {
            "W1  Player.VisualPass (0600813A) -> PWA.ProcessEffectors (0600B830) -> FirstPersonStrategy.ApplyTransformations (06003F1C) -> ApplyPosition (0600B814): HandsContainer.WeaponRootAnim.localPosition = HandsPosition.Get() + hand recoil + weapon recoil (local).",
            "W2  ... -> PWA.ApplyComplexRotation (0600B819): WORLD. _temporaryPosition = WeaponRootAnim.position; worldPivot = WeaponRootAnim.TransformPoint(RotationCenter ...); DeferredRotateWithCustomOrder (0600B817) / DeferredRotate (0600B818) / ApplyAimingAlignment (0600B81A) turn _temporaryPosition about worldPivot in float world space; end: WeaponRootAnim.SetPositionAndRotation(_temporaryPosition, _temporaryRotation * _scopeRotation). Every first-person frame.",
            "W3  ... -> PWA.AvoidObstacles (0600B81D): WeaponRootAnim.localPosition += TurnAway.Position; WeaponRootAnim.RotateAround(WeaponRootAnim.TransformPoint((0, -0.2, 0)), TurnAway.Rotation) (world pivot), only while TurnAway.IsDirty.",
            "W4  ... -> PWA.ApplyTacticalReloadTransformations (0600B81C): HandsContainer.Weapon.localRotation / .localPosition, weapon.RotateAround(WeaponRootAnim.TransformPoint(...), weapon.parent.up, angle); only while the tactical reload blend > 0.",
            "W5  PWA.ProcessEffectors -> FirstPersonStrategy.ApplyCameraTransformations (06003F1D) (also PWA.LateTransformations 0600B831 in left stance): UpdateCurrentScopeBoneTarget (0600B840) _currentTargetScopeBonePos = Lerp(_lastScopePos, CurrentScope.Bone.position, w); CalculateCameraPosition (0600B825) while aiming _vCameraTarget = HandsContainer.WeaponRoot.parent.InverseTransformPoint(CurrentScope.Bone.position) (float world position -> local); LerpCamera (0600B827): HandsContainer.CameraTransform.localPosition = Lerp(localPosition, _vCameraTarget) + CameraPosition spring, localRotation / localEulerAngles from the animated camera, springs and recoil (AddHandRecoilRotateToCamera 0600B829).",
            "W6  Player.VisualPass, IK layer on: PlayerBones.ShiftWeaponRoot (060035A7): WORLD. Weapon_Root_Anim.SetPositionAndRotation(Lerp(Weapon_Root_Anim.position, Weapon_Root_Third.position + Weapon_Root_Third.rotation * Offset, f), Quaternion.Lerp(Weapon_Root_Anim.rotation, Weapon_Root_Third.rotation * DeltaRotation, f)); left stance: .position = targetLSPosition, .localPosition, .rotation, .localEulerAngles.",
            "W7  Player.VisualPass, _firstPersonRightHand < 1: PlayerBones.Kinematics (060035A6): WORLD. Weapon_Root_Anim.SetPositionAndRotation(Lerp(RightPalm.position, target.position, w), Lerp(RightPalm.rotation, target.rotation, w)); .rotation *= ...; .position += ....",
            "W8  Player.MouseLook (06008152) -> MovementContext.RotationAction, default CG_Class1396.method_3 (0601285A): ControllerGameObject.transform.SetPositionAndRotation(PlayerBones.Ribcage.Original.position, HandsRotation); CameraContainer.transform.rotation = HandsRotation. Vaulting method_4 (0601285B), stationary method_5 / method_6 (0601285C / 0601285D) and mounting method_7 (0601285E) write the container (rotation, position += ..., SetPositionAndRotation(Lerp(ribcage, mount))) and CameraContainer.rotation.",
            "W9  Player.VisualPass, first person: PlayerBones.SetShoulders (060035A5) -> TransformTools.LerpPositionAndRotation (06003835): Shoulders[i].SetPositionAndRotation(Vector3.Lerp(position, Shoulders_Anim[i].position, t), Quaternion.Slerp(rotation, Shoulders_Anim[i].rotation, t)) (world), skipped when t <= 0.",
            "W10 Player.VisualPass: HeightInterpolation: PlayerBones.AnimatedTransform.localPosition = (x, Clamp(SmoothDamp(localPosition.y - (Transform.position.y - _prevHeight), ...), -0.2, 0.2), z) (local, y only). PlayerBones.RotateHead (0600359D): Neck.transform.localRotation *= ..., Head.Original.transform.localRotation *= ... (local).",
            "W11 Player.FBBIKUpdate (06008157) -> _fbbik.solver.Update() (IKSolverFullBody.OnUpdate -> WritePose 06006D34): with solver.Quick = true only limbMappings[2..] (legs) are written; the spine mapping (IKMappingSpine.WritePose 06006CD4 -> MapToSolverPositions 06006CD7: spine[0] / spine[last] .transform.position = ikPosition via SetToIKPosition 06011CF9, .rotation via RotateToPlane 06011CFD) needs Quick = false. Player.InitVisuals (06008143) sets Quick = true; OnMakingShot (06008140) / ShotReactions (06008142) clear it in third person only.",
            "W12 Player.VisualPass: IkProcess (LimbIK SetIKPosition / SetIKRotation from _markers / _ikTargets, positions read as .position), AdjustElbows: PlayerBones.BendGoals[i].position = Lerp(_elbowBends[i].position + shift, BendGoals[i].position, w) (world); IkApply: _limbs[i].solver.Update() (arm bone rotations), TwistRelax.Relax, HandPoser.ManualUpdate; RestoreIKPos: _propBone / _markers[0] / _elbowBends[0] .position / .rotation (world) while _rawWeight > 0.005.",
            "W13 FirstPersonStrategy.ApplyFovAdjustments (06003F1F): WORLD, only while |RibcageScaleCurrent - Ribcage.Original.localScale.z| > epsilon: stores FovSpecialTransforms[i].position / .rotation, Ribcage.Original.rotation = HandsRotation, restores the stored world positions / rotations, then localScale.z (Ribcage, HandsHierarchy.Self, Weapon_Root_Third).",
            "W14 FirstPersonCameraState.ManualLateUpdate (0600DD20) reads Player.CameraPosition (rotation, position) and writes only the free FPS camera object (CalculateSafePosition); it does not write the chain.",
            "[INFERENCE] The two world-derived writers that matter for the gun-versus-eye difference are W5 (Cam's local position is the float world position of the scope bone expressed in container space) and W2 / W6 (WeaponRootAnim's local pose is rewritten from float world values): a rounding of one world ulp enters one side of the difference (eye) while the double chain of the gun reads the other (see the per-node lines below for what the runtime says)."
        };

        private struct Series
        {
            public int steps, snaps, gunTested, gunSnaps, otherTested, otherSnaps;
            public double median, p95, max, maxDeviation, threshold;
        }

        private struct NodeResult
        {
            public Series position, rotation;
            public double ulp;
        }

        private static double[] _localPosition;           // [(slot * RingCapacity + cell) * 3], metres; x = NaN: not recorded in that frame
        private static float[] _localRotation;            // [(slot * RingCapacity + cell) * 4]: x, y, z, w
        private static readonly Transform[] SlotTransform = new Transform[MaxNodes];
        private static readonly bool[] SlotActive = new bool[MaxNodes];
        private static readonly byte[] SlotChain = new byte[MaxNodes];
        private static readonly string[] SlotPath = new string[MaxNodes];
        private static readonly string[] SlotWriter = new string[MaxNodes];
        private static readonly float[] SlotWorld = new float[MaxNodes];     // largest |world position component| of the node, latest frame
        private static readonly double[] EyepieceStep = new double[RingCapacity];
        private static readonly double[] ReceiverStep = new double[RingCapacity];
        private static readonly bool[] GunJump = new bool[RingCapacity];
        private static readonly double[] WindowBuffer = new double[Window];
        private static readonly double[] PositionHistory = new double[Window];
        private static readonly double[] RotationHistory = new double[Window];
        private static readonly double[] PositionSteps = new double[RingCapacity];
        private static readonly double[] RotationSteps = new double[RingCapacity];
        private static byte[] _nodeChain = new byte[256];
        private static int _head;                         // frames recorded since attach
        private static int _dropped;                      // wanted nodes beyond MaxNodes at the last rebuild
        private static bool _failed;
        private static string _failure;

        internal static void Reset()
        {
            _head = 0;
            _dropped = 0;
            for (int s = 0; s < MaxNodes; s++) Release(s);
        }

        private static void Release(int slot)
        {
            SlotActive[slot] = false;
            SlotTransform[slot] = null;
            SlotPath[slot] = null;
            SlotWriter[slot] = null;
        }

        private static void Latch(string where, Exception error)
        {
            if (_failed) return;
            _failed = true;
            _failure = where + ": " + error.Message;
            Plugin.Log?.LogWarning("Camera-relative viewmodel: v5 chain snap trace " + where + " failed, trace off until restart (logged once): " + error);
        }

        // ------------------------------------------------------------ per frame

        // Start of a publish: the frame's cells hold NaN until Capture fills them (a frame that publishes nothing leaves a gap).
        internal static void BeginFrame()
        {
            if (_failed || _localPosition == null) return;
            int cell = _head & RingMask;
            for (int s = 0; s < MaxNodes; s++)
            {
                if (SlotActive[s]) _localPosition[(s * RingCapacity + cell) * 3] = double.NaN;
            }
        }

        // After UpdateNodes succeeded: the local pose of every tracked node (the values the double chain just composed) and the
        // magnitude of its float world position (the ulp the world write quantises at).
        internal static void Capture()
        {
            if (_failed || _localPosition == null) return;
            try
            {
                int cell = _head & RingMask;
                for (int s = 0; s < MaxNodes; s++)
                {
                    if (!SlotActive[s]) continue;
                    Transform transform = SlotTransform[s];
                    if (transform == null) continue;
                    transform.GetLocalPositionAndRotation(out Vector3 local, out Quaternion rotation);
                    Vector3 world = transform.position;
                    int p = (s * RingCapacity + cell) * 3;
                    _localPosition[p] = local.x;
                    _localPosition[p + 1] = local.y;
                    _localPosition[p + 2] = local.z;
                    int r = (s * RingCapacity + cell) * 4;
                    _localRotation[r] = rotation.x;
                    _localRotation[r + 1] = rotation.y;
                    _localRotation[r + 2] = rotation.z;
                    _localRotation[r + 3] = rotation.w;
                    SlotWorld[s] = Math.Max(Math.Abs(world.x), Math.Max(Math.Abs(world.y), Math.Abs(world.z)));
                }
            }
            catch (Exception error) { Latch("capture", error); }
        }

        // End of a publish, after V4 recorded its row: the camera-space steps of the traced eyepiece and receiver, and whether this
        // frame is a gun jump (step > GunJumpFactor x the median of the previous Window steps and > GunJumpLimit; either entry).
        internal static void EndFrame(double eyepiece, double receiver)
        {
            if (_failed) return;
            int cell = _head & RingMask;
            EyepieceStep[cell] = eyepiece;
            ReceiverStep[cell] = receiver;
            GunJump[cell] = IsGunJump(EyepieceStep, eyepiece) || IsGunJump(ReceiverStep, receiver);
            _head++;
        }

        private static bool IsGunJump(double[] series, double value)
        {
            if (double.IsNaN(value) || value <= GunJumpLimit) return false;
            int n = 0;
            for (int k = _head - 1; k >= 0 && k >= _head - Window; k--)
            {
                double previous = series[k & RingMask];
                if (!double.IsNaN(previous)) WindowBuffer[n++] = previous;
            }

            return n >= MinHistory && value > GunJumpFactor * MedianOf(WindowBuffer, n);
        }

        // Median of the first n values of values (sorted in place).
        private static double MedianOf(double[] values, int n)
        {
            Array.Sort(values, 0, n);
            return values[n / 2];
        }

        // ------------------------------------------------------------ table rebuild

        // After the table was rebuilt (every RefreshIntervalFrames frames, when the player, eye or weapon changed): the wanted node set
        // is the eye chain, the ribcage chain, the chains of the hands entries and the chains of the traced eyepiece and receiver
        // entries. A node that stays keeps its ring; a new node starts with an empty one. Allocates only for new nodes (names).
        internal static void AfterRebuild()
        {
            if (_failed) return;
            try { RebuildSlots(); }
            catch (Exception error) { Latch("rebuild", error); }
        }

        private static void RebuildSlots()
        {
            if (_localPosition == null)
            {
                _localPosition = new double[MaxNodes * RingCapacity * 3];
                _localRotation = new float[MaxNodes * RingCapacity * 4];
            }

            if (_nodeChain.Length < _nodeCount) _nodeChain = new byte[_nodeCount * 2];
            else Array.Clear(_nodeChain, 0, _nodeChain.Length);
            _dropped = 0;
            MarkChain(_eyeNode, ChainEye);
            MarkChain(_ribNode, ChainRibcage);
            for (int i = 0; i < _entryCount; i++)
            {
                if (EntryGroup[i] == GroupHands) MarkChain(EntryNode[i], ChainHands);
            }

            if (V4.trace0 >= 0) MarkChain(EntryNode[V4.trace0], ChainWeapon);
            if (V4.trace1 >= 0) MarkChain(EntryNode[V4.trace1], ChainWeapon);

            for (int s = 0; s < MaxNodes; s++)
            {
                if (!SlotActive[s]) continue;
                Transform kept = SlotTransform[s];
                int node = -1;
                if (kept == null || !NodeIndex.TryGetValue(kept, out node) || _nodeChain[node] == 0)
                {
                    Release(s);
                    continue;
                }

                SlotChain[s] = _nodeChain[node];
                _nodeChain[node] |= Placed;
            }

            for (int i = 0; i < _nodeCount; i++)
            {
                byte chain = _nodeChain[i];
                if (chain == 0 || (chain & Placed) != 0) continue;
                int slot = FreeSlot();
                if (slot < 0)
                {
                    _dropped++;
                    continue;
                }

                Transform transform = _nodeTransform[i];
                SlotTransform[slot] = transform;
                SlotActive[slot] = true;
                SlotChain[slot] = chain;
                SlotPath[slot] = ShortPath(transform);
                SlotWriter[slot] = WriterOf(transform, chain);
                SlotWorld[slot] = 0f;
                int cells = slot * RingCapacity * 3;
                for (int c = 0; c < RingCapacity; c++) _localPosition[cells + c * 3] = double.NaN;
            }
        }

        // Marks node and its ancestors (nodes strictly below the frame root) with flag.
        private static void MarkChain(int node, byte flag)
        {
            for (; node >= 0; node = _nodeParent[node]) _nodeChain[node] |= flag;
        }

        private static int FreeSlot()
        {
            for (int s = 0; s < MaxNodes; s++)
            {
                if (!SlotActive[s]) return s;
            }

            return -1;
        }

        // The last five names of the transform's path (".../" in front when cut).
        private static string ShortPath(Transform transform)
        {
            const int Segments = 5;
            var path = new StringBuilder(transform.name);
            int segments = 1;
            Transform t = transform.parent;
            for (; t != null && segments < Segments; t = t.parent, segments++) path.Insert(0, '/').Insert(0, t.name);
            if (t != null) path.Insert(0, ".../");
            return path.ToString();
        }

        // The EFT writer of a node, matched by reference to the transforms the writers use (docs: the W lines of the report).
        private static string WriterOf(Transform transform, byte chain)
        {
            Player player = _tablePlayer;
            PlayerBones bones = player == null ? null : player.PlayerBones;
            var hands = player == null || player.ProceduralWeaponAnimation == null ? null : player.ProceduralWeaponAnimation.HandsContainer;
            if (transform == _ribcage) return WriterRibcage;
            if (transform == _tableEye || (hands != null && transform == hands.CameraTransform)) return WriterEye;
            if (hands != null)
            {
                if (transform == hands.WeaponRootAnim) return WriterRootAnim;
                if (transform == hands.Weapon) return WriterWeapon;
                if (transform == hands.WeaponRoot) return WriterWeaponRoot;
            }

            if (player != null && player.CameraContainer != null && transform == player.CameraContainer.transform) return WriterCameraContainer;
            if (bones != null)
            {
                if (transform == bones.Neck || (bones.Head != null && transform == bones.Head.Original)) return WriterNeckHead;
                if (IsIn(bones.Shoulders, transform)) return WriterShoulders;
                if (IsIn(bones.Upperarms, transform)) return WriterUpperarms;
            }

            if ((chain & ChainHands) != 0) return WriterNoneHands;
            return (chain & ChainWeapon) != 0 ? WriterNoneWeapon : WriterNone;
        }

        private static bool IsIn(Transform[] array, Transform transform)
        {
            if (array == null) return false;
            for (int i = 0; i < array.Length; i++)
            {
                if (array[i] == transform) return true;
            }

            return false;
        }

        // ------------------------------------------------------------ report

        internal static void Write(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("== v5 chain snap trace ==");
            if (_failed) sb.Append("TRACE DISABLED after a failure: ").AppendLine(_failure);
            sb.AppendLine("Test 3: the published gun-versus-eye translation snaps by about one world ulp in a few per cent of the frames although its parts look smooth, so some local pose the double chain reads was derived by EFT from a float world position. Below: the EFT writers read statically, then every node on the chains the double arithmetic composes with the statistics of its recorded local pose.");
            sb.AppendLine();
            sb.AppendLine("-- static: world-space writers (EFT 0.16.9.40743, Assembly-CSharp MVID cc2d80b0..., member tokens in brackets of the decompiler)");
            for (int i = 0; i < StaticWriters.Length; i++) sb.Append("  ").AppendLine(StaticWriters[i]);

            sb.AppendLine();
            sb.AppendLine("-- nodes");
            sb.AppendLine("chains: eye = frame root -> Player.CameraPosition; ribcage = frame root -> PlayerBones.Ribcage.Original; hands = frame root -> the root bone of each hands renderer; weapon = weapon container -> the traced eyepiece / receiver entry (the weapon container itself is a scene root, its world pose is written by W8 and is not a node). The frame root of the hands tree is the lowest common ancestor of the eye, the hands renderers and the ribcage's parent (see 'mode hands' above); it is not a node.");
            sb.AppendLine("world ulp = float ulp of the node's largest |world position component| (latest frame). position snap = |step| (change of the local position between two consecutive published frames, double) differs from the median of the node's previous 32 steps by >= 0.5 world ulp (8 steps of history needed); rotation snap = the same with the rotation angle step and a threshold of 0.5 world ulp seen from a lever of 1 m. gun jump frame = the traced eyepiece or receiver camera-space step is > 3x the median of its previous 32 steps and > 20 um (relaxed v4 detector; the v4 jump counts above are unchanged). 'in gun-jump frames' counts the snaps among the tested steps of those frames, 'in other frames' among the rest; a source of the gun's snaps snaps in (nearly) all gun-jump frames and (nearly) never elsewhere.");
            int n = Math.Min(_head, RingCapacity);
            int first = _head - n;
            int gunFrames = 0;
            for (int k = first; k < _head; k++)
            {
                if (GunJump[k & RingMask]) gunFrames++;
            }

            int active = 0;
            for (int s = 0; s < MaxNodes; s++)
            {
                if (SlotActive[s]) active++;
            }

            sb.Append("ring: last ").Append(n).Append(" published frames, gun jump frames ").Append(gunFrames).Append(" (").Append(V4.Percent(gunFrames, n)).Append("); nodes tracked ").Append(active).Append(" of at most ").Append(MaxNodes)
                .Append(", wanted but over the cap at the last table rebuild ").Append(_dropped).AppendLine();
            if (active == 0 || n == 0)
            {
                sb.AppendLine("no node recorded yet.");
                return;
            }

            var results = new NodeResult[MaxNodes];
            var order = new int[MaxNodes];
            int count = 0;
            for (int s = 0; s < MaxNodes; s++)
            {
                if (!SlotActive[s]) continue;
                Analyse(s, out results[s]);
                int at = count++;
                while (at > 0 && Before(results[s], results[order[at - 1]]))
                {
                    order[at] = order[at - 1];
                    at--;
                }

                order[at] = s;
            }

            sb.AppendLine("nodes, sorted by position snaps in gun-jump frames (then rotation snaps in gun-jump frames, then all position snaps):");
            for (int i = 0; i < count; i++) AppendNode(sb, order[i], results[order[i]]);
        }

        private static bool Before(in NodeResult a, in NodeResult b)
        {
            if (a.position.gunSnaps != b.position.gunSnaps) return a.position.gunSnaps > b.position.gunSnaps;
            if (a.rotation.gunSnaps != b.rotation.gunSnaps) return a.rotation.gunSnaps > b.rotation.gunSnaps;
            return a.position.snaps > b.position.snaps;
        }

        // Steps and snaps of one node over the ring (chronological; a gap in the recording restarts the pairing, the history stays).
        private static void Analyse(int s, out NodeResult result)
        {
            result = default;
            int n = Math.Min(_head, RingCapacity);
            double ulp = V4.Ulp(SlotWorld[s]);
            result.ulp = ulp;
            result.position.threshold = SnapUlpFraction * ulp;
            result.rotation.threshold = result.position.threshold / RotationLever;
            int positionCount = 0, rotationCount = 0;
            bool havePrevious = false;
            double px = 0, py = 0, pz = 0, qx = 0, qy = 0, qz = 0, qw = 1;
            for (int k = _head - n; k < _head; k++)
            {
                int cell = k & RingMask;
                int p = (s * RingCapacity + cell) * 3;
                double x = _localPosition[p];
                if (double.IsNaN(x))
                {
                    havePrevious = false;
                    continue;
                }

                double y = _localPosition[p + 1], z = _localPosition[p + 2];
                int r = (s * RingCapacity + cell) * 4;
                double rx = _localRotation[r], ry = _localRotation[r + 1], rz = _localRotation[r + 2], rw = _localRotation[r + 3];
                if (havePrevious)
                {
                    bool gun = GunJump[cell];
                    double dx = x - px, dy = y - py, dz = z - pz;
                    Step(ref result.position, PositionHistory, ref positionCount, PositionSteps, Math.Sqrt(dx * dx + dy * dy + dz * dz), gun);
                    Step(ref result.rotation, RotationHistory, ref rotationCount, RotationSteps, AngleBetween(qx, qy, qz, qw, rx, ry, rz, rw), gun);
                }

                havePrevious = true;
                px = x;
                py = y;
                pz = z;
                qx = rx;
                qy = ry;
                qz = rz;
                qw = rw;
            }

            Summarise(ref result.position, PositionSteps);
            Summarise(ref result.rotation, RotationSteps);
        }

        // One step: flagged against the median of the previous Window steps once MinHistory of them exist, then added to the history.
        private static void Step(ref Series series, double[] history, ref int count, double[] steps, double value, bool gun)
        {
            if (count >= MinHistory)
            {
                int available = Math.Min(count, Window);
                Array.Copy(history, WindowBuffer, available);
                double deviation = Math.Abs(value - MedianOf(WindowBuffer, available));
                if (deviation > series.maxDeviation) series.maxDeviation = deviation;
                bool snap = series.threshold > 0 && deviation >= series.threshold;
                if (gun)
                {
                    series.gunTested++;
                    if (snap) series.gunSnaps++;
                }
                else
                {
                    series.otherTested++;
                    if (snap) series.otherSnaps++;
                }

                if (snap) series.snaps++;
            }

            history[count % Window] = value;
            count++;
            steps[series.steps++] = value;
        }

        private static void Summarise(ref Series series, double[] steps)
        {
            if (series.steps == 0) return;
            Array.Sort(steps, 0, series.steps);
            series.median = steps[series.steps / 2];
            series.p95 = steps[Math.Min(series.steps - 1, (int)(series.steps * 0.95))];
            series.max = steps[series.steps - 1];
        }

        // Angle (radians) of conj(a) * b, atan2 form so that the very small steps of a smooth rotation keep their precision.
        internal static double AngleBetween(double ax, double ay, double az, double aw, double bx, double by, double bz, double bw)
        {
            double w = aw * bw + ax * bx + ay * by + az * bz;
            double x = aw * bx - ax * bw - ay * bz + az * by;
            double y = aw * by + ax * bz - ay * bw - az * bx;
            double z = aw * bz - ax * by + ay * bx - az * bw;
            return 2 * Math.Atan2(Math.Sqrt(x * x + y * y + z * z), Math.Abs(w));
        }

        private static void AppendNode(StringBuilder sb, int s, in NodeResult result)
        {
            sb.Append("  [").Append(ChainName(SlotChain[s])).Append("] ").AppendLine(SlotPath[s]);
            sb.Append("      world |max component| ").Append(SlotWorld[s].ToString("F1", Inv)).Append(" m, ulp ").Append(V4.Micro(result.ulp)).AppendLine(" um");
            sb.Append("      position: ");
            AppendSeries(sb, result.position, 1e6, "um", "F1");
            sb.Append("      rotation: ");
            AppendSeries(sb, result.rotation, 180.0 / Math.PI * 1000.0, "mdeg", "F3");
            sb.Append("      writer: ").AppendLine(SlotWriter[s]);
        }

        private static void AppendSeries(StringBuilder sb, in Series series, double scale, string unit, string format)
        {
            sb.Append("steps ").Append(series.steps).Append(", median ").Append((series.median * scale).ToString(format, Inv)).Append(' ').Append(unit).Append(", p95 ").Append((series.p95 * scale).ToString(format, Inv))
                .Append(", max ").Append((series.max * scale).ToString(format, Inv)).Append(' ').Append(unit).Append("; snap threshold ").Append((series.threshold * scale).ToString(format, Inv)).Append(' ').Append(unit)
                .Append(": snaps ").Append(series.snaps).Append(" of ").Append(series.gunTested + series.otherTested).Append(" tested (").Append(V4.Percent(series.snaps, series.gunTested + series.otherTested)).Append("), in gun-jump frames ")
                .Append(series.gunSnaps).Append(" of ").Append(series.gunTested).Append(" (").Append(V4.Percent(series.gunSnaps, series.gunTested)).Append("), in other frames ").Append(series.otherSnaps).Append(" of ").Append(series.otherTested)
                .Append(" (").Append(V4.Percent(series.otherSnaps, series.otherTested)).Append("), largest deviation from the running median ").Append((series.maxDeviation * scale).ToString(format, Inv)).Append(' ').AppendLine(unit);
        }

        private static string ChainName(byte chain)
        {
            string name = string.Empty;
            if ((chain & ChainEye) != 0) name += "eye";
            if ((chain & ChainRibcage) != 0) name += (name.Length == 0 ? string.Empty : "+") + "ribcage";
            if ((chain & ChainHands) != 0) name += (name.Length == 0 ? string.Empty : "+") + "hands";
            if ((chain & ChainWeapon) != 0) name += (name.Length == 0 ? string.Empty : "+") + "weapon";
            return name;
        }
    }

    // ---------------------------------------------------------------- optic frames and pose sync (contract v5)

    // The optic (scope) camera renders the same viewmodel renderers far from the origin, so its draws get the same camera-relative
    // treatment through the optic pair of the shared block (frames 2/3, own write index; docs/design.md, "Optic frames").
    //
    // Frame: on the optic camera's Camera.onPreRender the table's ids and node matrices are written with translations relative to the
    // optic camera. The optic eye is the camera's pose, which OpticComponentUpdater.LateUpdate copies from cameraPivot
    // (CurrentOpticSight.ScopeData.transform, below the weapon container). Every translation is t(r) - t(pivot) taken through the
    // chains the FPS frame uses, relative to the player's eye (the camera offset terms cancel), so for weapon entries only the
    // container-local double chain remains. Hands entries also need the ribcage link (the container origin in double); without it
    // they are left out of the frame and drawn vanilla. A pivot that cannot be resolved precisely publishes the frame empty (count 0,
    // viewOrig still written, so it supersedes the previous optic frame in the native view match).
    //
    // Pose sync: Application.onBeforeRender runs after every LateUpdate of the frame and before any camera culls or renders, so
    // the optic camera is set to the pivot's final pose of this frame (what OpticComponentUpdater.LateUpdate does, possibly one
    // frame early) independent of script execution order and camera callback order. The pose difference before the write is the
    // measured lag. Gated on the feature being attached, the optic camera being active and the main player in first person.
    private static class OpticFrames
    {
        private const int FirstOpticFrame = 2;
        private const int EmptyNoPlayer = 0;
        private const int EmptyNotFirstPerson = 1;
        private const int EmptyNoPivot = 2;
        private const int EmptyTableNotCurrent = 3;
        private const int EmptyPivotNotInTable = 4;
        private const int EmptyPivotOutsideContainer = 5;
        private const int EmptyNodes = 6;
        private const int EmptyNoWeaponRoot = 7;
        private const int EmptyPivotDeviates = 8;
        private const int EmptyNoRenderer = 9;
        private const double LagFrameMetres = 1e-6;
        private const double LagFrameRadians = 1e-5 * Math.PI / 180.0;

        private static readonly string[] EmptyNames =
        {
            "no local player or eye transform", "not first person", "no optic pivot (no updater or cameraPivot unset)", "renderer table not current (rebuild pending)",
            "optic pivot differs from the table's (rebuild queued)", "optic pivot not below the weapon container", "table nodes destroyed (rebuild queued)",
            "no weapon container", "pivot chain further than 10 mm from the float world difference", "no table renderer drawable"
        };

        private static HarmonyLib.AccessTools.FieldRef<OpticComponentUpdater, Transform> _pivotOf;
        private static readonly double[] LinkA = new double[9];
        private static readonly double[] LinkC = new double[9];
        private static readonly int[] PubCount = new int[2];
        private static readonly int[] PubFrameId = new int[2];

        private static long _renders, _published, _empty, _entriesPublished, _droppedFloat, _droppedHandsLink;
        private static readonly long[] EmptyCounts = new long[EmptyNames.Length];
        private static int _lastEmpty = -1, _lastCount;
        private static long _harvested, _entryFrames, _entryFramesDrawn, _drawsG, _drawsF;
        private static long _syncs, _syncLagFrames;
        private static double _syncMaxMetres, _syncLastMetres, _syncMaxRadians, _syncLastRadians, _maxResidualMetres;

        // Throws MissingFieldException when cameraPivot is gone (EFT 0.16.9.40743: private Transform OpticComponentUpdater.cameraPivot).
        internal static void OnAttach()
        {
            if (_pivotOf != null) return;
            var field = HarmonyLib.AccessTools.DeclaredField(typeof(OpticComponentUpdater), "cameraPivot");
            if (field == null || field.FieldType != typeof(Transform)) throw new MissingFieldException("OpticComponentUpdater.cameraPivot (Transform) not found");
            _pivotOf = HarmonyLib.AccessTools.FieldRefAccess<OpticComponentUpdater, Transform>("cameraPivot");
        }

        internal static void Reset()
        {
            PubCount[0] = 0;
            PubCount[1] = 0;
            ResetWindow();
        }

        internal static void ResetWindow()
        {
            _renders = _published = _empty = _entriesPublished = _droppedFloat = _droppedHandsLink = 0;
            Array.Clear(EmptyCounts, 0, EmptyCounts.Length);
            _lastEmpty = -1;
            _lastCount = 0;
            _harvested = _entryFrames = _entryFramesDrawn = _drawsG = _drawsF = 0;
            _syncs = _syncLagFrames = 0;
            _syncMaxMetres = _syncLastMetres = _syncMaxRadians = _syncLastRadians = _maxResidualMetres = 0;
        }

        internal static Transform PivotOf(OpticCameraManager manager)
        {
            OpticComponentUpdater updater = manager.Updater;
            if (updater == null) return null;
            Transform pivot = _pivotOf(updater);
            return pivot == null ? null : pivot;
        }

        // From Rebuild: the pivot and its node in the weapon tree (the chain's ancestors join the node table).
        internal static void AfterRebuild()
        {
            Transform pivot = null;
            if (CameraManager.Exist)
            {
                OpticCameraManager manager = CameraManager.Instance.OpticCameraManager;
                if (manager != null) pivot = PivotOf(manager);
            }

            _opticPivot = pivot;
            _opticPivotNode = pivot != null && _weaponRoot != null ? AddChain(pivot, _weaponRoot) : NodeInvalid;
        }

        // ------------------------------------------------------------ pose sync

        internal static void OnBeforeRender()
        {
            if (!CameraManager.Exist) return;
            OpticCameraManager manager = CameraManager.Instance.OpticCameraManager;
            if (manager == null) return;
            Camera optic = manager.Camera;
            if (optic == null || !optic.isActiveAndEnabled) return;
            Player player = MainPlayer();
            if (player == null || !player.FirstPersonPointOfView) return;
            Transform pivot = PivotOf(manager);
            if (pivot == null) return;
            Transform cameraTransform = optic.transform;
            cameraTransform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
            pivot.GetPositionAndRotation(out Vector3 pivotPosition, out Quaternion pivotRotation);
            double dx = (double)pivotPosition.x - position.x, dy = (double)pivotPosition.y - position.y, dz = (double)pivotPosition.z - position.z;
            double metres = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double radians = V5.AngleBetween(rotation.x, rotation.y, rotation.z, rotation.w, pivotRotation.x, pivotRotation.y, pivotRotation.z, pivotRotation.w);
            _syncs++;
            _syncLastMetres = metres;
            _syncLastRadians = radians;
            if (metres > _syncMaxMetres) _syncMaxMetres = metres;
            if (radians > _syncMaxRadians) _syncMaxRadians = radians;
            if (metres > LagFrameMetres || radians > LagFrameRadians) _syncLagFrames++;
            cameraTransform.SetPositionAndRotation(pivotPosition, pivotRotation);
        }

        // ------------------------------------------------------------ publish

        internal static void OnPreRender(Camera camera, CameraManager manager)
        {
            OpticCameraManager opticManager = manager.OpticCameraManager;
            if (opticManager == null) return;
            Camera optic = opticManager.Camera;
            if (optic == null || camera != optic) return;
            Publish(optic, opticManager);
        }

        // Fills the optic frame the hook is not reading (opticWriteIndex), publishes it and flips the index: the FPS protocol on the
        // optic pair. A frame is rewritten only two optic renders after its publication.
        private static void Publish(Camera optic, OpticCameraManager manager)
        {
            Shared* s = _shared;
            int w = Volatile.Read(ref s->opticWriteIndex) & 1;
            Frame* frame = FrameAt(s, FirstOpticFrame + w);
            Interlocked.Exchange(ref frame->ready, 0);
            Harvest(frame, w);
            MotionVectors.Harvest(1, frame);
            _renders++;
            Vector3 eyeWorld = optic.transform.position;
            int count = Fill(manager, frame, eyeWorld);
            Matrix4x4 view = optic.worldToCameraMatrix;
            frame->eyeWorld[0] = eyeWorld.x;
            frame->eyeWorld[1] = eyeWorld.y;
            frame->eyeWorld[2] = eyeWorld.z;
            *(Matrix4x4*)frame->viewOrig = view;
            view.m03 = 0f;
            view.m13 = 0f;
            view.m23 = 0f;
            *(Matrix4x4*)frame->viewRel = view;
            for (int i = 0; i < count; i++)
            {
                frame->busy[i] = 0;
                frame->swapsG[i] = 0;
                frame->swapsF[i] = 0;
                frame->swapsM[i] = 0;
            }

            MotionVectors.Publish(1, optic, frame, count, eyeWorld);
            frame->count = count;
            frame->flags = CurrentFlags;
            frame->frameId = Time.frameCount;
            frame->opticViewValid = 0;
            PubCount[w] = count;
            PubFrameId[w] = frame->frameId;
            if (count > 0)
            {
                _published++;
                _entriesPublished += count;
                _lastCount = count;
            }

            Interlocked.Exchange(ref frame->ready, 1);
            Volatile.Write(ref s->opticWriteIndex, 1 - w);
        }

        private static int Empty(int reason)
        {
            EmptyCounts[reason]++;
            _lastEmpty = reason;
            _empty++;
            return 0;
        }

        // Writes ids and optic-relative matrices of the table entries that can be described precisely; returns how many (0: empty frame).
        // Never rebuilds the table (that allocates): a stale table or pivot marks it dirty so the next FPS publish rebuilds it.
        private static int Fill(OpticCameraManager manager, Frame* frame, Vector3 cameraPosition)
        {
            Player player = MainPlayer();
            Transform eye = player == null ? null : player.CameraPosition;
            if (eye == null) return Empty(EmptyNoPlayer);
            if (!player.FirstPersonPointOfView) return Empty(EmptyNotFirstPerson);
            Transform pivot = PivotOf(manager);
            if (pivot == null) return Empty(EmptyNoPivot);
            if (_tablePlayer != player || _tableEye != eye || _tableController != ControllerObject(player) || _tableDirty) return Empty(EmptyTableNotCurrent);
            if (pivot != _opticPivot)
            {
                _tableDirty = true;
                return Empty(EmptyPivotNotInTable);
            }

            if (_opticPivotNode == NodeInvalid) return Empty(EmptyPivotOutsideContainer);
            if (!UpdateNodes())
            {
                _tableDirty = true;
                return Empty(EmptyNodes);
            }

            // Chains relative to the player's eye (camera offset zero): the optic translation is the difference of two such values.
            Vector3 eyePosition = eye.position;
            PrepareChains(eyePosition, Vector3.zero, LinkA, LinkC, true, out ChainFrame chains);
            if (!chains.haveWeaponRoot) return Empty(EmptyNoWeaponRoot);
            double[] affine = _nodeAffine;
            double qx = 0, qy = 0, qz = 0;
            if (_opticPivotNode >= 0)
            {
                int o = _opticPivotNode * 12 + 9;
                qx = affine[o];
                qy = affine[o + 1];
                qz = affine[o + 2];
            }

            Rotate(chains.linkC, qx, qy, qz, out double px, out double py, out double pz);
            if (chains.linkHolds)
            {
                px += chains.linkX;
                py += chains.linkY;
                pz += chains.linkZ;
            }
            else
            {
                px += chains.originX;
                py += chains.originY;
                pz += chains.originZ;
            }

            Vector3 pivotPosition = pivot.position;
            double fx = pivotPosition.x - (double)eyePosition.x, fy = pivotPosition.y - (double)eyePosition.y, fz = pivotPosition.z - (double)eyePosition.z;
            double deviation = Math.Sqrt((px - fx) * (px - fx) + (py - fy) * (py - fy) + (pz - fz) * (pz - fz));
            if (deviation > ChainDeviationLimit) return Empty(EmptyPivotDeviates);

            // pivot - camera: zero once the pose sync ran (the camera was set to the pivot's pose), exact in double either way.
            double ox = (double)pivotPosition.x - cameraPosition.x, oy = (double)pivotPosition.y - cameraPosition.y, oz = (double)pivotPosition.z - cameraPosition.z;
            double residual = Math.Sqrt(ox * ox + oy * oy + oz * oz);
            if (residual > _maxResidualMetres) _maxResidualMetres = residual;

            int written = 0;
            for (int i = 0; i < _entryCount; i++)
            {
                Renderer renderer = EntryRenderer[i];
                if (renderer == null)
                {
                    _tableDirty = true;
                    continue;
                }

                if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (!TryGetNodeMatrix(i, renderer, out Matrix4x4 basis)) continue;
                bool isHands = EntryGroup[i] == GroupHands;
                int mode = ResolveTranslation(i, basis.m03, basis.m13, basis.m23, in chains, eyePosition, out double x, out double y, out double z, out _, out bool fellBack);
                if (fellBack || mode == (isHands ? ModeHandsFloat : ModeWeaponFloat))
                {
                    _droppedFloat++;
                    continue;
                }

                if (isHands && !chains.linkHolds)
                {
                    _droppedHandsLink++;
                    continue;
                }

                Matrix4x4 relative = basis;
                relative.m03 = (float)(x - px + ox);
                relative.m13 = (float)(y - py + oy);
                relative.m23 = (float)(z - pz + oz);
                frame->ids[written] = EntryId[i];
                *(Matrix4x4*)(frame->origMatrix + written * 16) = basis;
                *(Matrix4x4*)(frame->relMatrix + written * 16) = relative;
                written++;
            }

            return written == 0 ? Empty(EmptyNoRenderer) : written;
        }

        // The frame is about to be reused (ready is already 0): add up the swap counts native wrote while it was the frame of its render.
        private static void Harvest(Frame* frame, int w)
        {
            int count = PubCount[w];
            if (count <= 0 || frame->frameId != PubFrameId[w] || frame->count != count) return;
            PubCount[w] = 0;
            Thread.MemoryBarrier();
            _harvested++;
            for (int j = 0; j < count; j++)
            {
                int g = frame->swapsG[j];
                int f = frame->swapsF[j];
                _drawsG += g;
                _drawsF += f;
                _entryFrames++;
                if (g + f > 0) _entryFramesDrawn++;
            }
        }

        // ------------------------------------------------------------ report

        internal static void Write(StringBuilder sb, Shared* s)
        {
            sb.AppendLine();
            sb.AppendLine("-- optic frames and pose sync (contract v5; frames 2/3 of the shared block)");
            sb.Append("optic camera renders seen ").Append(_renders).Append(": frames published with entries ").Append(_published).Append(", empty ").Append(_empty);
            for (int i = 0; i < EmptyCounts.Length; i++)
            {
                if (EmptyCounts[i] > 0) sb.Append("; ").Append(EmptyNames[i]).Append(": ").Append(EmptyCounts[i]);
            }

            sb.AppendLine(_lastEmpty >= 0 ? " (last empty: " + EmptyNames[_lastEmpty] + ")" : string.Empty);
            sb.Append("entries published ").Append(_entriesPublished).Append(" (last frame ").Append(_lastCount).Append("); left out: float fallback or no chain ").Append(_droppedFloat)
                .Append(", hands entries without the ribcage link ").Append(_droppedHandsLink).AppendLine();
            sb.Append("table pivot (OpticComponentUpdater.cameraPivot): ").Append(PathOf(_opticPivot)).Append(", node ").Append(_opticPivotNode == NodeInvalid ? "not below the weapon container" : _opticPivotNode.ToString(Inv)).AppendLine();
            sb.Append("optic swaps (native swapsOptic since the last report): ").Append(Interlocked.Read(ref s->swapsOptic)).Append("; harvested two optic renders after publish: frames ").Append(_harvested)
                .Append(", entry-frames ").Append(_entryFrames).Append(", with a swapped draw ").Append(_entryFramesDrawn).Append(" (").Append(V4.Percent(_entryFramesDrawn, _entryFrames)).Append("), G-buffer draws ")
                .Append(_drawsG).Append(", forward draws ").Append(_drawsF).AppendLine();
            sb.Append("noMatchOptic ").Append(Interlocked.Read(ref s->noMatchOptic)).Append(" (draws in the optic view that stayed vanilla; for table renderers it is the entries left out above and the empty frames)").AppendLine();
            sb.Append("pose sync (Application.onBeforeRender, optic camera active, first person): ").Append(_syncs).Append(" syncs, ").Append(_syncLagFrames).Append(" of them with a lag above ")
                .Append((LagFrameMetres * 1e6).ToString("F0", Inv)).Append(" um or ").Append((LagFrameRadians * 180.0 / Math.PI * 1000.0).ToString("F2", Inv)).AppendLine(" mdeg");
            sb.Append("lag = optic camera pose after OpticComponentUpdater.LateUpdate vs the pivot's pose at onBeforeRender: position max ").Append((_syncMaxMetres * 1000.0).ToString("F4", Inv))
                .Append(" mm, last ").Append((_syncLastMetres * 1000.0).ToString("F4", Inv)).Append(" mm; angle max ").Append((_syncMaxRadians * 180.0 / Math.PI * 1000.0).ToString("F3", Inv))
                .Append(" mdeg, last ").Append((_syncLastRadians * 180.0 / Math.PI * 1000.0).ToString("F3", Inv)).AppendLine(" mdeg");
            sb.Append("residual |pivot - optic camera| at publish after the sync (0 = the sync held): max ").Append((_maxResidualMetres * 1000.0).ToString("F4", Inv)).AppendLine(" mm");
        }
    }

    // v6 motion-vector inputs (docs/research/native-viewmodel-hook.md §9). With flag bit 5 the native hook swaps the motion-vector object pass of the table
    // renderers as well: camera-relative node matrix and view, plus the three matrices the pass reads as camera-relative values. This class owns what the hook
    // cannot know: per camera pair (0 = FPS, 1 = optic) the last published frame (ids, relative node matrices, relative non-jittered view-projection, eye, camera,
    // Unity frame), copied into the new frame at publish as prevRelMatrix / previousVPRel for every id that was in the previous render of the same camera.
    //
    // VP form (CONFIRMED in Ghidra, UnityPlayer.dll 2022.3.43f1): _NonJitteredVP is Camera::GetNonJitteredViewProjectionMatrix (0x42C1A0) = GPU projection of the
    // camera's non-jittered projection (Camera+0x758 when +0x554 is set, which is camera.nonJitteredProjectionMatrix, else GetProjectionMatrix) with the
    // engine's device adjustment (device vtable +0x1B0, the same call as GL.GetGPUProjectionMatrix(p, true)) times the camera's worldToCameraMatrix
    // (Camera+0x80). DoMotionVectorRenderLoop (0x42CE20) stores it at Camera+0x618 and UpdatePreviousViewProjectionMatrix (0x3DBCC0, from
    // RenderManager::UpdatePreviousFrameMatrices 0x3ECA70) copies it to Camera+0x5D8, which is _PreviousVP and what camera.previousViewProjectionMatrix returns
    // (Camera_CUSTOM_get_previousViewProjectionMatrix_Injected 0x18006F920). The relative forms below replace worldToCameraMatrix by the rotation-only view.
    private static class MotionVectors
    {
        private const int Pairs = 2;
        private const float TeleportMetres = 1f;
        private const float FormTolerance = 1e-3f;      // relative to the largest element of the compared matrix
        private const int ReasonOk = 0;
        private const int ReasonEmpty = 1;
        private const int ReasonFirst = 2;
        private const int ReasonCamera = 3;
        private const int ReasonGap = 4;
        private const int ReasonJump = 5;
        private const int ReasonCount = 6;

        private static readonly string[] ReasonNames =
        {
            "has previous", "empty frame (nothing published)", "first render or state reset", "camera changed", "not the previous Unity frame", "eye moved more than 1 m"
        };

        private static readonly string[] PairNames = { "FPS camera", "optic camera" };

        private static readonly int[][] PrevIds = { new int[MaxEntries], new int[MaxEntries] };
        private static readonly float[][] PrevMatrix = { new float[MaxEntries * 16], new float[MaxEntries * 16] };
        private static readonly int[] PrevCount = new int[Pairs];
        private static readonly bool[] PrevValid = new bool[Pairs];
        private static readonly Matrix4x4[] PrevVpRel = new Matrix4x4[Pairs];
        private static readonly Vector3[] PrevEye = new Vector3[Pairs];
        private static readonly int[] PrevFrame = new int[Pairs];
        private static readonly int[] PrevCamera = new int[Pairs];

        // The float-world form of the last render, kept whether or not the frame had entries: the form check needs it independently of the entry state.
        private static readonly Matrix4x4[] FormVp = new Matrix4x4[Pairs];
        private static readonly bool[] FormValid = new bool[Pairs];
        private static readonly int[] FormFrame = new int[Pairs];
        private static readonly int[] FormCamera = new int[Pairs];

        private static readonly long[] Renders = new long[Pairs];
        private static readonly long[] FramesFull = new long[Pairs];
        private static readonly long[] FramesPartial = new long[Pairs];
        private static readonly long[] FramesNone = new long[Pairs];
        private static readonly long[] Entries = new long[Pairs];
        private static readonly long[] EntriesWithPrev = new long[Pairs];
        private static readonly long[] ReasonCounts = new long[Pairs * ReasonCount];
        private static readonly long[] HarvestEntries = new long[Pairs];
        private static readonly long[] HarvestSwapped = new long[Pairs];
        private static readonly long[] HarvestDraws = new long[Pairs];
        private static readonly long[] FormSamples = new long[Pairs];
        private static readonly long[] FormBad = new long[Pairs];
        private static readonly double[] FormMax = new double[Pairs];
        private static readonly double[] FormLast = new double[Pairs];
        private static readonly double[] FormScale = new double[Pairs];
        private static readonly int[] LastReason = new int[Pairs];

        // Table owner changed (player, eye or controller) or the feature was attached: nothing of the previous render describes the new state.
        internal static void ResetAll()
        {
            for (int p = 0; p < Pairs; p++)
            {
                PrevValid[p] = false;
                PrevCount[p] = 0;
                FormValid[p] = false;
            }
        }

        internal static void ResetWindow()
        {
            Array.Clear(Renders, 0, Pairs);
            Array.Clear(FramesFull, 0, Pairs);
            Array.Clear(FramesPartial, 0, Pairs);
            Array.Clear(FramesNone, 0, Pairs);
            Array.Clear(Entries, 0, Pairs);
            Array.Clear(EntriesWithPrev, 0, Pairs);
            Array.Clear(ReasonCounts, 0, ReasonCounts.Length);
            Array.Clear(HarvestEntries, 0, Pairs);
            Array.Clear(HarvestSwapped, 0, Pairs);
            Array.Clear(HarvestDraws, 0, Pairs);
            Array.Clear(FormSamples, 0, Pairs);
            Array.Clear(FormBad, 0, Pairs);
            Array.Clear(FormMax, 0, Pairs);
            Array.Clear(FormLast, 0, Pairs);
            Array.Clear(FormScale, 0, Pairs);
            for (int p = 0; p < Pairs; p++) LastReason[p] = -1;
        }

        // The frame is about to be reused (ready is already 0): add up the motion-vector swaps native wrote while it was the frame of its render.
        internal static void Harvest(int pair, Frame* frame)
        {
            int count = frame->count;
            if (frame->frameId == 0 || count <= 0 || count > MaxEntries) return;
            for (int j = 0; j < count; j++)
            {
                if (frame->hasPrev[j] == 0) continue;
                int swaps = frame->swapsM[j];
                HarvestEntries[pair]++;
                HarvestDraws[pair] += swaps;
                if (swaps > 0) HarvestSwapped[pair]++;
            }
        }

        // Before ready = 1: nonJitteredVPRel, previousVPRel and hasPrev / prevRelMatrix of every entry (zero entries without a previous render), then this
        // render becomes the previous one. The frame's ids, relMatrix, viewOrig and viewRel are already written; eye is the position they are relative to.
        internal static void Publish(int pair, Camera camera, Frame* frame, int count, Vector3 eye)
        {
            int frameNumber = Time.frameCount;
            int cameraId = camera.GetInstanceID();
            Matrix4x4 gpuProjection = GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true);
            Matrix4x4 floatVp = gpuProjection * *(Matrix4x4*)frame->viewOrig;
            Matrix4x4 relativeVp = gpuProjection * *(Matrix4x4*)frame->viewRel;
            Renders[pair]++;
            bool consecutive = FormValid[pair] && FormCamera[pair] == cameraId && frameNumber - FormFrame[pair] == 1;
            if (consecutive) CheckForm(pair, camera);
            FormVp[pair] = floatVp;
            FormValid[pair] = true;
            FormFrame[pair] = frameNumber;
            FormCamera[pair] = cameraId;

            int reason = ReasonOk;
            if (count == 0) reason = ReasonEmpty;
            else if (!PrevValid[pair]) reason = ReasonFirst;
            else if (PrevCamera[pair] != cameraId) reason = ReasonCamera;
            else if (frameNumber - PrevFrame[pair] != 1) reason = ReasonGap;
            else if ((eye - PrevEye[pair]).sqrMagnitude > TeleportMetres * TeleportMetres) reason = ReasonJump;
            LastReason[pair] = reason;
            ReasonCounts[pair * ReasonCount + reason]++;

            *(Matrix4x4*)frame->nonJitteredVPRel = relativeVp;
            *(Matrix4x4*)frame->previousVPRel = reason == ReasonOk ? PrevVpRel[pair] : relativeVp;
            int matched = 0;
            fixed (int* prevIds = PrevIds[pair])
            fixed (float* prevMatrix = PrevMatrix[pair])
            {
                int prevCount = PrevCount[pair];
                int j = 0;
                for (int i = 0; i < count; i++)
                {
                    frame->hasPrev[i] = 0;
                    if (reason != ReasonOk) continue;
                    int id = frame->ids[i];
                    while (j < prevCount && prevIds[j] < id) j++;
                    if (j >= prevCount || prevIds[j] != id) continue;
                    Buffer.MemoryCopy(prevMatrix + j * 16, frame->prevRelMatrix + i * 16, 64, 64);
                    frame->hasPrev[i] = 1;
                    matched++;
                }

                // This render is the next one's previous (ids are ascending, like the frame's).
                for (int i = 0; i < count; i++) prevIds[i] = frame->ids[i];
                if (count > 0) Buffer.MemoryCopy(frame->relMatrix, prevMatrix, count * 64L, count * 64L);
            }

            PrevCount[pair] = count;
            PrevValid[pair] = count > 0;
            PrevVpRel[pair] = relativeVp;
            PrevEye[pair] = eye;
            PrevFrame[pair] = frameNumber;
            PrevCamera[pair] = cameraId;
            if (count == 0) return;
            Entries[pair] += count;
            EntriesWithPrev[pair] += matched;
            if (matched == count) FramesFull[pair]++;
            else if (matched > 0) FramesPartial[pair]++;
            else FramesNone[pair]++;
        }

        // camera.previousViewProjectionMatrix reads Camera+0x5D8, the _PreviousVP the motion-vector pass of this render will use; it must equal the float-world
        // form of the previous render of this camera (GPU projection of nonJitteredProjectionMatrix times worldToCameraMatrix) or the form above is wrong.
        private static void CheckForm(int pair, Camera camera)
        {
            Matrix4x4 engine = camera.previousViewProjectionMatrix;
            Matrix4x4 mine = FormVp[pair];
            float difference = 0f, scale = 0f;
            for (int r = 0; r < 4; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    float d = Math.Abs(engine[r, c] - mine[r, c]);
                    if (!(d <= difference)) difference = float.IsNaN(d) ? float.MaxValue : d;
                    float m = Math.Abs(engine[r, c]);
                    if (m > scale) scale = m;
                }
            }

            FormSamples[pair]++;
            FormLast[pair] = difference;
            FormScale[pair] = scale;
            if (difference > FormMax[pair]) FormMax[pair] = difference;
            if (difference > FormTolerance * Math.Max(scale, 1f)) FormBad[pair]++;
        }

        internal static void Write(StringBuilder sb, Shared* s)
        {
            sb.AppendLine();
            sb.AppendLine("-- motion vectors (contract v6; frame flag 32 \"swap motion vectors\")");
            sb.Append("flag in the published frames: ").Append((CurrentFlags & FlagMotionVectors) != 0 ? "on" : "off (add 32 to CameraRelative / Flags: configs written before v6 keep their value)").AppendLine();
            sb.Append("native: swapsMotion=").Append(Interlocked.Read(ref s->swapsMotion)).Append(" (optic frames ").Append(Interlocked.Read(ref s->swapsMotionOptic))
                .Append("), skippedMotionVectors=").Append(Interlocked.Read(ref s->skippedMotionVectors)).Append(" (MV draws of table renderers not swapped): no frame match ")
                .Append(Interlocked.Read(ref s->motionNoFrame)).Append(", no previous ").Append(Interlocked.Read(ref s->motionNoPrev)).Append(", flag off ")
                .Append(Interlocked.Read(ref s->motionFlagOff)).Append(", guards failed ").Append(Interlocked.Read(ref s->motionGuard)).Append(", the rest is skippedBusy ")
                .Append(Interlocked.Read(ref s->skippedBusy)).Append(" / viewRestoreFailures ").Append(Interlocked.Read(ref s->viewRestoreFailures)).AppendLine(" (shared with the other passes)");
            for (int p = 0; p < Pairs; p++)
            {
                sb.Append(PairNames[p]).Append(": renders ").Append(Renders[p]).Append(", frames with entries: all have a previous ").Append(FramesFull[p]).Append(", some ").Append(FramesPartial[p])
                    .Append(", none ").Append(FramesNone[p]).Append("; entries with previous ").Append(EntriesWithPrev[p]).Append(" / ").Append(Entries[p]).Append(" (").Append(V4.Percent(EntriesWithPrev[p], Entries[p])).Append(")");
                for (int r = 1; r < ReasonCount; r++)
                {
                    long n = ReasonCounts[p * ReasonCount + r];
                    if (n > 0) sb.Append("; ").Append(ReasonNames[r]).Append(": ").Append(n);
                }

                sb.AppendLine(LastReason[p] >= 0 ? " (last render: " + ReasonNames[LastReason[p]] + ")" : string.Empty);
                sb.Append("  harvested two renders after publish: entries with previous ").Append(HarvestEntries[p]).Append(", with a swapped MV draw ").Append(HarvestSwapped[p])
                    .Append(" (").Append(V4.Percent(HarvestSwapped[p], HarvestEntries[p])).Append("), MV draws ").Append(HarvestDraws[p]).AppendLine();
                sb.Append("  VP form check (camera.previousViewProjectionMatrix vs the previous render's GL.GetGPUProjectionMatrix(nonJitteredProjectionMatrix, true) * worldToCameraMatrix): ")
                    .Append(FormSamples[p]).Append(" samples, max deviation ").Append(FormMax[p].ToString("G4", Inv)).Append(", last ").Append(FormLast[p].ToString("G4", Inv))
                    .Append(" (largest element ").Append(FormScale[p].ToString("F2", Inv)).Append("), beyond ").Append((FormTolerance * 100).ToString("F1", Inv)).Append(" % of it: ")
                    .Append(FormBad[p]).AppendLine(FormBad[p] > 0 ? " (the form is wrong or the engine's previous VP is not the previous render's)" : string.Empty);
            }
        }
    }
}
