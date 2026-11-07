using System;
using System.IO;
using System.Text;

namespace FuckTheseOptics;

// Where this mod reads and writes files.
//  - PluginDir: BepInEx/plugins/FuckTheseOptics/, shipped files only (bundles, assets). Read-only; never write there.
//  - Root: BepInEx/config/FuckTheseOptics/, everything the mod creates at runtime, one subfolder per kind.
// The BepInEx .cfg itself stays at BepInEx/config/<GUID>.cfg. Folders are created lazily, only when used.
// Nothing is pruned: files and run folders accumulate until the user deletes them.
internal static class ModPaths
{
    internal const string Cache = "cache";
    internal const string State = "state";
    internal const string Captures = "captures";
    internal const string Benchmarks = "benchmarks";
    internal const string Dumps = "dumps";
    internal const string Logs = "logs";
    internal const string Reports = "reports";

    internal static readonly string Root = Path.Combine(BepInEx.Paths.ConfigPath, PluginInfo.ModName);

    internal static readonly string PluginDir =
        Path.GetDirectoryName(typeof(ModPaths).Assembly.Location) ?? BepInEx.Paths.PluginPath;

    // <Root>/<kind>, created on first use.
    internal static string Dir(string kind)
    {
        var path = Path.Combine(Root, kind);
        Directory.CreateDirectory(path);
        return path;
    }

    // <Root>/<kind>/yyyyMMdd-HHmmss-<label>, a fresh folder for one run (capture, benchmark, dump).
    internal static string NewRun(string kind, string label)
    {
        var path = Path.Combine(Dir(kind), DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Sanitize(label));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Sanitize(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "run";
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(label.Length);
        foreach (var c in label.Trim())
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c) ? '_' : c);
        }

        return builder.ToString();
    }
}
