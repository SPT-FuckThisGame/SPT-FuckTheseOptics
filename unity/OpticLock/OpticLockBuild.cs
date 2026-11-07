using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

// Batch-mode build of the Optic Lock shader bundle. scripts/Build-Assets.ps1 copies this file and OpticLock.shader into a
// temporary Unity project, runs OpticLockBuild.Run there and reads build.txt and Output/<BundleName> afterwards.
public static class OpticLockBuild
{
    private const string BundleName = "fucktheseoptics_opticlock";
    private const string ShaderAsset = "Assets/OpticLock.shader";

    // Every pass the plugin looks up by name (OpticLockIntegration, TemporalCapture). A missing one fails the build.
    private static readonly string[] Passes = { "Composite", "EdgeMask", "DepthMask", "Calibrate", "Copy", "Motion", "CaptureCopy", "ReticleScale", "ReticleAdd" };

    public static void Run()
    {
        var report = new StringBuilder();
        try
        {
            ShaderUtil.allowAsyncCompilation = false;
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderAsset);
            Require(shader != null, "shader imports");
            report.AppendLine("shader " + shader.name + " supported=" + shader.isSupported);
            foreach (var message in ShaderUtil.GetShaderMessages(shader))
            {
                report.AppendLine("message " + message.severity + ": " + message.message + " (" + message.file + ":" + message.line + ")");
            }

            Require(!ShaderUtil.ShaderHasError(shader), "shader compiles without errors");
            Require(shader.isSupported, "shader is supported on " + SystemInfo.graphicsDeviceType);
            var material = new Material(shader);
            for (int i = 0; i < material.passCount; i++)
            {
                report.AppendLine("pass " + i + ": " + material.GetPassName(i));
            }

            Require(material.passCount == Passes.Length, "expected " + Passes.Length + " passes, found " + material.passCount);
            foreach (var name in Passes)
            {
                int index = material.FindPass(name);
                Require(index >= 0, "pass " + name + " present");
                // Forces the pass to compile for the active API (D3D11 with -force-d3d11).
                Require(material.SetPass(index), "pass " + name + " compiles for " + SystemInfo.graphicsDeviceType);
                report.AppendLine("compiled " + name + " (" + SystemInfo.graphicsDeviceType + ")");
            }

            Require(!ShaderUtil.ShaderHasError(shader), "shader still error-free after pass compilation");
            Directory.CreateDirectory("Output");
            var manifest = BuildPipeline.BuildAssetBundles("Output",
                new[] { new AssetBundleBuild { assetBundleName = BundleName, assetNames = new[] { ShaderAsset } } },
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.StandaloneWindows64);
            Require(manifest != null, "bundle builds");
            var bundlePath = "Output/" + BundleName;
            Require(File.Exists(bundlePath), "bundle file written");
            report.AppendLine("bundle " + new FileInfo(bundlePath).Length + " bytes");
            File.WriteAllText("build.txt", report.ToString());
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            File.WriteAllText("build.txt", report + "FAILED: " + error);
            EditorApplication.Exit(1);
            throw;
        }
    }

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Optic Lock build check failed: " + what);
        }
    }
}
