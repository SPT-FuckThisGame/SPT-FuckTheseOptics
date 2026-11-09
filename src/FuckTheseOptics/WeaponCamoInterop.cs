using System;
using System.Linq.Expressions;
using System.Reflection;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace FuckTheseOptics;

// Soft interop with 7Bpencil.WeaponCamoAndStickers 1.19.0 (plugin GUID 7Bpencil.WeaponCamoAndStickers, no compile-time reference):
// draws that mod's camo and sticker decals on the local first-person weapon camera-relative.
//
// The mod paints deferred decals: every Camera.onPreRender it re-records a BeforeLighting command buffer and calls
// buffer.DrawMesh(Cube, decalLocalToWorld * Translate(0, -0.5, 0), DecalMaterial) with float WORLD matrices. Its shader rebuilds
// the position from depth with unity_CameraToWorld and maps it into decal space with unity_WorldToObject, both large-magnitude
// float matrices. The viewmodel itself is drawn camera-relative (ViewmodelCameraRelative), so far from the map origin the decals
// jitter against the weapon by about one float world ulp (30 to 60 um). This class draws them with the same camera-relative
// frame: the model matrix comes from ViewmodelCameraRelative.TryGetCameraRelative (composed in double from the weapon chain), the
// view matrix has its translation zeroed, and unity_CameraToWorld is overridden inside the command buffer with the matching
// rotation-only camera matrix. In a camera command buffer SetViewProjectionMatrices updates unity_MatrixV / unity_MatrixInvV but
// not unity_CameraToWorld; SetGlobalMatrix("unity_CameraToWorld") inside the buffer does override it for the following draws of
// that camera render (verified in the Unity 2022.3.43f1 recomp editor, 2026-11-08).
//
// Patch points (EFT 0.16.9.40743, camo mod 1.19.0, SevenBoldPencil.WeaponCamoAndStickers.DecalRenderer):
//   DrawDecals(Camera, CommandBuffer)                   prefix + postfix: bracket one recording; the matrix state is restored at its end.
//   DrawDecal(Decal, CommandBuffer)                     skipping prefix: replaces the world-space draw by the camera-relative one.
//   DrawDecalMirrored(Decal, bool, CommandBuffer)       skipping prefix: same, with the mod's own mirroring of the local pose.
// Only the FPS camera and the optic camera are handled, and only for decals below the local player's weapon root (the query
// refuses everything else). Other players, dropped items and preview cameras keep the original draw.
//
// Failure: an exception in a patch is logged once and latches the feature off until restart (the original code then runs).
internal static class WeaponCamoInterop
{
    private const string Namespace = "SevenBoldPencil.WeaponCamoAndStickers.";

    private delegate void MirrorLeftRightFunc(ref Vector3 localPosition, ref Quaternion localRotation, ref Vector3 localScale, bool flipHorizontally);

    // The decal cube is placed by its face, not its centre (same offset as the camo mod).
    private static readonly Matrix4x4 FaceOffset = Matrix4x4.Translate(new Vector3(0f, -0.5f, 0f));
    private static readonly int CameraToWorldId = Shader.PropertyToID("unity_CameraToWorld");

    private static Harmony _harmony;
    private static bool _latched;
    private static Mesh _cube;
    private static Func<object, Transform> _decalTransform, _decalRoot;
    private static Func<object, Material> _decalMaterial;
    private static MirrorLeftRightFunc _mirror;

    // State of the recording in progress (main thread). _camera is non-null only for the FPS and optic cameras.
    private static Camera _camera;
    private static CommandBuffer _buffer;
    private static bool _relative;

    // Resolves every target and patches. Throws on any miss with nothing patched (Plugin.TryStart logs it; vanilla keeps running).
    internal static void Install(string harmonyId)
    {
        if (_harmony != null) return;

        Type renderer = RequireType(Namespace + "DecalRenderer");
        Type decal = RequireType(Namespace + "Decal");
        Type plugin = RequireType(Namespace + "Plugin");

        MethodInfo drawDecals = Require(renderer, "DrawDecals", new[] { typeof(Camera), typeof(CommandBuffer) }, false);
        MethodInfo drawDecal = Require(renderer, "DrawDecal", new[] { decal, typeof(CommandBuffer) }, false);
        MethodInfo drawDecalMirrored = Require(renderer, "DrawDecalMirrored", new[] { decal, typeof(bool), typeof(CommandBuffer) }, false);
        MethodInfo mirror = Require(plugin, "MirrorLeftRight",
            new[] { typeof(Vector3).MakeByRefType(), typeof(Quaternion).MakeByRefType(), typeof(Vector3).MakeByRefType(), typeof(bool) }, true);

        Func<object, Transform> decalTransform = FieldGetter<Transform>(decal, "DecalTransform");
        Func<object, Transform> decalRoot = FieldGetter<Transform>(decal, "DecalRoot");
        Func<object, Material> decalMaterial = FieldGetter<Material>(decal, "DecalMaterial");

        Mesh cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        if (cube == null) throw new InvalidOperationException("Builtin resource Cube.fbx not found");

        var harmony = new Harmony(harmonyId);
        try
        {
            harmony.Patch(drawDecals,
                prefix: new HarmonyMethod(typeof(WeaponCamoInterop), nameof(DrawDecalsPrefix)),
                postfix: new HarmonyMethod(typeof(WeaponCamoInterop), nameof(DrawDecalsPostfix)));
            // Skipping prefixes: replacing the world-space draw by the camera-relative one is the point.
            harmony.Patch(drawDecal, prefix: new HarmonyMethod(typeof(WeaponCamoInterop), nameof(DrawDecalPrefix)));
            harmony.Patch(drawDecalMirrored, prefix: new HarmonyMethod(typeof(WeaponCamoInterop), nameof(DrawDecalMirroredPrefix)));
        }
        catch
        {
            harmony.UnpatchSelf();
            throw;
        }

        _decalTransform = decalTransform;
        _decalRoot = decalRoot;
        _decalMaterial = decalMaterial;
        _mirror = (MirrorLeftRightFunc)Delegate.CreateDelegate(typeof(MirrorLeftRightFunc), mirror);
        _cube = cube;
        _latched = false;
        _camera = null;
        _buffer = null;
        _relative = false;
        _harmony = harmony;
        Plugin.LogDebug("Weapon camo interop installed.");
    }

    // Removes this class's patches: its Harmony id is its own.
    internal static void Uninstall()
    {
        Harmony harmony = _harmony;
        _harmony = null;
        _camera = null;
        _buffer = null;
        _relative = false;
        if (harmony == null) return;
        try { harmony.UnpatchSelf(); }
        catch (Exception error) { Plugin.Log?.LogWarning("Weapon camo interop unpatch failed: " + error.Message); }
    }

    private static Type RequireType(string name)
    {
        Type type = AccessTools.TypeByName(name);
        if (type == null) throw new TypeLoadException(name + " not found");
        return type;
    }

    private static MethodInfo Require(Type type, string name, Type[] parameters, bool isStatic)
    {
        MethodInfo method = AccessTools.Method(type, name, parameters);
        if (method == null || method.IsStatic != isStatic)
            throw new MissingMethodException(type.FullName + "." + name + "(" + string.Join(", ", Array.ConvertAll(parameters, p => p.Name)) + ") not found");
        return method;
    }

    // Compiled once; the instance parameter is object because the patched parameters are typed object (no compile-time reference).
    private static Func<object, T> FieldGetter<T>(Type type, string name)
    {
        FieldInfo field = AccessTools.Field(type, name);
        if (field == null || field.IsStatic || field.FieldType != typeof(T))
            throw new MissingFieldException(type.FullName + "." + name + " (" + typeof(T).Name + ") not found");
        ParameterExpression instance = Expression.Parameter(typeof(object), "decal");
        return Expression.Lambda<Func<object, T>>(Expression.Field(Expression.Convert(instance, type), field), instance).Compile();
    }

    // ---- patches ----------------------------------------------------------------------------------------------------------

    // Parameter names must match DecalRenderer.DrawDecals(Camera currentCamera, CommandBuffer buffer).
    private static void DrawDecalsPrefix(Camera currentCamera, CommandBuffer buffer)
    {
        _camera = null;
        _buffer = null;
        _relative = false;
        if (_latched) return;
        try
        {
            if (!IsLocalViewCamera(currentCamera)) return;
            _camera = currentCamera;
            _buffer = buffer;
        }
        catch (Exception error)
        {
            Abort("DrawDecals prefix", error);
        }
    }

    private static void DrawDecalsPostfix()
    {
        try
        {
            if (_relative) RestoreWorld();
        }
        catch (Exception error)
        {
            Abort("DrawDecals postfix", error);
        }
        finally
        {
            _camera = null;
            _buffer = null;
            _relative = false;
        }
    }

    // Parameter names must match DecalRenderer.DrawDecal(Decal decal, CommandBuffer buffer).
    private static bool DrawDecalPrefix(object decal, CommandBuffer buffer)
    {
        Camera camera = _camera;
        if (camera == null || _latched || !ReferenceEquals(buffer, _buffer)) return true;
        try
        {
            Transform transform = _decalTransform(decal);
            if (transform == null) return true;
            if (!ViewmodelCameraRelative.TryGetCameraRelative(transform, camera, out Matrix4x4 model, out Matrix4x4 view))
                return Fallback();
            Draw(camera, buffer, in view, in model, _decalMaterial(decal));
            return false;
        }
        catch (Exception error)
        {
            Abort("DrawDecal", error);
            return true;
        }
    }

    // Parameter names must match DecalRenderer.DrawDecalMirrored(Decal decal, bool flipHorizontally, CommandBuffer buffer).
    private static bool DrawDecalMirroredPrefix(object decal, bool flipHorizontally, CommandBuffer buffer)
    {
        Camera camera = _camera;
        if (camera == null || _latched || !ReferenceEquals(buffer, _buffer)) return true;
        try
        {
            Transform transform = _decalTransform(decal);
            Transform root = _decalRoot(decal);
            if (transform == null || root == null) return true;
            if (!ViewmodelCameraRelative.TryGetCameraRelative(root, camera, out Matrix4x4 model, out Matrix4x4 view))
                return Fallback();

            Vector3 localPosition = transform.localPosition;
            Quaternion localRotation = transform.localRotation;
            Vector3 localScale = transform.localScale;
            _mirror(ref localPosition, ref localRotation, ref localScale, flipHorizontally);
            model *= Matrix4x4.TRS(localPosition, localRotation, localScale);
            Draw(camera, buffer, in view, in model, _decalMaterial(decal));
            return false;
        }
        catch (Exception error)
        {
            Abort("DrawDecalMirrored", error);
            return true;
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    // The FPS camera or the optic camera; preview cameras (and anything else the camo mod renders) keep the original draw.
    private static bool IsLocalViewCamera(Camera camera)
    {
        if (camera == null) return false;
        if (CameraManager.Exist && CameraManager.Instance.Camera == camera) return true;
        return camera.CompareTag("OpticCamera");
    }

    // Draws one decal camera-relative. The first one of a recording switches the buffer to the camera-relative frame.
    private static void Draw(Camera camera, CommandBuffer buffer, in Matrix4x4 view, in Matrix4x4 model, Material material)
    {
        if (!_relative)
        {
            buffer.SetViewProjectionMatrices(view, camera.projectionMatrix);
            // SetViewProjectionMatrices does not touch unity_CameraToWorld: the shader builds its world position from it.
            buffer.SetGlobalMatrix(CameraToWorldId, Matrix4x4.TRS(Vector3.zero, camera.transform.rotation, Vector3.one));
            _relative = true;
        }

        buffer.DrawMesh(_cube, model * FaceOffset, material);
    }

    // The query refused this decal: put the world matrices back (if a previous decal switched them) and let the original draw run.
    private static bool Fallback()
    {
        if (_relative) RestoreWorld();
        return true;
    }

    private static void RestoreWorld()
    {
        Camera camera = _camera;
        CommandBuffer buffer = _buffer;
        _relative = false;
        buffer.SetViewProjectionMatrices(camera.worldToCameraMatrix, camera.projectionMatrix);
        Transform transform = camera.transform;
        buffer.SetGlobalMatrix(CameraToWorldId, Matrix4x4.TRS(transform.position, transform.rotation, Vector3.one));
    }

    // Isolation boundary: log once, latch off, and leave the buffer in the world state so the original draws are correct.
    private static void Abort(string where, Exception error)
    {
        if (!_latched)
        {
            _latched = true;
            Plugin.Log?.LogError("Weapon camo interop: " + where + " failed; decals draw in world space until restart (logged once): " + error);
        }

        try
        {
            if (_relative && _camera != null && _buffer != null) RestoreWorld();
        }
        catch
        {
            // Already latched and logged; the buffer is recorded again next frame.
        }

        _relative = false;
    }
}
