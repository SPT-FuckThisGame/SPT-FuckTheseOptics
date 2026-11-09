using System;
using System.Text;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.CameraControl;
using UnityEngine;

namespace FuckTheseOptics;

// Restores EFT's optic camera invariant: BaseOpticCamera(Clone) (OpticCameraManager.Camera) is active only while
// OpticCameraManager.CurrentOpticSight is a live, enabled OpticSight. Vanilla keeps it through OpticSight.OnEnable/OnDisable, which
// call OnOpticSightEnabled/OnOpticSightDisabled. Kata w5ed: in one user's install, in the first raid after launch, the camera stayed
// active and rendered every frame in hip view (a scoped weapon in hands, not aiming) until the first aim in and out. It could not be
// reproduced in a vanilla Editor-hosted raid and the cause there is unknown, so this guard only repairs the state: after
// BadFramesBeforeCorrection consecutive Update frames in which the camera is active without a live enabled sight it calls
// OnOpticSightDisabled(CurrentOpticSight), which is exactly what vanilla runs when the sight is disabled (camera off, OpticRetrice
// cleared, OnOpticDisabled fired). OpticCameraManager.Init activates the camera for one frame without a sight (IE_PreWarm); the frame
// threshold lets that pass untouched. A sight that is active but not aimed (T12 thermal, MP-155 Ultima camera) is legitimate, so it
// is never corrected; with Debug logging on it is logged once per sight (path and CurrentModIgnoreOpticsForCameraPlane) to help
// identify the cause. Nothing here patches, allocates or logs per frame; strings are built only in the rare debug branches.
internal sealed class OpticCameraGuard
{
    private const int BadFramesBeforeCorrection = 3;
    private const int ParentsInPath = 6;

    private int _badFrames;
    private int _hipFrames;
    private int _loggedSightId;
    private bool _failed;

    // Once per frame from Plugin.Update. An exception is a defect: log it once and stay off.
    internal void Update()
    {
        if (_failed) return;
        try
        {
            Tick();
        }
        catch (Exception exception)
        {
            _failed = true;
            Plugin.Log.LogError("Optic camera guard failed and is disabled: " + exception);
        }
    }

    private void Tick()
    {
        if (!CameraManager.Exist)
        {
            Reset();
            return;
        }

        OpticCameraManager manager = CameraManager.Instance.OpticCameraManager;
        Camera camera = manager == null ? null : manager.Camera;
        if (camera == null || !camera.gameObject.activeSelf)
        {
            Reset();
            return;
        }

        OpticSight sight = manager.CurrentOpticSight;
        // Unity's null check also covers a destroyed sight.
        if (sight == null || !sight.isActiveAndEnabled)
        {
            _hipFrames = 0;
            if (++_badFrames >= BadFramesBeforeCorrection) Correct(manager, camera, sight);
            return;
        }

        _badFrames = 0;
        if (DebugLogging) Diagnose(sight);
    }

    private void Reset()
    {
        _badFrames = 0;
        _hipFrames = 0;
        _loggedSightId = 0;
    }

    private void Correct(OpticCameraManager manager, Camera camera, OpticSight sight)
    {
        string state = null;
        if (DebugLogging)
        {
            state = ReferenceEquals(sight, null) ? "no sight"
                : sight == null ? "destroyed sight"
                : "disabled sight " + sight.name;
        }

        _badFrames = 0;
        manager.OnOpticSightDisabled(sight);
        // OnOpticSightDisabled turns the camera off itself; this only covers a manager that does not.
        bool forced = camera.gameObject.activeSelf;
        if (forced) camera.gameObject.SetActive(false);

        if (state != null)
        {
            Plugin.LogDebug("Optic camera guard: optic camera was active with " + state + " for " + BadFramesBeforeCorrection
                + " frames, turned it off" + (forced ? " (forced)" : string.Empty) + "; " + AimingState());
        }
    }

    // The camera is active with a live sight: legitimate while aiming. Not aiming is legitimate only for sights that ignore the
    // camera plane, so log what this sight is, once.
    private void Diagnose(OpticSight sight)
    {
        int id = sight.GetInstanceID();
        if (id == _loggedSightId) return;

        Player player = MainPlayer();
        ProceduralWeaponAnimation animation = player == null ? null : player.ProceduralWeaponAnimation;
        if (animation == null || animation.IsAiming)
        {
            _hipFrames = 0;
            return;
        }

        // Aim-out ends with a frame or two of camera still active before the sight is disabled.
        if (++_hipFrames < BadFramesBeforeCorrection) return;

        _hipFrames = 0;
        _loggedSightId = id;
        ScopePrefabCache cache = sight.GetComponentInParent<ScopePrefabCache>();
        Plugin.LogDebug("Optic camera guard: optic camera active in hip view with sight '" + sight.name + "' at " + PathOf(sight.transform)
            + ", ScopePrefabCache.CurrentModIgnoreOpticsForCameraPlane = "
            + (cache == null ? "no ScopePrefabCache" : cache.CurrentModIgnoreOpticsForCameraPlane.ToString()));
    }

    private static string PathOf(Transform transform)
    {
        var sb = new StringBuilder(transform.name);
        Transform parent = transform.parent;
        for (int i = 0; parent != null; i++, parent = parent.parent)
        {
            if (i == ParentsInPath)
            {
                sb.Insert(0, ".../");
                break;
            }

            sb.Insert(0, '/').Insert(0, parent.name);
        }

        return sb.ToString();
    }

    private static string AimingState()
    {
        Player player = MainPlayer();
        ProceduralWeaponAnimation animation = player == null ? null : player.ProceduralWeaponAnimation;
        return animation == null ? "main player aiming unknown" : "main player IsAiming = " + animation.IsAiming;
    }

    private static Player MainPlayer()
    {
        if (!Singleton<GameWorld>.Instantiated) return null;
        GameWorld world = Singleton<GameWorld>.Instance;
        return world == null ? null : world.MainPlayer;
    }

    private static bool DebugLogging => Settings.DebugLogging != null && Settings.DebugLogging.Value;
}
