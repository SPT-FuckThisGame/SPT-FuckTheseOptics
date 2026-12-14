// Optic Lock: pixel-locked optic rendering. See docs/design.md.
// Pixel coordinates are Unity viewport pixels (origin bottom-left). c is the lens camTex uv
// ("meshUV*10-4.5"); native optic NDC n_o relates as c = (n_o + 1) / 2.
Shader "Hidden/FuckTheseOptics/OpticLock"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Cull Off
        Lighting Off

        CGINCLUDE
        #include "UnityCG.cginc"

        Texture2D<float4> _FtoOpticTex;
        Texture2D _FtoMaskScope;
        Texture2D<float4> _FtoOpticMotionTex;  // optic motion vectors, RT-aligned (current - previous, optic viewport uv)
        SamplerState sampler_linear_clamp;
        float4 _FtoOpticS0;       // xy = JITTERED lens disc centre sJ in main pixels, zw = integer RT origin Og
        float4 _FtoOpticFrame;    // xy = unjittered disc centre s0 (debug cross), zw = main pixel size
        float4 _FtoOpticJinv;     // c - 0.5 = Jinv * (s - sJ), row-major (m00, m01, m10, m11); optic pre-cull pose (DepthMask only)
        float4 _FtoOpticMaskS0;   // xy = JITTERED lens disc centre in main pixels at the main camera's pre-cull (every main-camera disc test)
        float4 _FtoOpticMaskJinv; // Jinv at the main camera's pre-cull; content addressing still uses _FtoOpticS0.zw
        float4 _FtoOpticParams;   // x = RT size n, y = mask radius + margin (c units), z = 1 - fade (< 0: skip), w = debug view (0 off, 1 tint, 2 motion)
        float4 _FtoOpticTemporal; // xy = Og_cur - Og_prev, z = 0 live / 1 discontinuity / 2 no motion data, w = mask radius (c units) of the Motion overwrite
        // Copied from the lens material (CW FX/OpticSight) once per activation: its vertex shader draws
        // position * _Scales.x + _ShiftDirection.xyz * _Shifts.x.
        float4 _Scales, _Shifts, _ShiftDirection;

        struct FullscreenV2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

        // Fullscreen triangle: clip = uv * 2 - 1, uv in [0, 1] over the visible area.
        FullscreenV2f FullscreenVert(uint id : SV_VertexID)
        {
            FullscreenV2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2.0 - 1.0, UNITY_NEAR_CLIP_VALUE, 1.0);
            o.uv = uv;
            return o;
        }

        // Flipped projection (rendering into a RT, the normal EFT case): row index == Unity bottom-left y.
        float2 UnityPixel(float4 sv)
        {
            return float2(sv.x, _ProjectionParams.x < 0 ? sv.y : _ScreenParams.y - sv.y);
        }

        // c - 0.5 of main pixel s, relative to the jittered disc centre at the optic's pre-cull.
        float2 LensOffset(float2 s)
        {
            float2 d = s - _FtoOpticS0.xy;
            return float2(dot(_FtoOpticJinv.xy, d), dot(_FtoOpticJinv.zw, d));
        }

        // Same for the main camera's pose: the native window/stencil passes use it, so the disc tests must too.
        float2 MaskOffset(float2 s)
        {
            float2 d = s - _FtoOpticMaskS0.xy;
            return float2(dot(_FtoOpticMaskJinv.xy, d), dot(_FtoOpticMaskJinv.zw, d));
        }

        // Main-pixel motion (current - previous) of the optic image at RT texel t.
        float2 MotionPixels(int2 t)
        {
            return _FtoOpticMotionTex.Load(int3(t, 0)).xy * _FtoOpticParams.x + _FtoOpticTemporal.xy;
        }

        // OutputOptic's projection: GL.GetGPUProjectionMatrix(main.nonJitteredProjectionMatrix, true), set by SSAAPropagator.
        float4x4 NonJitteredProj;
        float _FtoEdgeInset;      // EdgeMask: pixels the soft dark edge is pulled inward (setting OpticLock / EdgeInset)

        struct LensVertex { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
        struct LensV2f { float4 pos : SV_POSITION; float2 uvc : TEXCOORD0; };

        // The native CW FX/OpticSight vertex transform up to world space: position * _Scales.x + _ShiftDirection.xyz * _Shifts.x,
        // with the object-to-world Y column rescaled to the X column's length.
        float4 LensWorld(float4 vertex)
        {
            float4x4 toWorld = unity_ObjectToWorld;
            float scaleY = length(float3(toWorld._m00, toWorld._m10, toWorld._m20)) / length(float3(toWorld._m01, toWorld._m11, toWorld._m21));
            toWorld._m01 *= scaleY; toWorld._m11 *= scaleY; toWorld._m21 *= scaleY;
            return mul(toWorld, float4(vertex.xyz * _Scales.x + _ShiftDirection.xyz * _Shifts.x, 1.0));
        }

        // The main camera's own (jittered) matrices. Depth is irrelevant (ZTest Always, no ZWrite): keep it inside the clip volume.
        LensV2f LensVert(LensVertex v)
        {
            LensV2f o;
            o.pos = mul(UNITY_MATRIX_VP, LensWorld(v.vertex));
            o.pos.z = o.pos.w * 0.5;
            o.uvc = v.uv * 10.0 - 4.5;
            return o;
        }

        Texture2D<float4> _FtoReticleBase;
        Texture2D<float4> _FtoReticleCover;

        struct ReticleV2f { float4 pos : SV_POSITION; float3 clip : TEXCOORD0; };

        // OutputOptic's lens transform (as EdgeMask), plus the clip position in Unity's convention (y up) for the viewport uv:
        // NonJitteredProj is GL.GetGPUProjectionMatrix(.., true), which flips y where uv starts at the top.
        ReticleV2f ReticleVert(LensVertex v)
        {
            ReticleV2f o;
            o.pos = mul(NonJitteredProj, mul(UNITY_MATRIX_V, LensWorld(v.vertex)));
            #if UNITY_UV_STARTS_AT_TOP
            o.clip = float3(o.pos.x, -o.pos.y, o.pos.w);
            #else
            o.clip = o.pos.xyw;
            #endif
            o.pos.z = o.pos.w * 0.5;
            return o;
        }

        // Base and cover at this pixel; returns the lens fade (0 outside the RT square). Skipped with the composite.
        float ReticleSample(ReticleV2f i, out float3 a, out float3 b)
        {
            clip(_FtoOpticParams.z);
            float2 s = (i.clip.xy / i.clip.z * 0.5 + 0.5) * _FtoOpticFrame.zw;
            float2 r = (s - _FtoOpticS0.zw) / _FtoOpticParams.x;
            a = _FtoReticleBase.SampleLevel(sampler_linear_clamp, r, 0).rgb;
            b = _FtoReticleCover.SampleLevel(sampler_linear_clamp, r, 0).rgb;
            return all(r >= 0.0) && all(r <= 1.0) ? saturate(_FtoOpticParams.z) : 0.0;
        }
        ENDCG

        // Main camera, AfterForwardAlpha, drawn with the lens renderer after the native lens passes 0 and 1 re-established
        // stencil bit 0. Replaces the native lens image (pass 2) inside that stencil with the raw pixel-locked optic RT, so
        // TAA/DLSS see the image without the lens' soft edge. The lens mesh is rasterised with the main camera's own (jittered)
        // matrices and the native vertex transform, so its coverage matches the native stencil and window passes exactly.
        // The image fades to black over _FtoOpticEdge.x internal pixels and is black over the last _FtoOpticEdge.z internal pixels
        // before the stencil boundary, so the upscaler never sees bright scope content next to the dark housing: its reconstruction
        // of the first output pixel outside the (unjittered, output-resolution) EdgeMask stencil reaches about one internal pixel into
        // the disc, and the boundary is a per-sector maximum from last frame's jittered raster (sampling noise up to ~1 px).
        // The boundary is measured on the GPU: every pixel that survives
        // the stencil test records its radius |c - 0.5| with InterlockedMax into one of EDGE_SECTORS angular sectors (u1); the next frame
        // reads that radius back (_FtoEdgeRead, a copy of the finished measurement) as the boundary of its own sector.
        Pass
        {
            Name "Composite"
            ZTest Always
            ZWrite Off
            Blend Off
            ColorMask RGB
            Stencil { Ref 1 ReadMask 1 Comp Equal Pass Keep Fail Keep ZFail Keep }

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex LensVert
            #pragma fragment frag

            #define EDGE_SECTORS 256
            StructuredBuffer<uint> _FtoEdgeRead;
            RWStructuredBuffer<uint> _FtoEdgeWrite : register(u1);
            float4 _FtoOpticEdge; // x = fade width (internal px; 0 = no readable measurement: no fade), y = measurement ring (px), z = black margin (px)

            // The pixel shader writes a UAV: without this the stencil test would run after the shader and pixels outside the
            // lens stencil would record their radius too.
            [earlydepthstencil]
            float4 frag(LensV2f i) : SV_Target
            {
                clip(_FtoOpticParams.z);
                float2 s = UnityPixel(i.pos);
                float2 offset = MaskOffset(s);
                float r = length(offset);

                // c per internal pixel along this pixel's radial direction: J = Jinv^-1 maps main pixels to c.
                float4 jinv = _FtoOpticMaskJinv;
                float det = jinv.x * jinv.w - jinv.y * jinv.z;
                float2 u = offset / max(r, 1e-6);
                float pixelsPerC = length(float2(jinv.w * u.x - jinv.y * u.y, jinv.x * u.y - jinv.z * u.x)) / max(abs(det), 1e-12);
                float cPerPixel = 1.0 / max(pixelsPerC, 1e-6);

                // Sector f in [0, EDGE_SECTORS]: centres at integer + 0.5. The boundary radius is interpolated between the two nearest centres.
                float f = (atan2(offset.y, offset.x) * (0.5 / UNITY_PI) + 0.5) * EDGE_SECTORS;
                float p = f - 0.5;
                float fl = floor(p);
                uint i0 = (uint)(int)fl & (EDGE_SECTORS - 1);
                uint i1 = (i0 + 1) & (EDGE_SECTORS - 1);
                float rb = 0.0;
                if (_FtoOpticEdge.x > 0.0)
                {
                    float r0 = asfloat(_FtoEdgeRead[i0]), r1 = asfloat(_FtoEdgeRead[i1]);
                    rb = r0 > 0.0 ? (r1 > 0.0 ? lerp(r0, r1, p - fl) : r0) : r1;
                }
                bool known = rb > 0.0;

                // Only the thin ring around last frame's boundary can hold the new boundary (it follows the scope by a few pixels per
                // frame), so the other pixels skip the contended atomic. Without a boundary every pixel measures.
                if (!known || rb - r < _FtoOpticEdge.y * cPerPixel)
                    InterlockedMax(_FtoEdgeWrite[(uint)min(f, EDGE_SECTORS - 1.0)], asuint(r));

                int2 t = int2(floor(s)) - int2(_FtoOpticS0.zw);
                int n = (int)_FtoOpticParams.x;
                bool inside = all(t >= 0) && all(t < n);
                float view = _FtoOpticParams.w;
                if (view > 1.5)
                {
                    float3 motion = 0;
                    if (_FtoOpticTemporal.z > 1.5) motion = float3(0.0, 0.0, 0.5);
                    else if (inside && dot(offset, offset) <= _FtoOpticTemporal.w * _FtoOpticTemporal.w)
                        motion = _FtoOpticTemporal.z > 0.5 ? float3(1.0, 0.0, 1.0) : float3(abs(MotionPixels(t)) * 0.1, 0.0);
                    return float4(motion, 1.0);
                }
                // The raw optic image, no MaskScope: the soft dark edge is applied after the upscaler (EdgeMask). Texels outside the RT
                // repeat its border; they are masked to black after the upscale. The fade above is only the last few internal pixels.
                float3 rgb = _FtoOpticTex.Load(int3(clamp(t, 0, n - 1), 0)).rgb;
                if (known) rgb *= saturate((rb - r - _FtoOpticEdge.z * cPerPixel) / (_FtoOpticEdge.x * cPerPixel));
                if (view > 0.5)
                {
                    if (inside) rgb += float3(0.0, 0.15, 0.3);
                    float2 e = abs(s - _FtoOpticFrame.xy);
                    if ((e.x < 1.0 && e.y < 12.0) || (e.y < 1.0 && e.x < 12.0)) rgb = float3(1.0, 0.0, 1.0);
                }
                return float4(rgb, 1.0);
            }
            ENDCG
        }

        // OutputOptic (output resolution, after the upscaler), drawn between the native lens passes 1 and 3 inside the lens
        // stencil: multiplies the upscaled image by the native soft dark edge, MaskScope.a * (1 - fade), exactly where the native
        // image pass would have drawn it. The edge is therefore never temporally reconstructed. The lens uses OutputOptic's
        // own projection (the global NonJitteredProj set by SSAAPropagator) and the main camera's view. Skipped together with
        // the composite (_FtoOpticParams.z < 0): the main buffer then still holds the native lens image.
        Pass
        {
            Name "EdgeMask"
            ZTest Always
            ZWrite Off
            Blend DstColor Zero
            ColorMask RGB
            Stencil { Ref 1 ReadMask 1 Comp Equal Pass Keep Fail Keep ZFail Keep }

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex EdgeVert
            #pragma fragment frag

            LensV2f EdgeVert(LensVertex v)
            {
                LensV2f o;
                o.pos = mul(NonJitteredProj, mul(UNITY_MATRIX_V, LensWorld(v.vertex)));
                o.pos.z = o.pos.w * 0.5;
                o.uvc = v.uv * 10.0 - 4.5;
                return o;
            }

            float4 frag(LensV2f i) : SV_Target
            {
                clip(_FtoOpticParams.z);
                // The sample moves radially outward by the inset (output pixels, from the screen-space derivative of c), so the
                // darkening moves inward and hides bright pixels at the rim. 0 is the native edge.
                float2 d = i.uvc - 0.5;
                float len = length(d);
                float px = length(fwidth(i.uvc)) * 0.70710678;
                float2 uv = 0.5 + d * ((len + _FtoEdgeInset * px) / max(len, 1e-5));
                float a = _FtoMaskScope.SampleLevel(sampler_linear_clamp, uv, 0).a * _FtoOpticParams.z;
                return float4(a, a, a, a);
            }
            ENDCG
        }

        // Optic camera, BeforeGBuffer. Replaces "Optic Culling Mask": near depth outside the lens disc ellipse.
        Pass
        {
            Name "DepthMask"
            ZTest Always
            ZWrite On
            ColorMask 0

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex FullscreenVert
            #pragma fragment frag

            float4 frag(FullscreenV2f i) : SV_Target
            {
                float2 t = float2(i.pos.x, _ProjectionParams.x < 0 ? i.pos.y : _ScreenParams.y - i.pos.y);
                float2 c = LensOffset(t + _FtoOpticS0.zw);
                if (dot(c, c) <= _FtoOpticParams.y * _FtoOpticParams.y) discard;
                return 0;
            }
            ENDCG
        }

        // One-time lens mesh calibration: draws the lens mesh into a float RT (no matrices, clip space is the
        // framed local plane). Each texel stores (mesh uv, local plane position) for the CPU affine fit.
        Pass
        {
            Name "Calibrate"
            ZTest Always
            ZWrite Off
            Blend Off

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag

            float4 _FtoCalibI;     // one-hot local axis mapped to RT x
            float4 _FtoCalibJ;     // one-hot local axis mapped to RT y
            float4 _FtoCalibFrame; // xy = centre along I/J, zw = framed half extents

            struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float2 local : TEXCOORD1; };

            v2f vert(appdata v)
            {
                v2f o;
                float2 p = float2(dot(v.vertex.xyz, _FtoCalibI.xyz), dot(v.vertex.xyz, _FtoCalibJ.xyz));
                o.pos = float4((p - _FtoCalibFrame.xy) / _FtoCalibFrame.zw, 0.5, 1.0);
                o.uv = v.uv;
                o.local = p;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                return float4(i.uv, i.local);
            }
            ENDCG
        }

        // Optic camera, BeforeImageEffectsOpaque. 1:1 memory-order copy of the optic's motion vectors into a
        // persistent RT-sized target (the camera's own texture does not outlive its render).
        Pass
        {
            Name "Copy"
            ZTest Always
            ZWrite Off
            Blend Off

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex FullscreenVert
            #pragma fragment frag

            Texture2D<float4> _FtoOpticSrcMotion;

            float2 frag(FullscreenV2f i) : SV_Target
            {
                return _FtoOpticSrcMotion.Load(int3(int2(i.pos.xy), 0)).xy;
            }
            ENDCG
        }

        // Main camera, AfterForwardAlpha after the composite, drawn into the main motion-vector texture: the optic
        // image's motion in main pixels, so TAA/DLSS/FSR reproject the scope content with the right vectors. Same lens stencil
        // (bit 0, from the native passes 0 and 1) as the composite: pixels of the housing, hands or weapon parts in front of
        // the lens keep their own vectors (the camera depth-stencil is bound with the motion-vector target).
        Pass
        {
            Name "Motion"
            ZTest Always
            ZWrite Off
            Blend Off
            ColorMask RG
            Stencil { Ref 1 ReadMask 1 Comp Equal Pass Keep Fail Keep ZFail Keep }

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex FullscreenVert
            #pragma fragment frag

            float4 frag(FullscreenV2f i) : SV_Target
            {
                clip(_FtoOpticParams.z);
                float2 s = UnityPixel(i.pos);
                float2 offset = MaskOffset(s);
                float radius = _FtoOpticTemporal.w;
                if (dot(offset, offset) > radius * radius) discard;
                int2 t = int2(floor(s)) - int2(_FtoOpticS0.zw);
                int n = (int)_FtoOpticParams.x;
                if (any(t < 0) || any(t >= n)) discard;
                // A vector far off-screen makes the upscaler drop history for the disc only.
                if (_FtoOpticTemporal.z > 0.5) return float4(4.0, 4.0, 0.0, 0.0);
                return float4(MotionPixels(t) / _FtoOpticFrame.zw, 0.0, 0.0);
            }
            ENDCG
        }

        // Temporal capture (docs/research/temporal-capture-format.md). 1:1 memory-order Load copy of the bound source into a capture RT:
        // no filtering, no flip, source origin (0, 0). Row r of the target is row r of the source, whatever its orientation.
        Pass
        {
            Name "CaptureCopy"
            ZTest Always
            ZWrite Off
            Blend Off

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex FullscreenVert
            #pragma fragment frag

            Texture2D<float4> _FtoCaptureSrc;

            float4 frag(FullscreenV2f i) : SV_Target
            {
                return _FtoCaptureSrc.Load(int3(int2(i.pos.xy), 0));
            }
            ENDCG
        }

        // OutputOptic (output resolution, after the upscaler), drawn between the native lens passes 1 and EdgeMask inside the lens
        // stencil, so the soft edge and the window multiply darken the reticle as natively, where it was part of the image. The
        // reticle mesh was drawn in the optic camera, with the locked unjittered projection, twice into a multisampled target that
        // covers the optic RT square, cleared black (base A) and white (cover B). Any fixed-function blend that does not read
        // destination alpha gives dst * k + m per channel with m = A and k = B - A, so ReticleScale multiplies by k and ReticleAdd
        // adds m, both weighted by the lens fade like the native image. The pixel's unjittered internal position s maps to RT
        // coordinate (s - Og) / n, the same lattice the composite placed the optic image on.
        Pass
        {
            Name "ReticleScale"
            ZTest Always
            ZWrite Off
            Blend DstColor Zero
            ColorMask RGB
            Stencil { Ref 1 ReadMask 1 Comp Equal Pass Keep Fail Keep ZFail Keep }

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex ReticleVert
            #pragma fragment frag

            float4 frag(ReticleV2f i) : SV_Target
            {
                float3 a, b;
                float fade = ReticleSample(i, a, b);
                return float4(lerp(1.0, max(b - a, 0.0), fade), 1.0);
            }
            ENDCG
        }

        Pass
        {
            Name "ReticleAdd"
            ZTest Always
            ZWrite Off
            Blend One One
            ColorMask RGB
            Stencil { Ref 1 ReadMask 1 Comp Equal Pass Keep Fail Keep ZFail Keep }

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex ReticleVert
            #pragma fragment frag

            float4 frag(ReticleV2f i) : SV_Target
            {
                float3 a, b;
                float fade = ReticleSample(i, a, b);
                return float4(a * fade, 0.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
