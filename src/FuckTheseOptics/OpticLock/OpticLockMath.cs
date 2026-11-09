using System;
using UnityEngine;

namespace FuckTheseOptics.OpticLock;

// Pure mapping math over Unity value types only (no engine calls, so it runs off-engine).
// Pixel coordinates are Unity viewport pixels: origin bottom-left, continuous, pixel i covers [i, i + 1).
internal static class OpticLockMath
{
    internal const int MinSize = 64;
    internal const int MaxSize = 4096;
    internal const int Quantum = 16;

    // The optic's depth mask and RT extent are padded by 4 px so a pose drift between the optic's and the main
    // camera's pre-cull (the mask geometry follows the latter) never exposes masked RT texels inside the visible disc.
    internal const float MarginPixels = 4f;
    internal const float ShrinkRatio = 0.75f;

    // Same matrix as Matrix4x4.Perspective (OpenGL convention, vertical fov in degrees).
    internal static Matrix4x4 Perspective(float fov, float aspect, float near, float far)
    {
        float f = 1f / (float)Math.Tan(fov * Math.PI / 360.0);
        var m = new Matrix4x4();
        m.m00 = f / aspect;
        m.m11 = f;
        m.m22 = (far + near) / (near - far);
        m.m23 = 2f * far * near / (near - far);
        m.m32 = -1f;
        return m;
    }

    internal static Matrix4x4 Mul(in Matrix4x4 a, in Matrix4x4 b)
    {
        var r = new Matrix4x4();
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j] + a[i, 3] * b[3, j];
            }
        }

        return r;
    }

    internal static Vector3 Transform(in Matrix4x4 m, Vector3 p) => new Vector3(
        m.m00 * p.x + m.m01 * p.y + m.m02 * p.z + m.m03,
        m.m10 * p.x + m.m11 * p.y + m.m12 * p.z + m.m13,
        m.m20 * p.x + m.m21 * p.y + m.m22 * p.z + m.m23);

    // World point to viewport pixels through a view-projection; false when behind the camera.
    internal static bool Project(in Matrix4x4 vp, Vector3 world, float width, float height, out Vector2 px)
    {
        float w = vp.m30 * world.x + vp.m31 * world.y + vp.m32 * world.z + vp.m33;
        if (!(w > 1e-6f))
        {
            px = default;
            return false;
        }

        float x = vp.m00 * world.x + vp.m01 * world.y + vp.m02 * world.z + vp.m03;
        float y = vp.m10 * world.x + vp.m11 * world.y + vp.m12 * world.z + vp.m13;
        px = new Vector2((x / w * 0.5f + 0.5f) * width, (y / w * 0.5f + 0.5f) * height);
        return true;
    }

    internal static bool TryInvert(Vector4 j, out Vector4 inverse)
    {
        float det = j.x * j.w - j.y * j.z;
        if (!(Math.Abs(det) > 1e-3f))
        {
            inverse = default;
            return false;
        }

        inverse = new Vector4(j.w / det, -j.y / det, -j.z / det, j.x / det);
        return true;
    }

    // Smallest singular value of the 2x2 J: the worst-case pixels per c unit.
    internal static float MinScale(Vector4 j)
    {
        float a = j.x * j.x + j.y * j.y + j.z * j.z + j.w * j.w;
        float det = j.x * j.w - j.y * j.z;
        float root = (float)Math.Sqrt(Math.Max(0f, a * a - 4f * det * det));
        return (float)Math.Sqrt(Math.Max(0f, (a - root) * 0.5f));
    }

    // vp: main non-jittered view-projection. The lens plane in local space is O + U*(c.x-.5) + V*(c.y-.5);
    // r (the padded mask radius) is also the finite-difference step, so J is the secant over the visible disc.
    internal static bool TryGeometry(in Matrix4x4 vp, in Matrix4x4 lensToWorld, Vector3 o, Vector3 u, Vector3 v,
        float r, float width, float height, out LensGeometry g)
    {
        g = default;
        if (!Project(vp, Transform(lensToWorld, o), width, height, out var s0) ||
            !Project(vp, Transform(lensToWorld, o + u * r), width, height, out var su) ||
            !Project(vp, Transform(lensToWorld, o + v * r), width, height, out var sv))
        {
            return false;
        }

        var j = new Vector4((su.x - s0.x) / r, (sv.x - s0.x) / r, (su.y - s0.y) / r, (sv.y - s0.y) / r);
        if (!TryInvert(j, out var inverse)) return false;
        float hx = r * (float)Math.Sqrt(j.x * j.x + j.y * j.y) + MarginPixels;
        float hy = r * (float)Math.Sqrt(j.z * j.z + j.w * j.w) + MarginPixels;
        float scale = MinScale(j);
        if (!(scale > 1e-3f)) return false;
        g.S0 = s0;
        g.J = j;
        g.Jinv = inverse;
        g.MarginC = MarginPixels / scale;
        g.Half = new Vector2(hx, hy);
        g.Need = (int)Math.Ceiling(Math.Max(2f * hx, 2f * hy)) + 4;
        return true;
    }

    internal static int Quantize(int need)
    {
        int q = (need + Quantum - 1) / Quantum * Quantum;
        return q < MinSize ? MinSize : q;
    }

    // Grow at once, shrink only below 75% of the current size. 0: the disc cannot fit MaxSize.
    internal static int NextSize(int current, int need)
    {
        if (need > MaxSize) return 0;
        if (current <= 0 || need > current || need < current * ShrinkRatio) return Quantize(need);
        return current;
    }

    // Integer lattice origin: RT pixel t shows main pixel t + Og, with the disc centred in the RT.
    internal static void Origin(Vector2 s0, int n, out int ogx, out int ogy)
    {
        ogx = (int)Math.Floor(s0.x - n * 0.5f + 0.5f);
        ogy = (int)Math.Floor(s0.y - n * 0.5f + 0.5f);
    }

    // PL = A * Ps. A is a clip-space affine: x' = M00 x + M01 y + kx w, y' = M10 x + M11 y + ky w, z and w unchanged,
    // with M = J / n and k = 2 (s0 - Og) / n - 1. It maps the native optic NDC n_o (c = (n_o + 1) / 2) onto
    // RT NDC q = (J n_o) / n + k, i.e. main pixel s0 + J n_o / 2 lands on RT pixel s - Og.
    internal static Matrix4x4 LockedProjection(in Matrix4x4 ps, Vector4 j, Vector2 s0, int ogx, int ogy, int n) =>
        Affine(ps, j, LockOffset(s0, ogx, ogy, n), n);

    // k of LockedProjection: the disc centre's offset from the RT centre in RT NDC, at most one RT pixel (Origin rounds).
    internal static Vector2 LockOffset(Vector2 s0, int ogx, int ogy, int n) =>
        new Vector2(2f * (s0.x - ogx) / n - 1f, 2f * (s0.y - ogy) / n - 1f);

    // Custom/Crossfair scales clip.xy by _Scale after the projection (docs/design.md, Optic Lock item 15). That also scales A's
    // translation k·w, which pulled the reticle from the disc centre s0 toward the RT centre Og + n/2, an integer lattice point:
    // up to half an internal pixel, stepping by one pixel whenever Og steps while breathing moves s0 smoothly. Dividing k by the
    // scale keeps the optic axis (where the reticle is centred) on s0 after the shader's scale.
    internal static Matrix4x4 ReticleProjection(in Matrix4x4 ps, Vector4 j, Vector2 s0, int ogx, int ogy, int n, float scale) =>
        Affine(ps, j, LockOffset(s0, ogx, ogy, n) / scale, n);

    private static Matrix4x4 Affine(in Matrix4x4 ps, Vector4 j, Vector2 k, int n)
    {
        float m00 = j.x / n;
        float m01 = j.y / n;
        float m10 = j.z / n;
        float m11 = j.w / n;
        var r = ps;
        for (int c = 0; c < 4; c++)
        {
            r[0, c] = m00 * ps[0, c] + m01 * ps[1, c] + k.x * ps[3, c];
            r[1, c] = m10 * ps[0, c] + m11 * ps[1, c] + k.y * ps[3, c];
        }

        return r;
    }

    // PPv2 jitter delta d = (jittered - non-jittered) projection m02/m12. The term enters clip x as d * z_view with
    // w = -z_view, so NDC (and the rendered content) moves by -d: +d02 shifts pixels by -d02 * n / 2.
    internal static Vector2 JitterPixels(float d02, float d12, int n) => new Vector2(-0.5f * n * d02, -0.5f * n * d12);

    // Unity MV (current - previous, optic viewport uv) at an RT texel to main-pixel motion. RT texel t shows main
    // pixel t + Og, so the screen displacement is the RT displacement plus the origin change Og_cur - Og_prev.
    internal static Vector2 MotionPixels(Vector2 opticMotion, int n, int dogx, int dogy) =>
        new Vector2(opticMotion.x * n + dogx, opticMotion.y * n + dogy);
}
