using System;
using System.Globalization;
using System.IO;
using System.Text;
using FuckTheseOptics.Diagnostics;
using FuckTheseOptics.OpticLock;
using UnityEngine;

namespace FuckTheseOptics;

// The diagnostics report: one text file per request in BepInEx/config/FuckTheseOptics/reports/, with one section per feature.
// A request comes from the Debug / ReportKey hotkey or the Debug / WriteReport button and is served on the main thread in Update.
// The text goes to the file only; it is logged only when Debug / Logging is on.
internal static class Report
{
    private static bool _requested;

    internal static void Request() => _requested = true;

    internal static void Tick()
    {
        var key = Settings.ReportKey.Value;
        if (key.MainKey != KeyCode.None && key.IsDown())
        {
            _requested = true;
        }

        if (!_requested) return;
        _requested = false;
        Write();
    }

    private static void Write()
    {
        var report = new StringBuilder();
        report.Append("# FuckTheseOptics report ").Append(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))
            .Append(" frame=").Append(Time.frameCount).AppendLine();
        var camera = Camera.main;
        if (camera != null) report.Append("camera=").Append(camera.transform.position.ToString("F1")).AppendLine();
        Section(report, "Viewmodel render probe", ViewmodelRenderProbe.Write);
        Section(report, "Precise pose math", PrecisePoseMath.Write);
        Section(report, "Camera-relative viewmodel (spike)", ViewmodelCameraRelative.Write);
        Section(report, "Pixel-locked optics", OpticLockIntegration.Write);
        Section(report, "Temporal capture", TemporalCapture.Write);
        string text = report.ToString();
        try
        {
            string file = Path.Combine(ModPaths.Dir(ModPaths.Reports),
                "optics-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
            File.WriteAllText(file, text);
            Plugin.LogDebug("Report saved: " + file + Environment.NewLine + text);
        }
        catch (Exception error)
        {
            Plugin.Log.LogWarning("Report file write failed: " + error.Message);
        }
    }

    private static void Section(StringBuilder report, string title, Action<StringBuilder> writer)
    {
        report.AppendLine().Append("## ").AppendLine(title);
        try
        {
            writer(report);
        }
        catch (Exception error)
        {
            report.Append("section failed: ").AppendLine(error.ToString());
        }
    }
}
