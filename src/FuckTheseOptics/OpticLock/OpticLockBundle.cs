using System;
using System.IO;
using UnityEngine;

namespace FuckTheseOptics.OpticLock;

// The shader bundle shipped next to the plugin DLL (built by scripts/Build-Assets.ps1 from unity/OpticLock/OpticLock.shader).
// Pixel-locked optics and the temporal capture share the one shader (pass CaptureCopy), so the plugin loads the bundle once
// and keeps it until OnDestroy; the features only borrow the shader.
internal static class OpticLockBundle
{
    internal const string FileName = "fucktheseoptics_opticlock";
    private const string ShaderAsset = "Assets/OpticLock.shader";

    private static AssetBundle _bundle;
    private static Shader _shader;

    // Loads the bundle on first use. Throws when the file or the shader asset is missing (Plugin.TryStart logs it).
    internal static Shader Load()
    {
        if (_shader != null) return _shader;
        var path = Path.Combine(ModPaths.PluginDir, FileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Shader bundle not found: " + path + " (it ships in the release ZIP; build it with scripts/Build-Assets.ps1).");
        }

        _bundle = AssetBundle.LoadFromFile(path);
        if (_bundle == null) throw new InvalidOperationException("Shader bundle could not be loaded: " + path);
        _shader = _bundle.LoadAsset<Shader>(ShaderAsset);
        if (_shader == null)
        {
            Unload();
            throw new InvalidOperationException("Shader bundle " + FileName + " has no " + ShaderAsset);
        }

        return _shader;
    }

    // Called after both features are disposed: unloading destroys the shader.
    internal static void Unload()
    {
        _shader = null;
        if (_bundle == null) return;
        _bundle.Unload(true);
        _bundle = null;
    }
}
