using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace FuckTheseOptics.OpticLock;

// Hook boundaries: an exception here would break the host's frame, so each hook logs once, disables the
// feature for the session and lets the native path continue.
internal static class OpticLockHooks
{
    // Postfix on PostProcessLayer.OnPreCull: PPv2 has just reset and jittered the projection and built its commands.
    internal static void AfterPreCull(PostProcessLayer __instance)
    {
        var feature = OpticLockIntegration.Instance;
        feature?.OnPreCull(__instance);
    }

    // Postfix on OpticRetrice.OnPreCull: it has just recorded its "Retrice Buffer" reticle draw for this frame.
    internal static void AfterRetricePreCull(EFT.CameraControl.OpticRetrice __instance)
    {
        var feature = OpticLockIntegration.Instance;
        if (feature == null) return;
        try
        {
            feature.RecordReticle(__instance);
        }
        catch (Exception error)
        {
            feature.Fail(error);
        }
    }

    // Replaces the single CommandBuffer.DrawRenderer(Renderer, Material) whose material argument is
    // _opticLensMaterial in SSAAPropagator.FillCommandBuffer / OnRenderImage (the OutputOptic lens draw).
    internal static IEnumerable<CodeInstruction> ReplaceLensDraw(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var lensMaterial = AccessTools.Field(typeof(SSAAPropagator), "_opticLensMaterial");
        var draw = AccessTools.Method(typeof(CommandBuffer), nameof(CommandBuffer.DrawRenderer), new[] { typeof(Renderer), typeof(Material) });
        var helper = AccessTools.Method(typeof(OpticLockHooks), nameof(DrawLens));
        if (lensMaterial == null) throw new MissingFieldException("SSAAPropagator._opticLensMaterial");
        if (draw == null) throw new MissingMethodException("CommandBuffer.DrawRenderer(Renderer, Material)");
        int found = 0;
        for (int i = 1; i < code.Count; i++)
        {
            if (!code[i].Calls(draw) || !code[i - 1].LoadsField(lensMaterial)) continue;
            code[i].opcode = OpCodes.Call;
            code[i].operand = helper;
            found++;
        }

        if (found != 1) throw new InvalidOperationException("Expected one OutputOptic lens draw, found " + found + ".");
        return code;
    }

    // While Optic Lock is active the image pass (2) is skipped: the composite already carries the raw optic image
    // through the upscaler. Stencil (0, 1), the soft dark edge (EdgeMask, post-upscale like the native image pass), the
    // window multiply (3) and the reticle (4) still run, with the camera-relative lens pose when the viewmodel provides one.
    internal static void DrawLens(CommandBuffer commands, Renderer renderer, Material material)
    {
        var feature = OpticLockIntegration.Instance;
        try
        {
            if (feature != null && feature.OutputOpticLocked(renderer))
            {
                feature.DrawOutputLens(commands, renderer, material);
                return;
            }
        }
        catch (Exception error)
        {
            feature.Fail(error);
        }

        commands.DrawRenderer(renderer, material);
    }

    // GPUInstancerManager.ClearMotionVectorData records _PreviousVP and _NonJitteredVP into its command buffer from
    // Update, before the optic layer's pre-cull has locked the optic projection. Replaces the single
    // CommandBuffer.SetGlobalMatrix(string, Matrix4x4) that follows each of the two ldstr literals (the only
    // occurrences in Assembly-CSharp) with a helper that also receives `this`.
    internal static IEnumerable<CodeInstruction> ReplaceGrassVp(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var setMatrix = AccessTools.Method(typeof(CommandBuffer), nameof(CommandBuffer.SetGlobalMatrix), new[] { typeof(string), typeof(Matrix4x4) });
        if (setMatrix == null) throw new MissingMethodException("CommandBuffer.SetGlobalMatrix(string, Matrix4x4)");
        ReplaceMatrixCall(code, setMatrix, "_NonJitteredVP", AccessTools.Method(typeof(OpticLockHooks), nameof(SetGrassVp)));
        ReplaceMatrixCall(code, setMatrix, "_PreviousVP", AccessTools.Method(typeof(OpticLockHooks), nameof(SetGrassPreviousVp)));
        return code;
    }

    private static void ReplaceMatrixCall(List<CodeInstruction> code, MethodInfo setMatrix, string literal, MethodInfo helper)
    {
        int found = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Ldstr || code[i].operand is not string text || text != literal) continue;
            int call = i + 1;
            while (call < code.Count && code[call].opcode != OpCodes.Ldstr && !code[call].Calls(setMatrix))
            {
                call++;
            }

            if (call >= code.Count || !code[call].Calls(setMatrix)) continue;
            var instance = new CodeInstruction(OpCodes.Ldarg_0);
            code[call].MoveLabelsTo(instance);
            code[call].opcode = OpCodes.Call;
            code[call].operand = helper;
            code.Insert(call, instance);
            found++;
            i = call + 1;
        }

        if (found != 1)
        {
            throw new InvalidOperationException("Expected one " + literal + " SetGlobalMatrix call in GPUInstancerManager.ClearMotionVectorData, found " + found + ".");
        }
    }

    // While Optic Lock owns the optic projection the optic grass motion vectors must use matching matrices: the
    // feature publishes _NonJitteredVP and _PreviousVP as globals at the optic layer's pre-cull instead of the
    // command buffer recording the native ones. Everything else (main camera, feature off) is recorded as before.
    internal static void SetGrassVp(CommandBuffer commands, string name, Matrix4x4 value, GPUInstancer.GPUInstancerManager manager)
    {
        var feature = OpticLockIntegration.Instance;
        try
        {
            if (feature != null && manager.IsOptic && feature.TakeGrassVp(manager.Camera, value)) return;
        }
        catch (Exception error)
        {
            feature.Fail(error);
        }

        commands.SetGlobalMatrix(name, value);
    }

    internal static void SetGrassPreviousVp(CommandBuffer commands, string name, Matrix4x4 value, GPUInstancer.GPUInstancerManager manager)
    {
        var feature = OpticLockIntegration.Instance;
        try
        {
            if (feature != null && manager.IsOptic && feature.TakeGrassPreviousVp(manager.Camera, value)) return;
        }
        catch (Exception error)
        {
            feature.Fail(error);
        }

        commands.SetGlobalMatrix(name, value);
    }
}
