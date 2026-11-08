using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Comfort.Common;
using EFT;
using EFT.Animations;
using HarmonyLib;
using UnityEngine;

namespace FuckTheseOptics;

// Computes the local first-person player's weapon and camera pose without float world-position round trips.
//
// Finding (physics-20261106-132032, camera about 600 m from the origin, one float world ulp is 61 um): the remaining visible scope
// and gun jumps come from EFT gameplay code that reads a local pose as a float WORLD position, computes, and writes it back as a
// world position, which snaps the local position of Weapon_root_anim and Cam by one ulp. Vanilla and the camera-relative spike
// both show them. This class patches the writers (EFT 0.16.9.40743, Assembly-CSharp, Mono) for the local first-person MainPlayer
// only; every other player, and the local player outside first person, runs vanilla.
//
// 1. ProceduralWeaponAnimation.ApplyComplexRotation (0600B819) turns Weapon_root_anim about world pivots (DeferredRotateWithCustomOrder
//    0600B817, DeferredRotate 0600B818, ApplyAimingAlignment 0600B81A) in float world space and ends in SetPositionAndRotation.
// 2. ProceduralWeaponAnimation.AvoidObstacles (0600B81D) rotates the same transform about a world pivot (wall pullback only).
// 3. ProceduralWeaponAnimation.CalculateCameraPosition (0600B825) derives the ADS camera target from float world positions of the
//    scope bone and the aim-plane transforms.
// 4. PlayerBones.ShiftWeaponRoot (060035A7) writes Weapon_Root_Anim as SetPositionAndRotation(Lerp(own world position, ...)), which
//    re-quantises the local pose even when the blend factor is 0.
//
// Frame shift instead of a rewrite. All the arithmetic in 1 to 3 is translation-invariant: positions only enter as differences
// from a pivot, as rotated offsets, or through an inverse TRS. So the patched methods keep running the vanilla code, but every
// world position they read is returned relative to a nearby origin (the parent of the transform they write, called the frame), and
// the one world write goes through the frame's local space. Values stay a few metres in size, and the relative positions are
// composed from the local TRS chain in double (TryPointInFrame), so no float world position is involved. A skipping prefix that
// reproduces the methods would need about twenty private fields of PWA and its own copy of the vanilla branches; redirecting the
// few world accessors is exact by construction. Harmony transpilers replace Transform.get_position, TransformPoint,
// InverseTransformPoint, SetPositionAndRotation and TransformTools.RotateAround calls in the four methods (each expected a fixed
// number of times; any other count throws and nothing stays patched). The helpers return the vanilla value unless a prefix has
// activated the frame for this call, so the other callers of the shared methods (ApplySimpleRotation, third person) are unchanged.
// Rotations stay world quaternions: their precision is fine.
//
// ShiftWeaponRoot cannot be redirected the same way (every other statement mixes world reads), so a prefix remembers the local
// position and a postfix replaces the position the vanilla write left: the remembered position when the blend factor is 0 (the
// write is an identity), otherwise the lerp towards the third-person target computed in the parent's local space. Branches that
// are not that write (left stance, not first person) are not touched.
//
// Failure: every target is resolved up front (a miss patches nothing). An exception in a patch is logged once and latches the
// feature to vanilla until restart; a hierarchy the local chain cannot cover (different roots, a zero scale) falls back to the
// vanilla float computation for that value, counted in the report.
internal static class PrecisePoseMath
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private const int PatchComplex = 0;
    private const int PatchAvoid = 1;
    private const int PatchCamera = 2;
    private const int PatchCount = 3;
    private const float MinScale = 1e-6f;

    private static Harmony _harmony;
    private static bool _failed;
    private static string _failure;

    private static MethodInfo _getPosition, _getRotation, _transformPoint, _inverseTransformPoint, _setPositionAndRotation, _matrixTrs, _rotateAround;
    private static MethodInfo _shiftedPosition, _shiftedTransformPoint, _shiftedSetPose, _shiftedRotateAround, _pointInParent;
    private static AccessTools.FieldRef<PlayerBones, Vector3> _targetLsInAimRef;
    private static AccessTools.FieldRef<ProceduralWeaponAnimation, Vector3> _temporaryPositionRef;

    // Non-null only while a patched method runs for the local first-person player (main thread only).
    private static Transform _shiftFrame;
    private static ProceduralWeaponAnimation _shiftOwner;
    private static int _activePatch;

    // World view for other mods' patches (see OpenWorldView). Open only between our First and Last prefix (or postfix) of one
    // inner call, never nested: ApplyAimingAlignment's own bracket closes before its body calls DeferredRotate.
    private static bool _viewOpen;
    private static bool _viewHasPivot;
    private static ProceduralWeaponAnimation _viewOwner;
    private static Vector3 _viewOrigin, _viewSavedPosition, _viewWrittenPosition, _viewSavedPivot, _viewWrittenPivot;

    // ShiftWeaponRoot prefix to postfix hand-over.
    private static bool _shiftPending;
    private static Vector3 _shiftOwnLocal;

    // Counters since the last report. Deviations are squared lengths in the frame's local units.
    private static int _windowStartFrame;
    private static readonly int[] Calls = new int[PatchCount];
    private static readonly int[] ChainFallbacks = new int[PatchCount];
    private static readonly float[] MaxFinalWriteSq = new float[PatchCount];
    private static int _scopeBoneReads, _scopeBoneFallbacks;
    private static float _maxScopeBoneSq;
    private static int _shiftCalls, _shiftIdentity, _shiftLerped, _shiftFallbacks;
    private static float _maxShiftSq;
    private static int _worldViews, _foreignWrites;

    // One point in double, to compose the local TRS chain without float rounding.
    private struct Point
    {
        public double X, Y, Z;
    }

    // Resolves every target and patches. Throws on any miss with nothing patched (Plugin.TryStart logs it; vanilla keeps running).
    internal static void Install(string harmonyId)
    {
        if (_harmony != null) return;

        // Resolve every target first; any miss means vanilla behaviour (nothing is patched).
        MethodInfo complexRotation = Require(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.ApplyComplexRotation), new[] { typeof(float) });
        MethodInfo aimingAlignment = Require(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.ApplyAimingAlignment), new[] { typeof(float) });
        MethodInfo deferredRotateCustom = Require(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.DeferredRotateWithCustomOrder), new[] { typeof(Transform), typeof(Vector3), typeof(Vector3) });
        MethodInfo deferredRotate = Require(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.DeferredRotate), new[] { typeof(Transform), typeof(Vector3), typeof(Vector3) });
        MethodInfo avoidObstacles = Require(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.AvoidObstacles), Type.EmptyTypes);
        MethodInfo cameraPosition = Require(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.CalculateCameraPosition), Type.EmptyTypes);
        MethodInfo shiftWeaponRoot = Require(typeof(PlayerBones), nameof(PlayerBones.ShiftWeaponRoot), new[]
        {
            typeof(float), typeof(EPointOfView), typeof(float), typeof(bool), typeof(float), typeof(float),
            typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool)
        });

        RequireField(typeof(PlayerBones), "_targetLSInAimPosition", typeof(Vector3));
        RequireField(typeof(ProceduralWeaponAnimation), "_temporaryPosition", typeof(Vector3));

        _getPosition = RequireGetter(typeof(Transform), nameof(Transform.position));
        _getRotation = RequireGetter(typeof(Transform), nameof(Transform.rotation));
        _transformPoint = Require(typeof(Transform), nameof(Transform.TransformPoint), new[] { typeof(Vector3) });
        _inverseTransformPoint = Require(typeof(Transform), nameof(Transform.InverseTransformPoint), new[] { typeof(Vector3) });
        _setPositionAndRotation = Require(typeof(Transform), nameof(Transform.SetPositionAndRotation), new[] { typeof(Vector3), typeof(Quaternion) });
        _matrixTrs = Require(typeof(Matrix4x4), nameof(Matrix4x4.TRS), new[] { typeof(Vector3), typeof(Quaternion), typeof(Vector3) });
        _rotateAround = Require(typeof(TransformTools), nameof(TransformTools.RotateAround), new[] { typeof(Transform), typeof(Vector3), typeof(Vector3) });
        _shiftedPosition = Require(typeof(PrecisePoseMath), nameof(ShiftedPosition), new[] { typeof(Transform) });
        _shiftedTransformPoint = Require(typeof(PrecisePoseMath), nameof(ShiftedTransformPoint), new[] { typeof(Transform), typeof(Vector3) });
        _shiftedSetPose = Require(typeof(PrecisePoseMath), nameof(ShiftedSetPose), new[] { typeof(Transform), typeof(Vector3), typeof(Quaternion) });
        _shiftedRotateAround = Require(typeof(PrecisePoseMath), nameof(ShiftedRotateAround), new[] { typeof(Transform), typeof(Vector3), typeof(Vector3) });
        _pointInParent = Require(typeof(PrecisePoseMath), nameof(PointInParent), new[] { typeof(Transform), typeof(Transform) });

        _targetLsInAimRef = AccessTools.FieldRefAccess<PlayerBones, Vector3>("_targetLSInAimPosition");
        _temporaryPositionRef = AccessTools.FieldRefAccess<ProceduralWeaponAnimation, Vector3>("_temporaryPosition");
        _failed = false;
        _failure = null;
        _shiftFrame = null;
        _shiftOwner = null;
        _viewOpen = false;
        _viewOwner = null;
        _shiftPending = false;
        ResetWindow();

        var instance = new Harmony(harmonyId);
        var leave = new HarmonyMethod(typeof(PrecisePoseMath), nameof(LeaveFrame));
        try
        {
            instance.Patch(complexRotation,
                prefix: new HarmonyMethod(typeof(PrecisePoseMath), nameof(ComplexRotationPrefix)),
                postfix: new HarmonyMethod(typeof(PrecisePoseMath), nameof(ComplexRotationPostfix)) { priority = Priority.First },
                transpiler: new HarmonyMethod(typeof(PrecisePoseMath), nameof(ComplexRotationTranspiler)),
                finalizer: leave,
                ilmanipulator: null);
            instance.Patch(aimingAlignment, transpiler: new HarmonyMethod(typeof(PrecisePoseMath), nameof(AimingAlignmentTranspiler)));
            PatchWorldView(instance, aimingAlignment, nameof(OpenWorldView), nameof(CloseWorldView));
            PatchWorldView(instance, deferredRotateCustom, nameof(OpenWorldViewWithPivot), nameof(CloseWorldViewWithPivot));
            PatchWorldView(instance, deferredRotate, nameof(OpenWorldViewWithPivot), nameof(CloseWorldViewWithPivot));
            instance.Patch(avoidObstacles,
                prefix: new HarmonyMethod(typeof(PrecisePoseMath), nameof(AvoidObstaclesPrefix)),
                transpiler: new HarmonyMethod(typeof(PrecisePoseMath), nameof(AvoidObstaclesTranspiler)),
                finalizer: leave);
            instance.Patch(cameraPosition,
                prefix: new HarmonyMethod(typeof(PrecisePoseMath), nameof(CameraPositionPrefix)),
                transpiler: new HarmonyMethod(typeof(PrecisePoseMath), nameof(CameraPositionTranspiler)),
                finalizer: leave);
            instance.Patch(shiftWeaponRoot,
                prefix: new HarmonyMethod(typeof(PrecisePoseMath), nameof(ShiftWeaponRootPrefix)),
                postfix: new HarmonyMethod(typeof(PrecisePoseMath), nameof(ShiftWeaponRootPostfix)));
        }
        catch
        {
            instance.UnpatchSelf();
            throw;
        }

        _harmony = instance;
        Plugin.LogDebug("Precise pose math installed (setting " + (Settings.PrecisePoseMathEnabled.Value ? "on" : "off") + ").");
    }

    // Removes this class's patches: its Harmony id is its own.
    internal static void Uninstall()
    {
        var instance = _harmony;
        _harmony = null;
        _shiftFrame = null;
        _shiftOwner = null;
        _viewOpen = false;
        _viewOwner = null;
        _shiftPending = false;
        if (instance == null) return;
        try { instance.UnpatchSelf(); }
        catch (Exception error) { Plugin.Log?.LogWarning("Precise pose math unpatch failed: " + error.Message); }
    }

    private static MethodInfo Require(Type type, string name, Type[] parameters)
    {
        MethodInfo method = AccessTools.Method(type, name, parameters);
        if (method == null)
            throw new MissingMethodException(type.FullName + "." + name + "(" + string.Join(", ", Array.ConvertAll(parameters, p => p.Name)) + ") not found");
        return method;
    }

    private static MethodInfo RequireGetter(Type type, string property)
    {
        MethodInfo method = AccessTools.PropertyGetter(type, property);
        if (method == null)
            throw new MissingMethodException(type.FullName + ".get_" + property + " not found");
        return method;
    }

    private static void RequireField(Type type, string name, Type fieldType)
    {
        FieldInfo field = AccessTools.Field(type, name);
        if (field == null)
            throw new MissingFieldException(type.FullName + "." + name + " (" + fieldType.Name + ") not found");
        if (field.FieldType != fieldType)
            throw new MissingFieldException(type.FullName + "." + name + " is " + field.FieldType + ", expected " + fieldType);
    }

    // Brackets `method` so that other mods' prefixes and postfixes see world positions: `open` runs first, `close` last, and a
    // finalizer closes a bracket that a skipped or throwing patch left open.
    private static void PatchWorldView(Harmony instance, MethodInfo method, string open, string close)
    {
        instance.Patch(method,
            prefix: new HarmonyMethod(typeof(PrecisePoseMath), open) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(PrecisePoseMath), open) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(PrecisePoseMath), nameof(WorldViewFinalizer)));
        instance.Patch(method,
            prefix: new HarmonyMethod(typeof(PrecisePoseMath), close) { priority = Priority.Last },
            postfix: new HarmonyMethod(typeof(PrecisePoseMath), close) { priority = Priority.Last });
    }

    private static void Fail(string where, Exception error)
    {
        if (_failed) return;
        _failed = true;
        _failure = where + ": " + error.Message;
        Plugin.Log?.LogWarning("Precise pose math: " + where + " failed, falling back to vanilla (logged once): " + error);
    }

    private static void ResetWindow()
    {
        _windowStartFrame = Time.frameCount;
        Array.Clear(Calls, 0, PatchCount);
        Array.Clear(ChainFallbacks, 0, PatchCount);
        Array.Clear(MaxFinalWriteSq, 0, PatchCount);
        _scopeBoneReads = _scopeBoneFallbacks = 0;
        _maxScopeBoneSq = 0f;
        _shiftCalls = _shiftIdentity = _shiftLerped = _shiftFallbacks = 0;
        _maxShiftSq = 0f;
        _worldViews = _foreignWrites = 0;
    }

    // ---- transpilers ------------------------------------------------------------------------------------------------------

    private static bool IsCall(CodeInstruction instruction, MethodInfo method)
    {
        if (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) return false;
        return instruction.operand is MethodInfo called
            && (called == method || (called.MetadataToken == method.MetadataToken && called.Module == method.Module));
    }

    // Retargets every call to `from` to the static helper `to` (same stack shape: the instance becomes the first argument).
    private static void Redirect(List<CodeInstruction> code, MethodInfo from, MethodInfo to, int expected, string where)
    {
        int count = 0;
        foreach (CodeInstruction instruction in code)
        {
            if (!IsCall(instruction, from)) continue;
            instruction.opcode = OpCodes.Call;
            instruction.operand = to;
            count++;
        }

        if (count != expected)
            throw new InvalidOperationException(where + ": expected " + expected + " call(s) to " + from.DeclaringType.Name + "." + from.Name + ", found " + count);
    }

    private static IEnumerable<CodeInstruction> ComplexRotationTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        const string where = "ApplyComplexRotation";
        Redirect(code, _transformPoint, _shiftedTransformPoint, 1, where);
        Redirect(code, _getPosition, _shiftedPosition, 1, where);
        Redirect(code, _setPositionAndRotation, _shiftedSetPose, 1, where);
        return code;
    }

    private static IEnumerable<CodeInstruction> AimingAlignmentTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        Redirect(code, _getPosition, _shiftedPosition, 1, "ApplyAimingAlignment");
        return code;
    }

    private static IEnumerable<CodeInstruction> AvoidObstaclesTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        const string where = "AvoidObstacles";
        Redirect(code, _transformPoint, _shiftedTransformPoint, 1, where);
        Redirect(code, _rotateAround, _shiftedRotateAround, 1, where);
        return code;
    }

    // `parent.InverseTransformPoint(CurrentScope.Bone.position)` becomes PointInParent(parent, CurrentScope.Bone) (the get_position
    // before it turns into a nop, so the stack holds the two transforms). The two Matrix4x4.TRS(transform.position, transform.rotation,
    // Scale) of the aim-plane depth read their positions through ShiftedPosition.
    private static IEnumerable<CodeInstruction> CameraPositionTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        const string where = "CalculateCameraPosition";
        int boneReads = 0;
        int matrices = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (IsCall(code[i], _inverseTransformPoint))
            {
                if (i == 0 || !IsCall(code[i - 1], _getPosition))
                    throw new InvalidOperationException(where + ": InverseTransformPoint is not preceded by Transform.get_position");
                code[i - 1].opcode = OpCodes.Nop;
                code[i - 1].operand = null;
                code[i].opcode = OpCodes.Call;
                code[i].operand = _pointInParent;
                boneReads++;
            }
            else if (IsCall(code[i], _matrixTrs))
            {
                if (i < 5 || !IsCall(code[i - 5], _getPosition) || !IsCall(code[i - 3], _getRotation))
                    throw new InvalidOperationException(where + ": Matrix4x4.TRS is not fed by Transform.position / Transform.rotation");
                code[i - 5].opcode = OpCodes.Call;
                code[i - 5].operand = _shiftedPosition;
                matrices++;
            }
        }

        if (boneReads != 1 || matrices != 2)
            throw new InvalidOperationException(where + ": expected 1 InverseTransformPoint and 2 Matrix4x4.TRS, found " + boneReads + " and " + matrices);
        return code;
    }

    // ---- frame activation -------------------------------------------------------------------------------------------------

    private static void ComplexRotationPrefix(ProceduralWeaponAnimation __instance) => Enter(__instance, PatchComplex, false);

    private static void AvoidObstaclesPrefix(ProceduralWeaponAnimation __instance) => Enter(__instance, PatchAvoid, false);

    private static void CameraPositionPrefix(ProceduralWeaponAnimation __instance) => Enter(__instance, PatchCamera, true);

    // The patched method may throw; the frame must not outlive it.
    private static Exception LeaveFrame(Exception __exception)
    {
        _shiftFrame = null;
        _shiftOwner = null;
        _viewOpen = false;
        _viewOwner = null;
        return __exception;
    }

    // Hands _temporaryPosition back in world space before any other mod's postfix on ApplyComplexRotation. Vanilla never reads it
    // again before writing it (ApplySimpleRotation writes it first), so this only matters for other mods.
    private static void ComplexRotationPostfix(ProceduralWeaponAnimation __instance)
    {
        Transform frame = _shiftFrame;
        if (frame is null || _activePatch != PatchComplex || !ReferenceEquals(__instance, _shiftOwner)) return;
        try
        {
            _temporaryPositionRef(__instance) += frame.position;
        }
        catch (Exception error)
        {
            Fail("ApplyComplexRotation world hand-back", error);
        }
    }

    // ---- world view for other mods ----------------------------------------------------------------------------------------

    // Inside ApplyComplexRotation, PWA._temporaryPosition and the worldPivot argument of DeferredRotateWithCustomOrder /
    // DeferredRotate hold positions relative to the frame. Other mods patch those inner methods and read them as world positions
    // (Stance-Overhaul: PreRecoilPosePatch, PostRecoilPosePatch), then mix them with real world positions. Our First prefix
    // (postfix) writes the world values, our Last prefix (postfix) puts the saved relative values back exactly, so the vanilla
    // body and our math never see the float world value. A value another mod changed in between is taken over through the frame.
    private static void OpenWorldView(ProceduralWeaponAnimation __instance)
    {
        Vector3 none = default;
        Open(__instance, ref none, false);
    }

    private static void OpenWorldViewWithPivot(ProceduralWeaponAnimation __instance, ref Vector3 worldPivot) => Open(__instance, ref worldPivot, true);

    private static void CloseWorldView()
    {
        Vector3 none = default;
        Close(ref none);
    }

    private static void CloseWorldViewWithPivot(ref Vector3 worldPivot) => Close(ref worldPivot);

    // Restores the field if a skipped or throwing patch left the bracket open (the argument no longer matters then).
    private static Exception WorldViewFinalizer(Exception __exception)
    {
        CloseWorldView();
        return __exception;
    }

    private static void Open(ProceduralWeaponAnimation pwa, ref Vector3 pivot, bool hasPivot)
    {
        if (_viewOpen) CloseWorldView();
        Transform frame = _shiftFrame;
        if (frame is null || _activePatch != PatchComplex || !ReferenceEquals(pwa, _shiftOwner)) return;
        try
        {
            // Everything that can throw comes before the first write.
            Vector3 origin = frame.position;
            ref Vector3 field = ref _temporaryPositionRef(pwa);
            _viewOrigin = origin;
            _viewOwner = pwa;
            _viewHasPivot = hasPivot;
            _viewSavedPosition = field;
            _viewWrittenPosition = field + origin;
            field = _viewWrittenPosition;
            if (hasPivot)
            {
                _viewSavedPivot = pivot;
                _viewWrittenPivot = pivot + origin;
                pivot = _viewWrittenPivot;
            }
            _viewOpen = true;
            _worldViews++;
        }
        catch (Exception error)
        {
            Fail("world view", error);
        }
    }

    private static void Close(ref Vector3 pivot)
    {
        if (!_viewOpen) return;
        _viewOpen = false;
        ref Vector3 field = ref _temporaryPositionRef(_viewOwner);
        field = Restore(field, _viewWrittenPosition, _viewSavedPosition);
        if (_viewHasPivot) pivot = Restore(pivot, _viewWrittenPivot, _viewSavedPivot);
        _viewOwner = null;
    }

    // Exact comparison (Vector3.Equals, not the tolerant ==): any change by another mod is taken over.
    private static Vector3 Restore(Vector3 current, Vector3 written, Vector3 saved)
    {
        if (current.Equals(written)) return saved;
        _foreignWrites++;
        return current - _viewOrigin;
    }

    // True when the local main player owns pwa; observed and spectated players always run vanilla.
    private static bool OwnedByMainPlayer(ProceduralWeaponAnimation pwa)
    {
        if (!Singleton<GameWorld>.Instantiated) return false;
        GameWorld world = Singleton<GameWorld>.Instance;
        if (world == null) return false;
        Player main = world.MainPlayer;
        return main != null && ReferenceEquals(main.ProceduralWeaponAnimation, pwa);
    }

    // The frame is the parent of the transform the method writes: Weapon_root_anim's for the weapon methods, Weapon_root's for the
    // camera target (the transform vanilla converts the scope bone into).
    private static void Enter(ProceduralWeaponAnimation pwa, int patch, bool cameraFrame)
    {
        _shiftFrame = null;
        _shiftOwner = null;
        if (_failed || !Settings.PrecisePoseMathEnabled.Value) return;
        try
        {
            if (pwa.PointOfView != EPointOfView.FirstPerson) return;
            if (!OwnedByMainPlayer(pwa)) return;
            PlayerSpring hands = pwa.HandsContainer;
            if (hands == null) return;
            Transform anchor = cameraFrame ? hands.WeaponRoot : hands.WeaponRootAnim;
            if (anchor == null) return;
            Transform frame = anchor.parent;
            if (frame == null || !HasInvertibleScale(frame)) return;
            _shiftFrame = frame;
            _shiftOwner = pwa;
            _activePatch = patch;
            Calls[patch]++;
        }
        catch (Exception error)
        {
            _shiftFrame = null;
            Fail("frame activation", error);
        }
    }

    private static bool HasInvertibleScale(Transform transform)
    {
        Vector3 scale = transform.lossyScale;
        return Mathf.Abs(scale.x) > MinScale && Mathf.Abs(scale.y) > MinScale && Mathf.Abs(scale.z) > MinScale;
    }

    // ---- helpers the patched IL calls -------------------------------------------------------------------------------------

    // Replaces Transform.position: the position relative to the active frame's origin, in world axes.
    internal static Vector3 ShiftedPosition(Transform transform)
    {
        Transform frame = _shiftFrame;
        return frame is null ? transform.position : Relative(frame, transform, Vector3.zero);
    }

    // Replaces Transform.TransformPoint(Vector3).
    internal static Vector3 ShiftedTransformPoint(Transform transform, Vector3 point)
    {
        Transform frame = _shiftFrame;
        return frame is null ? transform.TransformPoint(point) : Relative(frame, transform, point);
    }

    // Replaces Transform.SetPositionAndRotation(Vector3, Quaternion) on a child of the frame: the position is relative to the frame's
    // origin, so it goes straight into the frame's local space.
    internal static void ShiftedSetPose(Transform transform, Vector3 position, Quaternion rotation)
    {
        Transform frame = _shiftFrame;
        if (frame is null)
        {
            transform.SetPositionAndRotation(position, rotation);
            return;
        }

        try
        {
            Vector3 local = frame.InverseTransformVector(position);
            transform.rotation = rotation;
            transform.localPosition = local;

            // What the vanilla write alone would have done to this local position (world round trip), as a lower bound of the
            // deviation; the vanilla reads add more.
            Vector3 requantised = frame.InverseTransformPoint(frame.TransformPoint(local));
            float squared = (requantised - local).sqrMagnitude;
            if (squared > MaxFinalWriteSq[_activePatch]) MaxFinalWriteSq[_activePatch] = squared;
        }
        catch (Exception error)
        {
            Fail("local pose write", error);
            transform.SetPositionAndRotation(frame.position + position, rotation);
        }
    }

    // Replaces TransformTools.RotateAround(Transform, Vector3, Vector3) (06003833): the vanilla statements with the position read
    // and the pose write redirected.
    internal static void ShiftedRotateAround(Transform transform, Vector3 center, Vector3 eulerRotation)
    {
        if (_shiftFrame is null)
        {
            TransformTools.RotateAround(transform, center, eulerRotation);
            return;
        }

        Quaternion quaternion = Quaternion.Euler(transform.TransformDirection(eulerRotation));
        Vector3 vector = ShiftedPosition(transform) - center;
        vector = quaternion * vector;
        Quaternion rotation = transform.rotation;
        ShiftedSetPose(transform, center + vector, quaternion * rotation);
    }

    // Replaces parent.InverseTransformPoint(bone.position) in CalculateCameraPosition.
    internal static Vector3 PointInParent(Transform parent, Transform bone)
    {
        if (_shiftFrame is null) return parent.InverseTransformPoint(bone.position);
        try
        {
            if (TryPointInFrame(parent, bone, Vector3.zero, out Vector3 local))
            {
                _scopeBoneReads++;
                float squared = (parent.InverseTransformPoint(bone.position) - local).sqrMagnitude;
                if (squared > _maxScopeBoneSq) _maxScopeBoneSq = squared;
                return local;
            }
        }
        catch (Exception error)
        {
            Fail("scope bone position", error);
        }

        _scopeBoneFallbacks++;
        return parent.InverseTransformPoint(bone.position);
    }

    // The world-axes offset of `point` (given in `node`'s space) from the frame's origin. The fallback keeps the shift, so the
    // values of one patched call stay consistent with each other.
    private static Vector3 Relative(Transform frame, Transform node, Vector3 point)
    {
        try
        {
            if (TryPointInFrame(frame, node, point, out Vector3 local)) return frame.TransformVector(local);
            ChainFallbacks[_activePatch]++;
        }
        catch (Exception error)
        {
            Fail("relative position", error);
        }

        return node.TransformPoint(point) - frame.position;
    }

    // ---- local TRS chain in double ----------------------------------------------------------------------------------------

    // The coordinates, in `frame`'s local space (the space its children's localPosition lives in), of `point` given in `node`'s local
    // space. Walks up from `node` to the lowest common ancestor applying each node's TRS, then down to `frame` applying the inverse
    // TRS of each node. False when the two transforms share no root or a node on the way down has a zero scale.
    private static bool TryPointInFrame(Transform frame, Transform node, Vector3 point, out Vector3 result)
    {
        result = default;
        int frameDepth = Depth(frame);
        int nodeDepth = Depth(node);
        Transform a = frame;
        Transform b = node;
        for (int i = frameDepth; i > nodeDepth; i--) a = a.parent;
        for (int i = nodeDepth; i > frameDepth; i--) b = b.parent;
        while (a != b)
        {
            a = a.parent;
            b = b.parent;
            if (a == null || b == null) return false;
        }

        var p = new Point { X = point.x, Y = point.y, Z = point.z };
        for (Transform n = node; n != a; n = n.parent) Forward(n, ref p);
        if (!Descend(frame, a, ref p)) return false;
        result = new Vector3((float)p.X, (float)p.Y, (float)p.Z);
        return true;
    }

    private static int Depth(Transform transform)
    {
        int depth = 0;
        for (Transform t = transform.parent; t != null; t = t.parent) depth++;
        return depth;
    }

    // Applies the inverse TRS of every node from the common ancestor's child down to `frame`, outermost first.
    private static bool Descend(Transform frame, Transform ancestor, ref Point p)
    {
        if (frame == ancestor) return true;
        if (!Descend(frame.parent, ancestor, ref p)) return false;
        return Inverse(frame, ref p);
    }

    // node-local to parent-local: p = R * (S * p) + T.
    private static void Forward(Transform node, ref Point p)
    {
        Vector3 scale = node.localScale;
        p.X *= scale.x;
        p.Y *= scale.y;
        p.Z *= scale.z;
        Rotate(node.localRotation, ref p);
        Vector3 position = node.localPosition;
        p.X += position.x;
        p.Y += position.y;
        p.Z += position.z;
    }

    // parent-local to node-local: p = S^-1 * (R^-1 * (p - T)).
    private static bool Inverse(Transform node, ref Point p)
    {
        Vector3 scale = node.localScale;
        if (Mathf.Abs(scale.x) < MinScale || Mathf.Abs(scale.y) < MinScale || Mathf.Abs(scale.z) < MinScale) return false;
        Vector3 position = node.localPosition;
        p.X -= position.x;
        p.Y -= position.y;
        p.Z -= position.z;
        Quaternion rotation = node.localRotation;
        Rotate(new Quaternion(-rotation.x, -rotation.y, -rotation.z, rotation.w), ref p);
        p.X /= scale.x;
        p.Y /= scale.y;
        p.Z /= scale.z;
        return true;
    }

    // v' = v + w * t + q.xyz x t with t = 2 * q.xyz x v (unit quaternion).
    private static void Rotate(Quaternion q, ref Point v)
    {
        double qx = q.x, qy = q.y, qz = q.z, qw = q.w;
        double tx = 2.0 * (qy * v.Z - qz * v.Y);
        double ty = 2.0 * (qz * v.X - qx * v.Z);
        double tz = 2.0 * (qx * v.Y - qy * v.X);
        v.X += qw * tx + (qy * tz - qz * ty);
        v.Y += qw * ty + (qz * tx - qx * tz);
        v.Z += qw * tz + (qx * ty - qy * tx);
    }

    // ---- PlayerBones.ShiftWeaponRoot --------------------------------------------------------------------------------------

    // Remembers Weapon_Root_Anim's local position when the call will run the first-person blend branch (the one that ends in
    // SetPositionAndRotation). Left stance (curve >= 1 and not sprinting) and other points of view are not that branch.
    private static void ShiftWeaponRootPrefix(PlayerBones __instance, EPointOfView pv, float leftStanceCurveValue, bool inSprint)
    {
        _shiftPending = false;
        if (_failed || !Settings.PrecisePoseMathEnabled.Value) return;
        try
        {
            if (pv != EPointOfView.FirstPerson) return;
            if (leftStanceCurveValue >= 1f && !inSprint) return;
            Transform root = __instance.Weapon_Root_Anim;
            if (root == null) return;
            Player player = __instance.Player;
            if (player == null || !Singleton<GameWorld>.Instantiated) return;
            GameWorld world = Singleton<GameWorld>.Instance;
            if (world == null || !ReferenceEquals(world.MainPlayer, player)) return;
            _shiftOwnLocal = root.localPosition;
            _shiftPending = true;
        }
        catch (Exception error)
        {
            Fail("ShiftWeaponRoot prefix", error);
        }
    }

    // Vanilla wrote Lerp(own world position, third-person target, f) through world space. With f = 0 that is an identity that only
    // re-quantises the local position: put the remembered one back. With f > 0 the same lerp is done in the parent's local space
    // (a lerp commutes with the affine world-to-local map). The vanilla pose rotation and everything else stay as vanilla left them.
    private static void ShiftWeaponRootPostfix(PlayerBones __instance, float thirdPersonAuthority, float positionCacheValue,
        float leftStanceCurveValue, bool isAnimatedInteraction, bool isLeftHandUsing)
    {
        if (!_shiftPending) return;
        _shiftPending = false;
        if (_failed) return;
        try
        {
            _shiftCalls++;
            Transform root = __instance.Weapon_Root_Anim;
            float factor = positionCacheValue > 0f ? positionCacheValue
                : isAnimatedInteraction || isLeftHandUsing ? thirdPersonAuthority
                : Mathf.Max(leftStanceCurveValue, thirdPersonAuthority);
            Vector3 vanilla = root.localPosition;
            Vector3 precise;
            if (!(factor > 0f))
            {
                precise = _shiftOwnLocal;
                _shiftIdentity++;
            }
            else if (TryBlendTarget(__instance, root, _shiftOwnLocal, Mathf.Clamp01(factor), out precise))
            {
                _shiftLerped++;
            }
            else
            {
                _shiftFallbacks++;
                return;
            }

            root.localPosition = precise;
            // Vanilla stores the local position it just wrote for the left-stance aim blend.
            _targetLsInAimRef(__instance) = precise;
            float squared = (vanilla - precise).sqrMagnitude;
            if (squared > _maxShiftSq) _maxShiftSq = squared;
        }
        catch (Exception error)
        {
            Fail("ShiftWeaponRoot postfix", error);
        }
    }

    // lerp(own, Weapon_Root_Third.position + Weapon_Root_Third.rotation * Offset, factor) in the parent's local space.
    private static bool TryBlendTarget(PlayerBones bones, Transform root, Vector3 own, float factor, out Vector3 result)
    {
        result = default;
        Transform third = bones.Weapon_Root_Third;
        Transform parent = root.parent;
        if (third == null || parent == null || !HasInvertibleScale(parent)) return false;
        if (!TryPointInFrame(parent, third, Vector3.zero, out Vector3 origin)) return false;
        Vector3 target = origin + parent.InverseTransformVector(third.rotation * bones.Offset);
        result = own + (target - own) * factor;
        return true;
    }

    // ---- report -----------------------------------------------------------------------------------------------------------

    internal static void Write(StringBuilder sb)
    {
        if (_harmony == null)
        {
            sb.AppendLine("Precise pose math is not installed.");
            return;
        }

        sb.Append("setting: ").AppendLine(Settings.PrecisePoseMathEnabled.Value ? "on" : "off");
        if (_failed) sb.Append("DISABLED after failure: ").AppendLine(_failure);
        sb.Append("window: ").Append(Time.frameCount - _windowStartFrame).AppendLine(" frames");
        sb.AppendLine("calls = local first-person calls run through the frame shift; chain fallbacks = values taken from float world positions because the local chain could not cover them; max = largest position change in um (local units) between vanilla and this path since the last report");
        WritePatch(sb, "PWA.ApplyComplexRotation 0600B819 (with ApplyAimingAlignment 0600B81A)", PatchComplex);
        WritePatch(sb, "PWA.AvoidObstacles 0600B81D (wall pullback only)", PatchAvoid);
        sb.Append("PWA.CalculateCameraPosition 0600B825: calls ").Append(Calls[PatchCamera])
            .Append(", chain fallbacks ").Append(ChainFallbacks[PatchCamera])
            .Append(", scope bone reads while aiming ").Append(_scopeBoneReads)
            .Append(", scope bone fallbacks to vanilla ").Append(_scopeBoneFallbacks)
            .Append(", max |vanilla - local chain| for the scope bone ").Append(Micrometres(_maxScopeBoneSq)).AppendLine(" um");
        sb.Append("PlayerBones.ShiftWeaponRoot 060035A7: first-person blend calls ").Append(_shiftCalls)
            .Append(", identity writes undone (factor 0): ").Append(_shiftIdentity)
            .Append(", lerps done in local space: ").Append(_shiftLerped)
            .Append(", left as vanilla (hierarchy not covered): ").Append(_shiftFallbacks)
            .Append(", max |vanilla write - ours|: ").Append(Micrometres(_maxShiftSq)).AppendLine(" um");
        sb.Append("World view for other mods' patches (DeferredRotateWithCustomOrder / DeferredRotate / ApplyAimingAlignment): brackets ")
            .Append(_worldViews).Append(", values changed by another mod and taken over: ").Append(_foreignWrites).AppendLine();
        ResetWindow();
    }

    private static void WritePatch(StringBuilder sb, string name, int patch)
    {
        sb.Append(name).Append(": calls ").Append(Calls[patch])
            .Append(", chain fallbacks ").Append(ChainFallbacks[patch])
            .Append(", max final-write requantisation (lower bound) ").Append(Micrometres(MaxFinalWriteSq[patch])).AppendLine(" um");
    }

    private static string Micrometres(float squaredLength) => (Mathf.Sqrt(squaredLength) * 1e6f).ToString("F1", Inv);
}
