using System;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using FuckTheseOptics.Diagnostics;
using FuckTheseOptics.OpticLock;

namespace FuckTheseOptics;

// Removes the float32 precision jitter of the first-person viewmodel far from the world origin: a native camera-relative draw hook
// (ViewmodelCameraRelative), local-frame pose math for EFT's world-position round trips (PrecisePoseMath) and a read-only render
// probe (ViewmodelRenderProbe). Pixel-locked optics (OpticLockIntegration) renders magnified scopes on the main camera's pixel grid,
// and the temporal capture (TemporalCapture) records frames and poses for offline motion-vector analysis. The three main features
// (camera-relative viewmodel, precise pose math, pixel-locked optics) are on by default; diagnostics are off by default. Everything
// is skipped on Fika headless, which has no first-person viewmodel or optics.
// It coexists with SPT-FuckThesePhysics' viewmodel interpolation: both patch ProceduralWeaponAnimation-related methods, with
// distinct Harmony ids.
[BepInDependency("com.SPT.core")]
[BepInDependency(Plugin.FikaHeadlessGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(Plugin.PerformanceScopeGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(Plugin.WeaponCamoGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
public sealed class Plugin : BaseUnityPlugin
{
    internal const string FikaHeadlessGuid = "com.fika.headless";
    // PerformanceScope rewrites every OpticCameraManager.SetResolution call, which breaks pixel-locked optics (F12 warning in Settings).
    internal const string PerformanceScopeGuid = "com.pj568.performancescope";
    // Its decals are drawn with float world matrices and jitter against the camera-relative viewmodel (WeaponCamoInterop).
    internal const string WeaponCamoGuid = "7Bpencil.WeaponCamoAndStickers";
    internal const string OpticLockHarmonyId = PluginInfo.Guid + ".opticlock";
    internal const string TemporalCaptureHarmonyId = PluginInfo.Guid + ".temporalcapture";
    private const string PrecisePoseHarmonyId = PluginInfo.Guid + ".preciseposemath";
    private const string WeaponCamoHarmonyId = PluginInfo.Guid + ".weaponcamo";

    internal static ManualLogSource Log;

    private OpticLockIntegration _opticLock;
    private OpticCameraGuard _opticCameraGuard;
    private TemporalCapture _temporalCapture;

    private void Awake()
    {
        Log = Logger;
        Settings.Bind(Config);
        // The soft dependency above makes sure Fika's headless plugin is already registered here.
        if (Chainloader.PluginInfos.ContainsKey(FikaHeadlessGuid))
        {
            Log.LogInfo("Optics features skipped: Fika headless has no first-person viewmodel or optics.");
        }
        else
        {
            // Start each feature through TryStart so one failing feature cannot take the plugin down.
            TryStart("Viewmodel render probe", ViewmodelRenderProbe.Install);
            TryStart("Camera-relative viewmodel", ViewmodelCameraRelative.Install);
            if (Chainloader.PluginInfos.ContainsKey(WeaponCamoGuid))
                TryStart("Weapon camo interop", () => WeaponCamoInterop.Install(WeaponCamoHarmonyId));
            TryStart("Precise pose math", () => PrecisePoseMath.Install(PrecisePoseHarmonyId));
            TryStart("Pixel-locked optics", StartOpticLock);
            TryStart("Optic camera guard", () => _opticCameraGuard = new OpticCameraGuard());
            TryStart("Temporal capture", StartTemporalCapture);
        }

        Log.LogInfo(PluginInfo.Name + " " + PluginInfo.Version + " loaded.");
    }

    private void Update()
    {
        // Hotkeys are unbound by default; poll only when the user bound one.
        var hotkey = Settings.DebugLoggingHotkey.Value;
        if (hotkey.MainKey != UnityEngine.KeyCode.None && hotkey.IsDown())
        {
            Settings.DebugLogging.Value = !Settings.DebugLogging.Value;
        }

        var captureKey = Settings.TemporalKey.Value;
        if (captureKey.MainKey != UnityEngine.KeyCode.None && captureKey.IsDown())
        {
            TemporalCapture.Request();
        }

        _opticCameraGuard?.Update();
        _opticLock?.Update();
        _temporalCapture?.Update();
        Report.Tick();
    }

    private void OnDestroy()
    {
        // The features borrow the shader: dispose them before the bundle is unloaded.
        _temporalCapture?.Dispose();
        _opticLock?.Dispose();
        OpticLockBundle.Unload();
        PrecisePoseMath.Uninstall();
        WeaponCamoInterop.Uninstall();
        ViewmodelCameraRelative.Uninstall();
        ViewmodelRenderProbe.Uninstall();
    }

    private void StartOpticLock()
    {
        var feature = new OpticLockIntegration(OpticLockHarmonyId);
        feature.Initialize(OpticLockBundle.Load());
        _opticLock = feature;
    }

    private void StartTemporalCapture()
    {
        var feature = new TemporalCapture();
        feature.Initialize(OpticLockBundle.Load());
        _temporalCapture = feature;
    }

    // Runs one feature's start-up. On failure the feature stays off, one error is logged, and the plugin keeps running.
    internal static bool TryStart(string feature, Action start)
    {
        try
        {
            start();
            return true;
        }
        catch (Exception exception)
        {
            Log.LogError("Feature '" + feature + "' failed to start and is disabled: " + exception);
            return false;
        }
    }

    // Debug output only, gated on the Debug logging setting. Rate-limit callers that run often; never log per frame.
    internal static void LogDebug(string message)
    {
        if (Settings.DebugLogging != null && Settings.DebugLogging.Value)
        {
            Log.LogInfo("[debug] " + message);
        }
    }
}
