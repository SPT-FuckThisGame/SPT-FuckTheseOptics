using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace FuckTheseOptics.OpticLock;

// One-time GPU readbacks. The lens mesh is not CPU-readable, so it is rasterised once with the Calibrate pass
// (texel = mesh uv + local plane position) and fitted on the CPU; the MaskScope alpha is blitted to a small
// RT to find the visible disc radius. Results are cached by instance id; the lens uv->camTex map is
// c = uv * 10 - 4.5 (CW FX/OpticSight vertex shader, verified @ 0.16.9.40743).
internal sealed class LensCalibration : IDisposable
{
    internal const float UvScale = 10f;
    internal const float UvOffset = -4.5f;

    private const int MeshSize = 256;
    private const int MaskSize = 128;
    private const int MinSamples = 50;
    private const float FitRadius = 0.35f;
    private const float ResidualFraction = 0.005f;
    private const float MaskPaddingTexels = 1.5f;
    private const float Sentinel = -1e6f;

    private static readonly int CalibI = Shader.PropertyToID("_FtoCalibI");
    private static readonly int CalibJ = Shader.PropertyToID("_FtoCalibJ");
    private static readonly int CalibFrame = Shader.PropertyToID("_FtoCalibFrame");

    private sealed class Entry
    {
        internal CalibrationState State = CalibrationState.Pending;
        internal LensFrame Frame;
        internal float Radius;
        internal RenderTexture Target;
        internal AsyncGPUReadbackRequest Request;
        internal bool IsMesh;
        internal int Axis;
        internal float Plane;
        internal string Name;
        internal string Reason;
    }

    private readonly Material _material;
    private readonly int _pass;
    private readonly Dictionary<int, Entry> _meshes = new();
    private readonly Dictionary<int, Entry> _masks = new();
    private readonly List<Entry> _pending = new();
    private CommandBuffer _commands;

    internal LensCalibration(Material material, int pass)
    {
        _material = material;
        _pass = pass;
    }

    internal CalibrationState Mesh(Mesh mesh, out LensFrame frame)
    {
        int id = mesh.GetInstanceID();
        if (!_meshes.TryGetValue(id, out var entry))
        {
            entry = StartMesh(mesh);
            _meshes.Add(id, entry);
        }

        frame = entry.Frame;
        return entry.State;
    }

    internal CalibrationState Mask(Texture texture, out float radius)
    {
        int id = texture.GetInstanceID();
        if (!_masks.TryGetValue(id, out var entry))
        {
            entry = StartMask(texture);
            _masks.Add(id, entry);
        }

        radius = entry.Radius;
        return entry.State;
    }

    private Entry StartMesh(Mesh mesh)
    {
        var entry = new Entry { IsMesh = true, Name = "mesh " + mesh.name };
        var e = mesh.bounds.extents;
        var c = mesh.bounds.center;
        int k = e.x <= e.y && e.x <= e.z ? 0 : e.y <= e.z ? 1 : 2;
        int i = (k + 1) % 3;
        int j = (k + 2) % 3;

        // Cyclic (i, j, k): e_i x e_j = e_k. A genuinely planar lens has a (near) zero extent on k.
        if (!(e[i] > 1e-6f) || !(e[j] > 1e-6f) || e[k] > 0.05f * Math.Max(e[i], e[j]))
        {
            return Fail(entry, "lens mesh is not planar");
        }

        entry.Axis = k;
        entry.Plane = c[k];
        var previous = RenderTexture.active;
        try
        {
            var axisI = Vector4.zero;
            var axisJ = Vector4.zero;
            axisI[i] = 1f;
            axisJ[j] = 1f;
            _material.SetVector(CalibI, axisI);
            _material.SetVector(CalibJ, axisJ);
            _material.SetVector(CalibFrame, new Vector4(c[i], c[j], e[i] * 1.05f, e[j] * 1.05f));
            var target = new RenderTexture(MeshSize, MeshSize, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = "FTO Optic Lock calibration",
                filterMode = FilterMode.Point
            };
            target.Create();
            entry.Target = target;
            _commands ??= new CommandBuffer { name = "FTO Optic Lock calibration" };
            _commands.Clear();
            _commands.SetRenderTarget(target);
            _commands.ClearRenderTarget(false, true, new Color(Sentinel, Sentinel, Sentinel, Sentinel));
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                _commands.DrawMesh(mesh, Matrix4x4.identity, _material, s, _pass);
            }

            Graphics.ExecuteCommandBuffer(_commands);
            entry.Request = AsyncGPUReadback.Request(target, 0, TextureFormat.RGBAFloat);
            _pending.Add(entry);
        }
        catch
        {
            Release(entry);
            throw;
        }
        finally
        {
            RenderTexture.active = previous;
        }

        return entry;
    }

    private Entry StartMask(Texture texture)
    {
        var entry = new Entry { Name = "mask " + texture.name };
        var previous = RenderTexture.active;
        try
        {
            var target = new RenderTexture(MaskSize, MaskSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            {
                name = "FTO Optic Lock mask",
                filterMode = FilterMode.Bilinear
            };
            target.Create();
            entry.Target = target;
            Graphics.Blit(texture, target);
            entry.Request = AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32);
            _pending.Add(entry);
        }
        catch
        {
            Release(entry);
            throw;
        }
        finally
        {
            RenderTexture.active = previous;
        }

        return entry;
    }

    internal void Poll()
    {
        for (int n = _pending.Count - 1; n >= 0; n--)
        {
            var entry = _pending[n];
            if (!entry.Request.done) continue;
            _pending.RemoveAt(n);
            try
            {
                if (entry.Request.hasError) Fail(entry, "GPU readback failed");
                else if (entry.IsMesh) FitMesh(entry);
                else ReadMask(entry);
            }
            catch (Exception error)
            {
                Fail(entry, error.Message);
            }

            Release(entry);
        }
    }

    private void FitMesh(Entry entry)
    {
        var data = entry.Request.GetData<float>();
        if (data.Length < MeshSize * MeshSize * 4)
        {
            Fail(entry, "short readback");
            return;
        }

        // c = cbar + B (p - pbar) over the central disc samples; double sums keep the fit exact.
        double px = 0, py = 0, cx = 0, cy = 0;
        int count = 0;
        for (int t = 0; t < MeshSize * MeshSize; t++)
        {
            if (!Sample(data, t, out float ux, out float uy, out float lx, out float ly)) continue;
            px += lx;
            py += ly;
            cx += ux;
            cy += uy;
            count++;
        }

        if (count < MinSamples)
        {
            Fail(entry, "too few lens samples (" + count + ")");
            return;
        }

        px /= count;
        py /= count;
        cx /= count;
        cy /= count;
        double spp0 = 0, spp1 = 0, spp2 = 0, s00 = 0, s01 = 0, s10 = 0, s11 = 0;
        for (int t = 0; t < MeshSize * MeshSize; t++)
        {
            if (!Sample(data, t, out float ux, out float uy, out float lx, out float ly)) continue;
            double dx = lx - px, dy = ly - py, ex = ux - cx, ey = uy - cy;
            spp0 += dx * dx;
            spp1 += dx * dy;
            spp2 += dy * dy;
            s00 += ex * dx;
            s01 += ex * dy;
            s10 += ey * dx;
            s11 += ey * dy;
        }

        double det = spp0 * spp2 - spp1 * spp1;
        if (!(det > 1e-12 * spp0 * spp2))
        {
            Fail(entry, "degenerate lens fit");
            return;
        }

        double i00 = spp2 / det, i01 = -spp1 / det, i11 = spp0 / det;
        double b00 = s00 * i00 + s01 * i01, b01 = s00 * i01 + s01 * i11, b10 = s10 * i00 + s11 * i01, b11 = s10 * i01 + s11 * i11;
        double bdet = b00 * b11 - b01 * b10;
        if (!(Math.Abs(bdet) > 0))
        {
            Fail(entry, "singular lens fit");
            return;
        }

        double residual = 0;
        for (int t = 0; t < MeshSize * MeshSize; t++)
        {
            if (!Sample(data, t, out float ux, out float uy, out float lx, out float ly)) continue;
            double dx = lx - px, dy = ly - py;
            residual = Math.Max(residual, Math.Max(Math.Abs(ux - (cx + b00 * dx + b01 * dy)), Math.Abs(uy - (cy + b10 * dx + b11 * dy))));
        }

        if (residual > ResidualFraction * 2 * FitRadius)
        {
            Fail(entry, "lens uv map is not affine (residual " + residual.ToString("G3", CultureInfo.InvariantCulture) + ")");
            return;
        }

        // A = B^-1: local plane position per unit c.
        double a00 = b11 / bdet, a01 = -b01 / bdet, a10 = -b10 / bdet, a11 = b00 / bdet;
        double ox = px + a00 * (0.5 - cx) + a01 * (0.5 - cy), oy = py + a10 * (0.5 - cx) + a11 * (0.5 - cy);
        int k = entry.Axis;
        int i = (k + 1) % 3;
        int j = (k + 2) % 3;
        var frame = new LensFrame();
        frame.O[i] = (float)ox;
        frame.O[j] = (float)oy;
        frame.O[k] = entry.Plane;
        frame.U[i] = (float)a00;
        frame.U[j] = (float)a10;
        frame.V[i] = (float)a01;
        frame.V[j] = (float)a11;
        entry.Frame = frame;
        entry.State = CalibrationState.Ready;
    }

    // A texel counts when covered and its c lies within the central fit disc; c is returned.
    private static bool Sample(NativeArray<float> data, int texel, out float u, out float v, out float lx, out float ly)
    {
        lx = data[texel * 4 + 2];
        ly = data[texel * 4 + 3];
        u = data[texel * 4] * UvScale + UvOffset;
        v = data[texel * 4 + 1] * UvScale + UvOffset;
        if (lx < Sentinel * 0.1f) return false;
        float dx = u - 0.5f;
        float dy = v - 0.5f;
        return dx * dx + dy * dy <= FitRadius * FitRadius;
    }

    private void ReadMask(Entry entry)
    {
        var data = entry.Request.GetData<byte>();
        if (data.Length < MaskSize * MaskSize * 4)
        {
            Fail(entry, "short readback");
            return;
        }

        float max = 0;
        for (int y = 0; y < MaskSize; y++)
        {
            for (int x = 0; x < MaskSize; x++)
            {
                if (data[(y * MaskSize + x) * 4 + 3] == 0) continue;
                float dx = (x + 0.5f) / MaskSize - 0.5f;
                float dy = (y + 0.5f) / MaskSize - 0.5f;
                max = Math.Max(max, (float)Math.Sqrt(dx * dx + dy * dy));
            }
        }

        if (max <= 0f)
        {
            Fail(entry, "empty scope mask");
            return;
        }

        // Mirroring about the centre leaves distances unchanged, so the readback row order does not matter.
        entry.Radius = max + MaskPaddingTexels / MaskSize;
        if (entry.Radius < 0.02f || entry.Radius > 0.75f)
        {
            Fail(entry, "implausible scope mask radius " + entry.Radius.ToString("G3", CultureInfo.InvariantCulture));
            return;
        }

        entry.State = CalibrationState.Ready;
    }

    // Reports the cache for the diagnostics report: one line per lens mesh and scope mask.
    internal void Write(StringBuilder report)
    {
        report.Append("calibration cache: ").Append(_meshes.Count).Append(" mesh(es), ").Append(_masks.Count)
            .Append(" mask(s), ").Append(_pending.Count).AppendLine(" readback(s) pending");
        foreach (var entry in _meshes.Values)
        {
            WriteEntry(report, entry);
        }

        foreach (var entry in _masks.Values)
        {
            WriteEntry(report, entry);
        }
    }

    private static void WriteEntry(StringBuilder report, Entry entry)
    {
        report.Append("  ").Append(entry.Name).Append(": ").Append(entry.State);
        if (entry.State == CalibrationState.Ready && !entry.IsMesh)
        {
            report.Append(", radius ").Append(entry.Radius.ToString("G4", CultureInfo.InvariantCulture));
        }

        if (entry.Reason != null)
        {
            report.Append(" (").Append(entry.Reason).Append(')');
        }

        report.AppendLine();
    }

    private static Entry Fail(Entry entry, string reason)
    {
        entry.State = CalibrationState.Unsupported;
        entry.Reason = reason;
        Plugin.LogDebug("Optic Lock: " + entry.Name + " unsupported: " + reason + "; native optic retained.");
        return entry;
    }

    private static void Release(Entry entry)
    {
        if (entry.Target == null) return;
        entry.Target.Release();
        UnityEngine.Object.Destroy(entry.Target);
        entry.Target = null;
    }

    public void Dispose()
    {
        // An unfinished request is abandoned with its texture; Unity keeps the readback alive until it completes.
        foreach (var entry in _pending)
        {
            Release(entry);
        }

        _pending.Clear();
        _meshes.Clear();
        _masks.Clear();
        _commands?.Release();
        _commands = null;
    }
}
