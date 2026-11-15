using System;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using FuckTheseOptics.Diagnostics;
using FuckTheseOptics.OpticLock;
using UnityEngine;

namespace FuckTheseOptics;

// All BepInEx settings live here. The persisted section and key are short and stable: never rename them
// once shipped, or users lose their saved values. Everything the user sees (category, name, order,
// description) is display metadata supplied through Describe and may change freely.
internal static class Settings
{
    private const string CameraRelativeCategory = "1. Camera-relative viewmodel";
    private const string PrecisePoseCategory = "2. Precise pose math";
    private const string OpticLockCategory = "3. Pixel-locked optics";
    private const string DebugCategory = "9. Debug";

    internal static ConfigEntry<bool> CameraRelativeEnabled;
    internal static ConfigEntry<int> CameraRelativeFlags;
    internal static ConfigEntry<bool> PrecisePoseMathEnabled;
    internal static ConfigEntry<bool> OpticLockEnabled;
    internal static ConfigEntry<float> OpticLockEdgeInset;
    internal static ConfigEntry<bool> DebugLogging;
    internal static ConfigEntry<bool> ProbeRender;
    internal static ConfigEntry<OpticLockDebugView> OpticLockView;
    internal static ConfigEntry<TemporalCaptureMode> TemporalMode;
    internal static ConfigEntry<int> TemporalFrames;
    internal static ConfigEntry<int> TemporalPoseFrames;
    // Hotkeys are unbound by default and may only toggle a setting or trigger an action that also exists
    // as a button in the config menu (Debug / WriteReport is the button for ReportKey).
    internal static ConfigEntry<KeyboardShortcut> DebugLoggingHotkey;
    internal static ConfigEntry<KeyboardShortcut> ReportKey;
    internal static ConfigEntry<KeyboardShortcut> TemporalKey;

    private const string PerformanceScopeText =
        "It forces its own scope render resolution on every resize, so pixel-locked optics show an offset or sky-coloured scope picture. Remove PerformanceScope, or turn off Pixel-locked optic rendering below.";
    private const string PerformanceScopeLabel = "<color=#ff8a65><b>PerformanceScope detected.</b></color> " + PerformanceScopeText;

    private static GUIStyle _warningStyle;

    // ConfigurationManager lists categories in bind order and sorts settings by descending Order,
    // so bind categories in display order and give the first setting in a category the highest Order.
    internal static void Bind(ConfigFile config)
    {
        CameraRelativeEnabled = config.Bind("CameraRelative", "Enabled", true,
            Describe(CameraRelativeCategory, "Camera-relative viewmodel", 100,
                "On by default. Loads FuckTheseOpticsNative.dll from the plugin folder and installs an inline hook in UnityPlayer.dll that draws the local first-person hands and weapon with camera-relative object and view matrices (translation computed in double), which removes the float32 precision jitter far from the world origin. Changes the G-buffer, forward and (flag 32) motion-vector passes of the FPS camera and of the optic camera. Details and the result counters are in the report (section \"Camera-relative viewmodel (spike)\"). Applies live; turning it off removes the hook. A failure disables it until the game restarts. Skipped on Fika headless."));
        CameraRelativeFlags = config.Bind("CameraRelative", "Flags", 39,
            Describe(CameraRelativeCategory, "Camera-relative viewmodel flags", 90,
                "Bit mask for the camera-relative viewmodel, applied live from the next frame: 1 = swap in the G-buffer pass, 2 = swap in the forward pass, 4 = offset _WorldSpaceCameraPos per swapped draw, 8 = offset reflection-probe positions and boxes, 16 = offset light positions, 32 = swap the motion-vector pass too (camera-relative _NonJitteredVP / _PreviousVP / _PreviousM, so TAA and DLSS see motion vectors that match the camera-relative colour and depth). Default 39 (1 + 2 + 4 + 32). A config file written before this bit existed keeps its stored value (7): add 32 to it.",
                new AcceptableValueRange<int>(0, 63), advanced: true));

        PrecisePoseMathEnabled = config.Bind("PrecisePose", "Enabled", true,
            Describe(PrecisePoseCategory, "Precise pose math", 100,
                "On by default. For the local first-person player only, computes the weapon root pose (PWA.ApplyComplexRotation, wall pullback, PlayerBones.ShiftWeaponRoot) and the ADS camera target (PWA.CalculateCameraPosition) from local transform values instead of float world positions, which removes the one-ulp snaps of Weapon_root_anim and the camera far from the world origin (visible as scope and gun jumps at about 600 m). The result is the same pose up to rounding. Details and the per-patch counters are in the report (section \"Precise pose math\"). Applies live; turning it off restores vanilla behaviour from the next call. A failure disables it until the game restarts. Skipped on Fika headless."));

        // Shown only while PerformanceScope is loaded; the soft dependency in Plugin makes it register before this bind.
        config.Bind("OpticLock", "PerformanceScopeWarning", "",
            Describe(OpticLockCategory, "PerformanceScope conflict", 110, "PerformanceScope detected. " + PerformanceScopeText,
                drawer: DrawPerformanceScopeWarning, browsable: PerformanceScopeLoaded()));
        OpticLockEnabled = config.Bind("OpticLock", "Enabled", true,
            Describe(OpticLockCategory, "Pixel-locked optic rendering", 100,
                "On by default. While an ordinary magnified scope is active, the optic camera renders into a render target whose pixels coincide 1:1 with the main camera's internal pixel grid over the eyepiece disc. The main pass composites that image 1:1 before TAA/DLSS (without the lens' soft dark edge, which is applied after the upscaler as natively), and the native post-upscaler paste of the old lens image is skipped. With temporal anti-aliasing (TAA, DLSS, FSR) it also supplies the scope region's motion to the upscaler and drops the optic camera's own TAA resolve. Night-vision and thermal scopes, collimators and sights without the CW FX/OpticSight lens keep the native path. Needs the shader bundle fucktheseoptics_opticlock next to the plugin DLL; D3D11 and the pinned EFT build only. The live state is in the report (section \"Pixel-locked optics\"). Applies live; turning it off restores the native optic. A failure disables it until the game restarts. Skipped on Fika headless."));
        OpticLockEdgeInset = config.Bind("OpticLock", "EdgeInset", 2f,
            Describe(OpticLockCategory, "Edge inset (px)", 90,
                "Pixel-locked optics only: how many pixels the soft dark edge of the scope image is pulled inward after the upscaler, which hides bright pixels at the rim. 0 is the native edge. Applies live.",
                new AcceptableValueRange<float>(0f, 8f), advanced: true));

        DebugLogging = config.Bind("Debug", "Logging", false,
            Describe(DebugCategory, "Debug logging", 100, "Write extra diagnostics to BepInEx/LogOutput.log: install details and the text of every report.", advanced: true));
        DebugLoggingHotkey = config.Bind("Debug", "LoggingHotkey", KeyboardShortcut.Empty,
            Describe(DebugCategory, "Toggle debug logging hotkey", 90, "Toggles Debug logging on and off. Unbound by default.", advanced: true));
        ProbeRender = config.Bind("Debug", "ProbeRender", false,
            Describe(DebugCategory, "Probe viewmodel rendering", 80,
                "Read-only probe for the camera-relative viewmodel draw hook. While on, records which cameras render in which order (Camera.onPreCull / onPreRender / onPostRender, last 256 events), and the report (section \"Viewmodel render probe\") adds a snapshot of the FPS camera and of every hands and weapon renderer with its materials, passes, instancing and motion-vector settings. Write the report in raid. Never changes game state; nothing is logged per frame. Skipped on Fika headless.",
                advanced: true));
        config.Bind("Debug", "WriteReport", false,
            Describe(DebugCategory, "Write report", 70,
                "Writes the diagnostics report of every feature to BepInEx/config/FuckTheseOptics/reports/.",
                advanced: true, drawer: DrawReportButton));
        ReportKey = config.Bind("Debug", "ReportKey", KeyboardShortcut.Empty,
            Describe(DebugCategory, "Write report hotkey", 60,
                "Same as the Write report button. Unbound by default.", advanced: true));
        OpticLockView = config.Bind("Debug", "OpticLockView", OpticLockDebugView.Off,
            Describe(DebugCategory, "Pixel-locked optic debug view", 50,
                "Debug view for pixel-locked optics. Tint tints the render rectangle and marks the unjittered disc centre with a one-pixel cross. Motion shows the optic image's motion in pixels per frame (red/green, 10 px = full) over the disc: magenta while history is reset (two frames after ADS entry, a scope swap or a zoom resize) and dark blue when no motion data is supplied. Why a lens was rejected or failed to calibrate is logged when Debug logging is on.",
                advanced: true));
        config.Bind("Debug", "TemporalCapture", false,
            Describe(DebugCategory, "Start temporal capture", 40,
                "Records real frames to disk so motion vectors, jitter and depth can be checked offline with scripts/Analyze-TemporalCapture.py; it changes nothing in the rendered image. Capture inside a raid and hold still while aiming. Full mode writes colour, motion vectors and depth of the main camera, the DLSS input copies, FSR3's internal textures (inputs, reactive masks, dilated motion vectors and depth, lock status, upscaled output) when FSR3 is the upscaler, the final HDR image, the frame shown on screen, the optic textures of pixel-locked optics and capture.json; PoseOnly writes only capture.json. Output: BepInEx/config/FuckTheseOptics/captures/<yyyyMMdd-HHmmss>-temporal[-pose]/. Disk cost: Full is about 150-200 MB per frame at 2560x1440 (FSR3's ten extra textures add more, most of it the display-size ones) and the game stutters while it writes; PoseOnly is small. One log line on completion, one warning on failure. The last capture is in the report (section \"Temporal capture\"). Skipped on Fika headless.",
                advanced: true, drawer: DrawTemporalCaptureButton));
        TemporalKey = config.Bind("Debug", "TemporalCaptureKey", KeyboardShortcut.Empty,
            Describe(DebugCategory, "Temporal capture hotkey", 30,
                "Same as the Start temporal capture button. Unbound by default.", advanced: true));
        TemporalMode = config.Bind("Debug", "TemporalCaptureMode", TemporalCaptureMode.Full,
            Describe(DebugCategory, "Temporal capture mode", 20,
                "Full records textures and metadata (heavy, see Start temporal capture). PoseOnly records only the per-frame metadata and the viewmodel pose into capture.json: no render targets, no readbacks, no rendering cost, so hundreds of frames are fine.",
                advanced: true));
        TemporalFrames = config.Bind("Debug", "TemporalCaptureFrames", 4,
            Describe(DebugCategory, "Temporal capture frames (Full)", 10,
                "Full mode only: number of consecutive main-camera renders to record, 2 to 16. Each frame is about 150-200 MB on disk at 2560x1440.",
                new AcceptableValueRange<int>(2, 16), advanced: true));
        TemporalPoseFrames = config.Bind("Debug", "TemporalCapturePoseFrames", 600,
            Describe(DebugCategory, "Temporal capture frames (PoseOnly)", 5,
                "PoseOnly mode only: number of consecutive main-camera renders to record, 30 to 2000.",
                new AcceptableValueRange<int>(30, 2000), advanced: true));
    }

    private static bool PerformanceScopeLoaded() =>
        Chainloader.PluginInfos.TryGetValue(Plugin.PerformanceScopeGuid, out var info) && info.Instance != null;

    private static void DrawPerformanceScopeWarning(ConfigEntryBase entry)
    {
        _warningStyle ??= new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true };
        GUILayout.Label(PerformanceScopeLabel, _warningStyle);
    }

    private static void DrawReportButton(ConfigEntryBase entry)
    {
        if (GUILayout.Button("Write report now", GUILayout.ExpandWidth(true)))
        {
            Report.Request();
        }
    }

    private static void DrawTemporalCaptureButton(ConfigEntryBase entry)
    {
        if (GUILayout.Button("Start temporal capture now", GUILayout.ExpandWidth(true)))
        {
            TemporalCapture.Request();
        }
    }

    private static ConfigDescription Describe(string category, string displayName, int order, string description,
        AcceptableValueBase range = null, bool advanced = false, Action<ConfigEntryBase> drawer = null, bool browsable = true)
    {
        return new ConfigDescription(description, range, new ConfigurationManagerAttributes
        {
            Category = category,
            DispName = displayName,
            Order = order,
            Description = description,
            IsAdvanced = advanced,
            CustomDrawer = drawer,
            HideDefaultButton = drawer != null,
            HideSettingName = drawer != null,
            Browsable = browsable
        });
    }
}
