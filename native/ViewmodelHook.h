// Shared contract between FuckTheseOpticsNative.dll and src/FuckTheseOptics/ViewmodelCameraRelative.cs.
// Debug-only spike: camera-relative first-person viewmodel via an inline hook on UnityPlayer.dll BatchRenderer::RenderBatch.
// Research and evidence: docs/research/native-viewmodel-hook.md.
#pragma once

#include <stdint.h>

#define FTO_VM_MAX 256
#define FTO_VM_VERSION 6
#define FTO_VM_FRAME_COUNT 4  // frames 0/1: the FPS camera pair, frames 2/3: the optic camera pair
#define FTO_VM_OPTIC_FIRST 2  // index of the first optic frame

// fto_vm_install error codes (negative). fto_vm_last_error() carries the details.
#define FTO_VM_E_NO_MODULE -1        // UnityPlayer.dll is not loaded in this process
#define FTO_VM_E_IMAGE -2            // UnityPlayer.dll is not the analysed build (PE timestamp / size)
#define FTO_VM_E_PROLOGUE -3         // a hooked or called function does not start with the expected bytes
#define FTO_VM_E_ALLOC -4            // trampoline allocation failed
#define FTO_VM_E_THREADS -5          // thread enumeration failed
#define FTO_VM_E_BUSY -6             // a thread kept executing inside the patched bytes
#define FTO_VM_E_PROTECT -7          // VirtualProtect on the target failed
#define FTO_VM_E_NAMES -8            // a FastPropertyName global (_PreviousM / _PreviousVP / _NonJitteredVP) is zero or not distinct

#ifdef __cplusplus
extern "C" {
#endif

// C layout, natural alignment, x64 (contract v6). Managed mirrors it with [StructLayout(LayoutKind.Sequential)] / pointer access.
//
// Four frames, two pairs. FPS pair (frames 0/1): managed, per FPS-camera onPreRender: w = writeIndex; frames[w].ready = 0 (volatile write); fill frames[w]
// (zero busy[0..count), swapsG[0..count), swapsF[0..count), swapsM[0..count) after harvesting them); frames[w].ready = 1 (release); writeIndex = 1 - w.
// Optic pair (frames 2/3): the same protocol on the optic camera's onPreRender with its own index: w = opticWriteIndex; frames[2 + w] ...;
// opticWriteIndex = 1 - w. An optic render that cannot be described precisely publishes its frame with count == 0 (viewOrig still written) so it
// supersedes the previous optic frame. A frame is rewritten only two renders of its own camera after it was published.
// Native only reads frames whose ready == 1 and never touches the frame the managed side fills next. The camera is identified by the device's
// current view matrix == frame viewOrig, not by a global flag; an optic frame is just a frame whose viewOrig is the optic camera's view. Among
// the ready frames matching the device view (empty ones included) the highest frameId wins; an empty winner leaves the draw vanilla.
// Native writes only busy[], swapsG[], swapsF[], swapsM[], the counters / diagnostics and nothing else (Interlocked*).
typedef struct FtoVmFrame {
    volatile int32_t ready;             // managed: 1 after filling (release), 0 while writing
    int32_t count;                      // managed: valid entries; ids sorted ascending (native binary-searches)
    int32_t flags;                      // managed: bit0 swap in G-buffer pass, bit1 swap in forward pass, bit2 offset _WorldSpaceCameraPos by eyeWorld,
                                        //          bit3 offset the reflection-probe boxes / positions (unity_SpecCube0/1_*), bit4 offset the light positions
                                        //          (_WorldSpaceLightPos0 when w != 0, unity_4LightPosX0/Y0/Z0); bits 2..4 apply only to swapped draws,
                                        //          bit5 (v6) swap the motion-vector object pass (MotionVectorRenderLoopJob) of entries with hasPrev
    int32_t frameId;                    // managed: Time.frameCount (diagnostics)
    float viewOrig[16];                 // managed: the camera's worldToCameraMatrix exactly as Unity uploads it for this frame (column-major); FPS camera for frames 0/1, optic camera for frames 2/3
    float viewRel[16];                  // managed: the same with translation (m03,m13,m23) zeroed
    float eyeWorld[3];                  // managed: the world position the relative matrices were made relative to (float of the double eye position)
    int32_t pad0;
    int32_t ids[FTO_VM_MAX];            // managed: Renderer.GetInstanceID() (== native Object::m_InstanceID == RenderNode+0x188)
    float relMatrix[FTO_VM_MAX][16];    // managed: camera-relative localToWorld
    float origMatrix[FTO_VM_MAX][16];   // managed: the node matrix Unity is predicted to hold (skinned with bones: TR of the root bone, no scale; otherwise localToWorldMatrix); validation only
    volatile int32_t busy[FTO_VM_MAX];  // native: per-entry claim (InterlockedCompareExchange 0 -> 1); managed zeroes it when filling
    volatile int32_t swapsG[FTO_VM_MAX];  // native: per-entry count of G-buffer draws swapped with this frame (Interlocked); managed harvests, then zeroes it when filling
    volatile int32_t swapsF[FTO_VM_MAX];  // native: the same for forward draws
    volatile int32_t opticViewValid;    // managed, FPS frames: 1 when opticView holds the optic camera's worldToCameraMatrix of this Unity frame (set before ready = 1), else 0; optic frames: always 0
    int32_t pad2[3];
    float opticView[16];                // managed, FPS frames: optic camera worldToCameraMatrix exactly as Unity uploads it (column-major); no-match draws equal to it count as noMatchOptic
    // v6: motion-vector pass inputs, all camera-relative (translation relative to the eye of the render they belong to) and in the exact form the engine
    // uploads (GPU projection of the non-jittered projection, column-major).
    float nonJitteredVPRel[16];         // managed: GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true) * viewRel of this render -> _NonJitteredVP
    float previousVPRel[16];            // managed: the same of the previous render of the same camera -> _PreviousVP (valid where hasPrev[i] != 0)
    int32_t hasPrev[FTO_VM_MAX];        // managed: 1 when prevRelMatrix[i] and previousVPRel describe the previous render of this camera (consecutive Unity frame, same camera, eye moved <= 1 m)
    volatile int32_t swapsM[FTO_VM_MAX];  // native: per-entry count of motion-vector draws swapped with this frame (Interlocked); managed harvests, then zeroes it when filling
    float prevRelMatrix[FTO_VM_MAX][16];  // managed: relMatrix of the same renderer id in the previous render of this camera (relative to that render's eye) -> _PreviousM
} FtoVmFrame;

typedef struct FtoVmShared {
    int32_t version;                    // native sets FTO_VM_VERSION
    volatile int32_t enabled;           // managed: master switch (1 = the hook may swap)
    volatile int32_t writeIndex;        // managed: index (0/1) of the FPS frame it fills next
    volatile int32_t opticWriteIndex;   // managed: index (0/1) of the optic frame (frames[2 + i]) it fills next
    FtoVmFrame frames[FTO_VM_FRAME_COUNT];
    // native-owned counters since the last fto_vm_reset_counters
    int64_t callsArmed;                 // RenderBatch calls while enabled
    int64_t swapsGBuffer;
    int64_t swapsForward;
    int64_t skippedInstanced;           // id in a ready frame but batch count != 1, or BatchRendererGroup batch
    int64_t skippedOtherCaller;         // id matched but the caller is not the G-buffer / forward render loop; total of skippedShadow + skippedDepth + skippedMotionVectors + skippedOtherJob + skippedUnclassified
    int64_t viewRestoreFailures;        // device vtable not the expected one, or the view was not restored bit for bit
    int64_t skippedNoFrameMatch;        // id in a ready frame but the device view matched no ready frame's viewOrig (other camera), or the matching frame lacks the id; total of noMatchOptic + noMatchOther
    int64_t skippedBusy;                // per-entry claim already taken (another thread is swapping the same renderer)
    int64_t noMatchGBuffer;             // skippedNoFrameMatch split by caller kind: G-buffer render loop
    int64_t noMatchForward;             //                                          forward render loop
    int64_t noMatchIdMissing;           // subset of skippedNoFrameMatch: the view matched a frame (<= 1e-4) but that frame lacks the id (also counted in noMatchOptic when that frame is an optic frame)
    int64_t builtinOverrides;           // swapped draws that offset at least one builtin vector (flags bits 2..4)
    int64_t builtinSkipped;             // flags bits 2..4 requested but the BatchRenderer / device / queue guards failed (draw still swapped without builtin offsets)
    int64_t noMatchOptic;               // subset of skippedNoFrameMatch: the view matched an optic frame (frames 2/3) that lacks the id, or (no frame matched) equals the opticView of a ready FPS frame with opticViewValid
    int64_t noMatchOther;               // subset of skippedNoFrameMatch: everything else (unknown camera view, or an FPS frame matched but lacks the id)
    // skippedOtherCaller classes: the first non-G-buffer/forward job found on the return address / stack walk (ranges: docs/research/native-viewmodel-hook.md §3)
    int64_t skippedShadow;              // RenderCasters or RenderShadowCasterParts
    int64_t skippedDepth;               // DepthPassJob
    int64_t skippedMotionVectors;       // MotionVectorRenderLoopJob draws of table renderers that were not swapped (v6: swapped ones are counted in swapsMotion instead)
    int64_t skippedOtherJob;            // ReplacementPassJob or ScriptableRenderLoopDraw
    int64_t skippedUnclassified;        // no known job on the return address or stack
    int64_t unclassifiedTruncated;      // subset of skippedUnclassified: the stack walk filled its 24-frame buffer, so a job may lie deeper
    float maxNodeVsOrigDelta;           // max |translation(node+0x00) - translation(origMatrix)| over swapped draws, metres
    int32_t lastSwapId;
    // noMatchOther diagnostics (optic-view draws are not recorded; nearest ready non-empty frame = smallest max |deviceView - viewOrig| element difference)
    float maxNoMatchDelta;              // max over all recorded mismatches of that smallest difference
    float lastNoMatchDelta;             // the same for the last recorded mismatch
    int32_t lastNoMatchCaller;          // 1 = G-buffer, 2 = forward
    int32_t lastNoMatchFrame;           // index (0..3) of the nearest frame, -1 when no frame was ready
    int32_t lastNoMatchFrameId;         // frames[nearest].frameId
    int32_t lastNoMatchId;              // renderer instance id of the draw
    int32_t lastNoMatchReason;          // 1 = the view differs from every ready frame, 2 = the view matched a frame that lacks the id (optic-view draws are not recorded)
    volatile int32_t noMatchSeq;        // seqlock: odd while a record is being written, even otherwise; read it before and after copying lastNoMatch*, accept when equal and even
    volatile int32_t noMatchLock;       // native internal try-lock of the record above
    float lastNoMatchOpticDelta;        // smallest max |deviceView - opticView| element difference over ready non-empty frames with opticViewValid, -1 when there was none
    float lastNoMatchView[16];          // device view matrix of the last recorded mismatch (column-major, the engine's float layout)
    int32_t lastUnclassifiedRva;        // RenderBatch return address - UnityPlayer base of the last skippedUnclassified draw (not seqlocked; one atomic int32)
    int32_t pad3;
    int64_t swapsOptic;                 // subset of swapsGBuffer + swapsForward: draws swapped with an optic frame (frames 2/3)
    // v6: motion-vector object pass. Every MV draw of a table renderer that is not swapped counts in skippedMotionVectors (and skippedOtherCaller) plus exactly
    // one reason below, or skippedBusy / viewRestoreFailures (device vtable) which keep their meaning.
    int64_t swapsMotion;                // MV draws swapped (node, view and the three overrides), all frames
    int64_t swapsMotionOptic;           // subset of swapsMotion drawn with an optic frame (frames 2/3)
    int64_t motionNoFrame;              // MV draw of a table id whose device view matched no ready frame, or the matching frame lacks the id
    int64_t motionNoPrev;               // frame flag bit5 set but hasPrev[i] == 0
    int64_t motionFlagOff;              // frame flag bit5 not set
    int64_t motionGuard;                // BatchRenderer / sheet / device guards failed (stereo device, device mismatch, no pass, sheet not empty)
} FtoVmShared;

__declspec(dllexport) int32_t fto_vm_install(void);          // 0 = installed; < 0 = FTO_VM_E_*; idempotent
__declspec(dllexport) int32_t fto_vm_uninstall(void);        // 0 = removed or not installed; < 0 = FTO_VM_E_* (patch still in place); the DLL stays loaded
__declspec(dllexport) FtoVmShared* fto_vm_shared(void);      // the single static shared block, valid for the process lifetime
__declspec(dllexport) const char* fto_vm_last_error(void);   // static ASCII text for the last install/uninstall error, "" if none
__declspec(dllexport) void fto_vm_reset_counters(void);

#ifdef __cplusplus
}
#endif
