// FuckTheseOpticsNative.dll: inline hook on UnityPlayer.dll BatchRenderer::RenderBatch (EFT 0.16.9.40743, Unity 2022.3.43f1, D3D11).
// For the first-person viewmodel renderers listed by managed code, the G-buffer, forward and (v6, flag bit 5) motion-vector object draws of the FPS camera
// and of the optic (scope) camera are issued with a camera-relative object matrix and a rotation-only view matrix, so no vertex passes through a ~500 m float
// world position; the motion-vector draws also get camera-relative _NonJitteredVP / _PreviousVP / _PreviousM.
// Every RVA, offset and byte pattern below is documented with its Ghidra evidence in docs/research/native-viewmodel-hook.md.
// No allocation, no locks, no logging, no exceptions on the hook path.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <tlhelp32.h>
#include <intrin.h>
#include <math.h>
#include <stddef.h>
#include <string.h>

#include "ViewmodelHook.h"

static_assert(sizeof(void*) == 8, "x64 only");
static_assert(FTO_VM_VERSION == 6, "contract version");
static_assert(offsetof(FtoVmFrame, ready) == 0, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, count) == 4, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, flags) == 8, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, frameId) == 12, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, viewOrig) == 16, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, viewRel) == 80, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, eyeWorld) == 144, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, pad0) == 156, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, ids) == 160, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, relMatrix) == 1184, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, origMatrix) == 17568, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, busy) == 33952, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, swapsG) == 34976, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, swapsF) == 36000, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, opticViewValid) == 37024, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, pad2) == 37028, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, opticView) == 37040, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, nonJitteredVPRel) == 37104, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, previousVPRel) == 37168, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, hasPrev) == 37232, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, swapsM) == 38256, "FtoVmFrame layout");
static_assert(offsetof(FtoVmFrame, prevRelMatrix) == 39280, "FtoVmFrame layout");
static_assert(sizeof(FtoVmFrame) == 55664, "FtoVmFrame layout");
static_assert(offsetof(FtoVmShared, enabled) == 4, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, writeIndex) == 8, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, opticWriteIndex) == 12, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, frames) == 16, "FtoVmShared layout");
static_assert(FTO_VM_FRAME_COUNT == 4 && FTO_VM_OPTIC_FIRST == 2, "frame pairs");
static_assert(offsetof(FtoVmShared, callsArmed) == 222672, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, swapsGBuffer) == 222680, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, swapsForward) == 222688, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedInstanced) == 222696, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedOtherCaller) == 222704, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, viewRestoreFailures) == 222712, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedNoFrameMatch) == 222720, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedBusy) == 222728, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchGBuffer) == 222736, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchForward) == 222744, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchIdMissing) == 222752, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, builtinOverrides) == 222760, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, builtinSkipped) == 222768, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchOptic) == 222776, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchOther) == 222784, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedShadow) == 222792, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedDepth) == 222800, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedMotionVectors) == 222808, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedOtherJob) == 222816, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, skippedUnclassified) == 222824, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, unclassifiedTruncated) == 222832, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, maxNodeVsOrigDelta) == 222840, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastSwapId) == 222844, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, maxNoMatchDelta) == 222848, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchDelta) == 222852, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchCaller) == 222856, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchFrame) == 222860, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchFrameId) == 222864, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchId) == 222868, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchReason) == 222872, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchSeq) == 222876, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, noMatchLock) == 222880, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchOpticDelta) == 222884, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastNoMatchView) == 222888, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, lastUnclassifiedRva) == 222952, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, pad3) == 222956, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, swapsOptic) == 222960, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, swapsMotion) == 222968, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, swapsMotionOptic) == 222976, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, motionNoFrame) == 222984, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, motionNoPrev) == 222992, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, motionFlagOff) == 223000, "FtoVmShared layout");
static_assert(offsetof(FtoVmShared, motionGuard) == 223008, "FtoVmShared layout");
static_assert(sizeof(FtoVmShared) == 223016, "FtoVmShared layout");

namespace {

// ---- Target build ------------------------------------------------------------------------------------------------------------------
// D:\Tarkov-SPT-4.1\UnityPlayer.dll, 30,817,704 bytes, PDB key BD9605D7A8BC4F21AF766D4707334ADC1.
constexpr uint32_t kImageTimeDateStamp = 0x66BBDD84;
constexpr uint32_t kImageSizeOfImage = 0x01E42000;

// RVAs (image base 0x180000000 in Ghidra).
constexpr uintptr_t kRvaRenderBatch = 0x424360;       // BatchRenderer::RenderBatch(BatchInstanceData const*, uint64, VertexInputMasks) const
constexpr uintptr_t kRvaGetGfxDevice = 0x70CB70;      // GetGfxDevice(): TlsGetValue(g_ThreadedGfxDevice)
constexpr uintptr_t kRvaDeferredJobBegin = 0x41A1C0;  // DeferredRenderLoopJob (G-buffer), last byte 0x41B367
constexpr uintptr_t kRvaDeferredJobEnd = 0x41B368;
constexpr uintptr_t kRvaForwardJobBegin = 0x4268B0;   // ForwardRenderLoopJob (forward opaque + transparent), last byte 0x42899E
constexpr uintptr_t kRvaForwardJobEnd = 0x4289A0;

// Other jobs that flush RenderBatch, only used to split skippedOtherCaller (docs/research/native-viewmodel-hook.md §3). [begin, end) = Ghidra body_start ..
// body_end + 1; every body is one contiguous range (size == end - begin).
constexpr uintptr_t kRvaMotionJobBegin = 0x42C430;     // MotionVectorRenderLoopJob, last byte 0x42CB1F
constexpr uintptr_t kRvaMotionJobEnd = 0x42CB20;
constexpr uintptr_t kRvaDepthJobBegin = 0x42EF00;      // DepthPassJob, last byte 0x42F565
constexpr uintptr_t kRvaDepthJobEnd = 0x42F566;
constexpr uintptr_t kRvaCastersBegin = 0x38D830;       // RenderCasters (shadow casters), last byte 0x38E309
constexpr uintptr_t kRvaCastersEnd = 0x38E30A;
constexpr uintptr_t kRvaCasterPartsBegin = 0x547030;   // RenderShadowCasterParts, last byte 0x5475C7
constexpr uintptr_t kRvaCasterPartsEnd = 0x5475C8;
constexpr uintptr_t kRvaReplacementJobBegin = 0x42DFA0;  // ReplacementPassJob (via RenderSingleWithPass), last byte 0x42E2CB
constexpr uintptr_t kRvaReplacementJobEnd = 0x42E2CC;
constexpr uintptr_t kRvaScriptableDrawBegin = 0x55BC50;  // ScriptableRenderLoopDraw (SRP), last byte 0x55D5B5
constexpr uintptr_t kRvaScriptableDrawEnd = 0x55D5B6;

// Device virtual functions called on the TLS GfxDevice (GfxDeviceClient vtable at RVA 0x19F9E78; the slot value must resolve to one of the
// known implementations or the draw is left untouched).
constexpr size_t kSlotSetWorldMatrix = 0x120 / 8;
constexpr size_t kSlotSetViewMatrix = 0x128 / 8;
constexpr size_t kSlotGetViewMatrix = 0x198 / 8;
constexpr uintptr_t kRvaSetWorldMatrixClient = 0x9DA9A0, kRvaSetWorldMatrixBase = 0x711470;
constexpr uintptr_t kRvaSetViewMatrixClient = 0x9DAAF0, kRvaSetViewMatrixBase = 0x7114B0, kRvaSetViewMatrixD3D11 = 0x8C8030;
constexpr uintptr_t kRvaGetViewMatrixBase = 0x7119B0;

// Engine functions called to change a builtin vector for one draw (docs/research/native-viewmodel-hook.md §5). Both are called on the recording
// thread that is inside RenderBatch, with the BatchRenderer that RenderBatch received.
constexpr uintptr_t kRvaSetVectorQueued = 0x415B70;          // DynamicPropertySheet::SetVectorQueued(FastPropertyName const&, Vector4f const&, SetFlags)
constexpr uintptr_t kRvaApplyBuiltinInstanceProps = 0x423C00;  // BatchRenderer::ApplyBuiltinInstanceProps(PassInfo&): FlushQueue + device->SetShaderPropertiesCopied(sheet)

// Motion-vector pass (contract v6, docs/research/native-viewmodel-hook.md §9). MotionVectorRenderLoopJob (0x42C430) writes _NonJitteredVP, _PreviousVP and
// _PreviousM as type-3 (matrix) properties of the BatchRenderer's own embedded sheet before every RenderSingleWithPass; ApplyBuiltinInstanceProps flushes
// and empties that sheet right before RenderBatch. The hook adds the same three properties with its own values and flushes again.
constexpr uintptr_t kRvaAddNewProperty = 0x63AEF0;        // ShaderPropertySheet::AddNewPropertyUninitialized(FastPropertyName, ShaderPropertySheetType, uint)
constexpr uintptr_t kRvaNamePreviousM = 0x1BF9904;        // ShaderLab::FastPropertyName kPreviousM (CRT initialiser 0x180019B00)
constexpr uintptr_t kRvaNamePreviousVP = 0x1BF9908;       // kPreviousVP
constexpr uintptr_t kRvaNameNonJitteredVP = 0x1BF990C;    // kNonJitteredVP
constexpr uint32_t kSheetTypeMatrix = 3;                  // ShaderPropertySheetType: 0 float, 1 int, 2 vector, 3 matrix (k_ElementSize at 0x181988D88 = 4, 4, 16, 64)
constexpr size_t kSheetMetaOffset = 0x30;                 // sheet: uint64 meta per property (bits 0..19 offset in its type region, bits 20.. count)
constexpr size_t kSheetDataOffset = 0x50;                 // sheet: byte buffer holding all type regions
constexpr size_t kSheetRegionBase = 0xB0;                 // sheet: int64 region start per type (0xB0 + 8 * type)
constexpr size_t kDeviceStereoOffset = 0x1E14;            // GfxDevice int32 != 0: stereo instancing; the MV job then writes the array properties instead

// BatchRenderer / RenderNodeQueue / RenderNode layout.
constexpr size_t kBatchQueueOffset = 0x180;     // BatchRenderer::m_Queue (RenderNodeQueue*), *queue == RenderNode array
constexpr size_t kBatchBrgIndexOffset = 0x1EC;  // int, -1 when not a BatchRendererGroup batch
constexpr size_t kNodeStride = 0x198;
constexpr size_t kNodeIdOffset = 0x188;         // renderer instance id (int32)

// BatchRenderer (== ApplyBuiltinInstanceProperty) layout used by the builtin-vector path, verified against BatchRenderer::Add / ApplyValueOnly /
// SetSHConstants / ApplyBuiltinInstanceProps decompilations (§5). The pointers are checked against the TLS device before anything is written.
constexpr size_t kBatchBlockOffset = 0x00;        // BuiltinShaderParamValues* == GfxDevice + 0xDC8 of the recording client
constexpr size_t kBatchDeviceOffset = 0x08;       // GfxDevice*
constexpr size_t kBatchSheetOffset = 0x10;        // DynamicPropertySheet (embedded)
constexpr size_t kBatchSheetCountOffset = 0x30;   // sheet+0x20: number of properties pending in the sheet
constexpr size_t kBatchQueueCountOffset = 0x120;  // sheet+0x110: number of queued values
constexpr size_t kBatchPassInfoOffset = 0x1A0;    // second argument of ApplyBuiltinInstanceProps; the int16 at +2 is -1 when no pass is active
constexpr size_t kDeviceBlockOffset = 0xDC8;      // GfxDevice::m_BuiltinParamValues
constexpr size_t kBlockVectorsOffset = 4;         // byte 0 is the dirty flag, then 16 bytes per builtin vector index
constexpr uint32_t kBuiltinVectorNameBase = 0x40000000;  // FastPropertyName of builtin vector i is 0x40000000 | i

// Builtin vector indices (InitializeBuiltinShaderParamNames table at RVA 0x1BEFC30, entry i = index i; checked against the engine's own uses of
// 0x24 = _WorldSpaceCameraPos @ device+0x100C, 0x2F = unity_ProbesOcclusion, 0x44..0x4A = SH, 0x64..0x6B = ApplyReflectionProbeVectorParams).
constexpr int kVecWorldSpaceLightPos0 = 0x22;
constexpr int kVecWorldSpaceCameraPos = 0x24;
constexpr int kVec4LightPosX0 = 0x51, kVec4LightPosY0 = 0x52, kVec4LightPosZ0 = 0x53;
constexpr int kVecSpecCube0BoxMax = 0x65, kVecSpecCube0BoxMin = 0x66, kVecSpecCube0ProbePosition = 0x67;
constexpr int kVecSpecCube1BoxMax = 0x69, kVecSpecCube1BoxMin = 0x6A, kVecSpecCube1ProbePosition = 0x6B;

struct BatchInstanceData {
    uint32_t nodeIndex;
    uint32_t subMesh;
};
static_assert(sizeof(BatchInstanceData) == 8, "BatchInstanceData");

// ---- Prologues ---------------------------------------------------------------------------------------------------------------------
constexpr size_t kStolenBytes = 15;  // mov [rsp+8],rbx / mov [rsp+10h],rsi / mov [rsp+18h],rdi: three RSP-relative movs, boundaries 5/10/15
constexpr size_t kAbsJmpBytes = 14;  // FF 25 00 00 00 00 <imm64>
constexpr size_t kPatchBytes = kStolenBytes;  // 14-byte jump + one NOP so no half instruction stays behind

struct PrologueCheck {
    const char* name;
    uintptr_t rva;
    uint8_t bytes[16];
};

const PrologueCheck kChecks[] = {
    {"RenderBatch", kRvaRenderBatch, {0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x48, 0x89, 0x7C, 0x24, 0x18, 0x41}},
    {"GetGfxDevice", kRvaGetGfxDevice, {0x48, 0x81, 0xEC, 0xD8, 0x00, 0x00, 0x00, 0x8B, 0x0D, 0xF3, 0x86, 0x4F, 0x01, 0xFF, 0x15, 0x75}},
    {"DeferredRenderLoopJob", kRvaDeferredJobBegin, {0x48, 0x8B, 0xC4, 0x48, 0x89, 0x50, 0x10, 0x48, 0x89, 0x48, 0x08, 0x55, 0x53, 0x57, 0x41, 0x54}},
    {"ForwardRenderLoopJob", kRvaForwardJobBegin, {0x48, 0x8B, 0xC4, 0x48, 0x89, 0x50, 0x10, 0x48, 0x89, 0x48, 0x08, 0x55, 0x57, 0x41, 0x54, 0x41}},
    {"SetVectorQueued", kRvaSetVectorQueued, {0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x08, 0x48, 0x89, 0x70, 0x10, 0x57, 0x48, 0x81, 0xEC, 0x90}},
    {"ApplyBuiltinInstanceProps", kRvaApplyBuiltinInstanceProps, {0x40, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x66, 0x83, 0x7A, 0x02, 0xFF, 0x48, 0x8B, 0xF9, 0x48, 0x8B}},
    {"AddNewPropertyUninitialized", kRvaAddNewProperty, {0x48, 0x89, 0x5C, 0x24, 0x10, 0x44, 0x89, 0x44, 0x24, 0x18, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41}},
};

// ---- State -------------------------------------------------------------------------------------------------------------------------
typedef void(__fastcall* RenderBatchFn)(void* self, const BatchInstanceData* batch, uint64_t count, uint32_t masks);
typedef void*(__cdecl* GetGfxDeviceFn)(void);
typedef void(__fastcall* SetMatrixFn)(void* device, const float* matrix);
typedef const float*(__fastcall* GetMatrixFn)(void* device);
typedef void(__fastcall* SetVectorQueuedFn)(void* sheet, const uint32_t* name, const float* vector, uint32_t flags);
typedef uint8_t(__fastcall* ApplyBuiltinInstancePropsFn)(void* batch, void* passInfo);
typedef int(__fastcall* AddNewPropertyFn)(void* sheet, uint32_t name, uint32_t type, uint32_t count);

alignas(16) FtoVmShared g_shared = {FTO_VM_VERSION};

SRWLOCK g_lock = SRWLOCK_INIT;
volatile LONG g_installed = 0;
uintptr_t g_base = 0;
uint8_t* g_target = nullptr;
uint8_t* g_trampoline = nullptr;  // never freed: threads may still be inside the hook calling the original after uninstall
uint8_t g_originalBytes[kPatchBytes];
GetGfxDeviceFn g_getGfxDevice = nullptr;
SetVectorQueuedFn g_setVectorQueued = nullptr;
ApplyBuiltinInstancePropsFn g_applyBuiltinInstanceProps = nullptr;
AddNewPropertyFn g_addNewProperty = nullptr;
uint32_t g_nameNonJitteredVP = 0, g_namePreviousVP = 0, g_namePreviousM = 0;  // FastPropertyName ids, read at install
RenderBatchFn g_original = nullptr;
char g_error[384];

constexpr int kMaxThreads = 2048;
DWORD g_threadIds[kMaxThreads];
HANDLE g_threads[kMaxThreads];
int g_threadCount = 0;

// ---- Error text (no CRT formatting, no heap) ---------------------------------------------------------------------------------------
struct ErrorWriter {
    size_t length = 0;
    void Add(const char* text) {
        while (*text && length + 1 < sizeof(g_error)) g_error[length++] = *text++;
        g_error[length] = 0;
    }
    void AddHexBytes(const uint8_t* bytes, size_t count) {
        static const char digits[] = "0123456789ABCDEF";
        for (size_t i = 0; i < count && length + 4 < sizeof(g_error); i++) {
            if (i) g_error[length++] = ' ';
            g_error[length++] = digits[bytes[i] >> 4];
            g_error[length++] = digits[bytes[i] & 15];
        }
        g_error[length] = 0;
    }
    void AddHex32(uint32_t value) {
        uint8_t b[4] = {uint8_t(value >> 24), uint8_t(value >> 16), uint8_t(value >> 8), uint8_t(value)};
        Add("0x");
        AddHexBytes(b, 4);
    }
};

// ---- Thread freeze (MinHook style, no heap use while threads are suspended) ----------------------------------------------------------
bool EnumerateThreads() {
    g_threadCount = 0;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snapshot == INVALID_HANDLE_VALUE) return false;
    THREADENTRY32 entry;
    entry.dwSize = sizeof(entry);
    const DWORD pid = GetCurrentProcessId(), self = GetCurrentThreadId();
    bool ok = Thread32First(snapshot, &entry) != FALSE;
    while (ok) {
        if (entry.th32OwnerProcessID == pid && entry.th32ThreadID != self && g_threadCount < kMaxThreads) g_threadIds[g_threadCount++] = entry.th32ThreadID;
        entry.dwSize = sizeof(entry);
        ok = Thread32Next(snapshot, &entry) != FALSE;
    }
    CloseHandle(snapshot);
    return true;
}

// Suspends every other thread. Returns 1 when a thread's RIP lies in [lo1,hi1) or [lo2,hi2) or its context could not be read, 0 when none does.
// Threads stay suspended either way.
int FreezeThreads(uintptr_t lo1, uintptr_t hi1, uintptr_t lo2, uintptr_t hi2) {
    int opened = 0;
    for (int i = 0; i < g_threadCount; i++) {
        HANDLE h = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, g_threadIds[i]);
        if (h) g_threads[opened++] = h;
    }
    g_threadCount = opened;
    int kept = 0;
    for (int i = 0; i < g_threadCount; i++) {
        if (SuspendThread(g_threads[i]) == static_cast<DWORD>(-1)) CloseHandle(g_threads[i]);
        else g_threads[kept++] = g_threads[i];
    }
    g_threadCount = kept;
    int inside = 0;
    for (int i = 0; i < g_threadCount; i++) {
        CONTEXT context;
        context.ContextFlags = CONTEXT_CONTROL;
        // A thread whose context cannot be read might be inside the patched bytes: treat it as inside (the caller retries).
        if (!GetThreadContext(g_threads[i], &context)) {
            inside = 1;
            continue;
        }
        const uintptr_t rip = static_cast<uintptr_t>(context.Rip);
        if ((rip >= lo1 && rip < hi1) || (rip >= lo2 && rip < hi2)) inside = 1;
    }
    return inside;
}

void UnfreezeThreads() {
    for (int i = 0; i < g_threadCount; i++) {
        ResumeThread(g_threads[i]);
        CloseHandle(g_threads[i]);
    }
    g_threadCount = 0;
}

bool WriteCode(uint8_t* destination, const uint8_t* source, size_t length) {
    DWORD old = 0;
    if (!VirtualProtect(destination, length, PAGE_EXECUTE_READWRITE, &old)) return false;
    memcpy(destination, source, length);
    DWORD ignored = 0;
    VirtualProtect(destination, length, old, &ignored);
    FlushInstructionCache(GetCurrentProcess(), destination, length);
    return true;
}

void WriteAbsoluteJump(uint8_t* at, uintptr_t destination) {
    at[0] = 0xFF;
    at[1] = 0x25;
    at[2] = at[3] = at[4] = at[5] = 0;
    memcpy(at + 6, &destination, sizeof(destination));
}

// Writes kPatchBytes at the target while every other thread is suspended and outside the affected bytes (and outside the trampoline).
int ApplyPatch(const uint8_t* bytes) {
    const uintptr_t t = reinterpret_cast<uintptr_t>(g_target), tramp = reinterpret_cast<uintptr_t>(g_trampoline);
    for (int attempt = 0; attempt < 200; attempt++) {
        if (!EnumerateThreads()) {
            ErrorWriter().Add("CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD) failed");
            return FTO_VM_E_THREADS;
        }
        int result = 0;
        if (FreezeThreads(t, t + kPatchBytes, tramp, tramp + kStolenBytes + kAbsJmpBytes) == 0) {
            if (!WriteCode(g_target, bytes, kPatchBytes)) result = FTO_VM_E_PROTECT;
            UnfreezeThreads();
            if (result) ErrorWriter().Add("VirtualProtect failed on the RenderBatch prologue");
            return result;
        }
        UnfreezeThreads();
        Sleep(1);
    }
    ErrorWriter().Add("a thread stayed inside the RenderBatch prologue or trampoline for 200 attempts");
    return FTO_VM_E_BUSY;
}

// ---- Hook --------------------------------------------------------------------------------------------------------------------------
enum Caller { kOther = 0, kGBuffer = 1, kForward = 2, kShadow = 3, kDepth = 4, kMotionVectors = 5, kOtherJob = 6 };  // kOther: no known job found

__declspec(noinline) Caller ClassifyAddress(uintptr_t address) {
    const uintptr_t rva = address - g_base;
    if (rva >= kRvaDeferredJobBegin && rva < kRvaDeferredJobEnd) return kGBuffer;
    if (rva >= kRvaForwardJobBegin && rva < kRvaForwardJobEnd) return kForward;
    if (rva >= kRvaMotionJobBegin && rva < kRvaMotionJobEnd) return kMotionVectors;
    if (rva >= kRvaDepthJobBegin && rva < kRvaDepthJobEnd) return kDepth;
    if ((rva >= kRvaCastersBegin && rva < kRvaCastersEnd) || (rva >= kRvaCasterPartsBegin && rva < kRvaCasterPartsEnd)) return kShadow;
    if ((rva >= kRvaReplacementJobBegin && rva < kRvaReplacementJobEnd) || (rva >= kRvaScriptableDrawBegin && rva < kRvaScriptableDrawEnd)) return kOtherJob;
    return kOther;
}

// RenderBatch is flushed from BatchRenderer helpers (Add, ApplyLightmapST, ApplyValueOnly, ...) as often as from the render loop job
// itself, so the direct return address is checked first and the stack is walked for the enclosing job otherwise. The swap decision is
// unchanged from v3: the nearest G-buffer / forward job anywhere on the stack wins. Only when there is none the first other job found
// (direct return address first, then nearest frame) names the class of the skipped draw. Addresses only; no engine memory is read.
constexpr USHORT kStackFrames = 24;

__declspec(noinline) Caller ClassifyCaller(uintptr_t returnAddress, bool* truncated) {
    *truncated = false;
    Caller other = ClassifyAddress(returnAddress);
    if (other == kGBuffer || other == kForward) return other;
    void* frames[kStackFrames];
    const USHORT n = RtlCaptureStackBackTrace(1, kStackFrames, frames, nullptr);
    for (USHORT i = 0; i < n; i++) {
        const Caller c = ClassifyAddress(reinterpret_cast<uintptr_t>(frames[i]));
        if (c == kGBuffer || c == kForward) return c;
        if (other == kOther) other = c;
    }
    *truncated = other == kOther && n == kStackFrames;
    return other;
}

inline int FindId(const FtoVmFrame* frame, int n, int32_t id) {
    int lo = 0, hi = n - 1;
    while (lo <= hi) {
        const int mid = (lo + hi) >> 1;
        const int32_t v = frame->ids[mid];
        if (v == id) return mid;
        if (v < id) lo = mid + 1;
        else hi = mid - 1;
    }
    return -1;
}

inline bool ViewMatches(const float* a, const float* b, float tolerance) {
    for (int i = 0; i < 16; i++) {
        const float d = a[i] - b[i];
        if (!(d <= tolerance && d >= -tolerance)) return false;
    }
    return true;
}

inline bool KnownSlot(void** vtable, size_t slot, uintptr_t a, uintptr_t b, uintptr_t c) {
    const uintptr_t rva = reinterpret_cast<uintptr_t>(vtable[slot]) - g_base;
    return rva == a || rva == b || (c != 0 && rva == c);
}

inline void RaiseMax(volatile float* maximum, float value) {
    if (value != value) value = 3.402823466e+38f;
    volatile LONG* bits = reinterpret_cast<volatile LONG*>(maximum);
    LONG current = *bits;
    for (;;) {
        float currentValue;
        memcpy(&currentValue, &current, sizeof(currentValue));
        if (!(value > currentValue)) return;
        LONG desired;
        memcpy(&desired, &value, sizeof(desired));
        const LONG previous = InterlockedCompareExchange(bits, desired, current);
        if (previous == current) return;
        current = previous;
    }
}

inline float MaxAbsDiff(const float* a, const float* b) {
    float m = 0.0f;
    for (int i = 0; i < 16; i++) {
        float d = a[i] - b[i];
        if (d != d) return 3.402823466e+38f;
        if (d < 0.0f) d = -d;
        if (d > m) m = d;
    }
    return m;
}

// True when the view equals (<= 1e-4 per element, the same tolerance as the FPS fallback) the optic view published in a ready non-empty FPS frame.
inline bool MatchesOpticView(const FtoVmFrame* frames, const int* n, const float* view) {
    for (int f = 0; f < FTO_VM_FRAME_COUNT; f++) {
        if (n[f] > 0 && frames[f].opticViewValid && ViewMatches(view, frames[f].opticView, 1e-4f)) return true;
    }
    return false;
}

// Diagnostics of an unexplained skippedNoFrameMatch event (noMatchOther; optic-view draws are not recorded): the nearest ready frame's largest element
// difference and, under a try-lock (a concurrent writer just loses its record), the device view itself. Reasons: 1 = the view differs from every ready
// frame, 2 = the view matched a frame lacking the id.
__declspec(noinline) void RecordNoMatch(FtoVmShared* s, const FtoVmFrame* frames, const int* n, const float* view, Caller caller, int32_t id, int reason) {
    int nearest = -1;
    float best = 3.402823466e+38f;
    for (int f = 0; f < FTO_VM_FRAME_COUNT; f++) {
        if (n[f] <= 0) continue;
        const float d = MaxAbsDiff(view, frames[f].viewOrig);
        if (nearest < 0 || d < best) {
            nearest = f;
            best = d;
        }
    }
    float opticBest = -1.0f;
    for (int f = 0; f < FTO_VM_FRAME_COUNT; f++) {
        if (n[f] <= 0 || !frames[f].opticViewValid) continue;
        const float d = MaxAbsDiff(view, frames[f].opticView);
        if (opticBest < 0.0f || d < opticBest) opticBest = d;
    }
    RaiseMax(&s->maxNoMatchDelta, best);
    if (InterlockedCompareExchange(reinterpret_cast<volatile LONG*>(&s->noMatchLock), 1, 0) != 0) return;
    InterlockedIncrement(reinterpret_cast<volatile LONG*>(&s->noMatchSeq));  // odd: record in progress
    s->lastNoMatchDelta = best;
    s->lastNoMatchOpticDelta = opticBest;
    s->lastNoMatchCaller = caller == kGBuffer ? 1 : 2;
    s->lastNoMatchFrame = nearest;
    s->lastNoMatchFrameId = nearest >= 0 ? frames[nearest].frameId : 0;
    s->lastNoMatchId = id;
    s->lastNoMatchReason = reason;
    memcpy(s->lastNoMatchView, view, sizeof(s->lastNoMatchView));
    InterlockedIncrement(reinterpret_cast<volatile LONG*>(&s->noMatchSeq));  // even: record complete
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->noMatchLock), 0);
}

// ---- Per-draw builtin vectors ------------------------------------------------------------------------------------------------------
// The builtin vectors (_WorldSpaceCameraPos, unity_SpecCube*, ...) live in the recording client's BuiltinShaderParamValues block and are baked into
// the SetShaders packet when the pass is applied, which happens before RenderBatch. The engine changes them per batch exactly like this (ApplyValueOnly,
// SetSHConstants, ApplyReflectionProbeVectorParams): write the block vector, DynamicPropertySheet::SetVectorQueued(0x40000000 | index), and the next
// BatchRenderer::ApplyBuiltinInstanceProps flushes the sheet with device->SetShaderPropertiesCopied (recorded in order into the job's stream, replayed on
// the render thread through GpuProgramParameters::PrepareOverridingValues). The hook does the same around the swapped draw and restores afterwards.
constexpr int kMaxBuiltinVectors = 12;

struct BuiltinPlan {
    uint8_t* batch;
    uint8_t* block;
    int count;
    int index[kMaxBuiltinVectors];
    float saved[kMaxBuiltinVectors][4];
    float next[kMaxBuiltinVectors][4];
};

inline uint8_t* BlockVector(uint8_t* block, int index) { return block + kBlockVectorsOffset + static_cast<size_t>(index) * 16; }

// mode 0: xyz -= eye (w kept); 1: the same only when w != 0 (a point/spot light, not a direction); 2..4: all four lanes -= eye[mode - 2] (unity_4LightPosX/Y/Z0).
void PlanVector(BuiltinPlan* plan, int index, int mode, const float* eye) {
    if (plan->count >= kMaxBuiltinVectors) return;
    float current[4];
    memcpy(current, BlockVector(plan->block, index), sizeof(current));
    float next[4] = {current[0], current[1], current[2], current[3]};
    if (mode <= 1) {
        if (mode == 1 && current[3] == 0.0f) return;
        next[0] -= eye[0];
        next[1] -= eye[1];
        next[2] -= eye[2];
    } else {
        const float e = eye[mode - 2];
        next[0] -= e;
        next[1] -= e;
        next[2] -= e;
        next[3] -= e;
    }
    const int slot = plan->count++;
    plan->index[slot] = index;
    memcpy(plan->saved[slot], current, sizeof(current));
    memcpy(plan->next[slot], next, sizeof(next));
}

inline void QueueBuiltinVector(uint8_t* batch, int index, const float* value) {
    const uint32_t name[2] = {kBuiltinVectorNameBase | static_cast<uint32_t>(index), 0};
    alignas(16) float vector[4];
    memcpy(vector, value, sizeof(vector));
    g_setVectorQueued(batch + kBatchSheetOffset, name, vector, 2);
}

// Returns 1 when the plan was sent to the device, 0 when there was nothing to offset, -1 when a guard failed (nothing written).
int BeginBuiltinOffsets(void* self, void* device, int32_t flags, const float* eye, BuiltinPlan* plan) {
    plan->count = 0;
    uint8_t* const batch = static_cast<uint8_t*>(self);
    uint8_t* const block = *reinterpret_cast<uint8_t**>(batch + kBatchBlockOffset);
    // The block and the device pointer inside the BatchRenderer must be the TLS device's own (proves the layout), no pass-less state, nothing
    // pending in the sheet (it would be flushed early), and a sane eye position.
    if (block != static_cast<uint8_t*>(device) + kDeviceBlockOffset || *reinterpret_cast<void**>(batch + kBatchDeviceOffset) != device) return -1;
    if (*reinterpret_cast<const int16_t*>(batch + kBatchPassInfoOffset + 2) == -1) return -1;
    if (*reinterpret_cast<const uint64_t*>(batch + kBatchSheetCountOffset) != 0 || *reinterpret_cast<const uint64_t*>(batch + kBatchQueueCountOffset) != 0) return -1;
    for (int k = 0; k < 3; k++) {
        if (!(eye[k] > -1.0e7f && eye[k] < 1.0e7f)) return -1;
    }
    plan->batch = batch;
    plan->block = block;
    if (flags & 4) PlanVector(plan, kVecWorldSpaceCameraPos, 0, eye);
    if (flags & 8) {
        PlanVector(plan, kVecSpecCube0ProbePosition, 0, eye);
        PlanVector(plan, kVecSpecCube0BoxMin, 0, eye);
        PlanVector(plan, kVecSpecCube0BoxMax, 0, eye);
        PlanVector(plan, kVecSpecCube1ProbePosition, 0, eye);
        PlanVector(plan, kVecSpecCube1BoxMin, 0, eye);
        PlanVector(plan, kVecSpecCube1BoxMax, 0, eye);
    }
    if (flags & 16) {
        PlanVector(plan, kVecWorldSpaceLightPos0, 1, eye);
        PlanVector(plan, kVec4LightPosX0, 2, eye);
        PlanVector(plan, kVec4LightPosY0, 3, eye);
        PlanVector(plan, kVec4LightPosZ0, 4, eye);
    }
    if (plan->count == 0) return 0;
    for (int k = 0; k < plan->count; k++) {
        memcpy(BlockVector(block, plan->index[k]), plan->next[k], sizeof(plan->next[k]));
        QueueBuiltinVector(batch, plan->index[k], plan->next[k]);
    }
    block[0] = 1;
    g_applyBuiltinInstanceProps(batch, batch + kBatchPassInfoOffset);
    return 1;
}

void EndBuiltinOffsets(BuiltinPlan* plan) {
    for (int k = 0; k < plan->count; k++) {
        memcpy(BlockVector(plan->block, plan->index[k]), plan->saved[k], sizeof(plan->saved[k]));
        QueueBuiltinVector(plan->batch, plan->index[k], plan->saved[k]);
    }
    plan->block[0] = 1;
    g_applyBuiltinInstanceProps(plan->batch, plan->batch + kBatchPassInfoOffset);
}

// ---- Motion-vector pass (contract v6) ----------------------------------------------------------------------------------------------
// MotionVectorRenderLoopJob (0x42C430) fills _NonJitteredVP, _PreviousVP and _PreviousM (FastPropertyNames kNonJitteredVP / kPreviousVP / kPreviousM) as
// type-3 matrix properties of the BatchRenderer's own embedded sheet (batch + 0x10, the job's `local_358` = BatchRenderer `local_368` + 0x10) for every node,
// then RenderSingleWithPass (0x424120) -> ApplyMaterialPass -> BuildInstancingBatcher -> ApplyBuiltinInstanceProps (flush through device slot 0x210 and empty
// the sheet) -> RenderBatch(this, {node, submesh}, 1, passInfo): the draw is recorded after that flush, so a second flush of the same three properties with
// the camera-relative values overrides them for exactly this draw. The property type matters: GpuProgramParameters::PrepareOverridingValues looks every
// matrix parameter up by name in the sheet's type-3 range (PrepareValueParameters<OverridingParameterPreparer> 0x1807086e0, matrices at sheet+0xC8), so a
// count-4 vector entry (type 2) is never found and the property has to be added as a matrix. The three properties are added with the engine's own
// AddNewPropertyUninitialized exactly as the job does; the sheet's vectors keep their capacity after ApplyBuiltinInstanceProps zeroes the counts, so the
// engine's allocator is not entered in steady state.
inline void CountMotionSkip(FtoVmShared* s, volatile LONG64* reason) {
    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->skippedOtherCaller));
    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->skippedMotionVectors));
    if (reason) InterlockedIncrement64(reason);
}

// The sheet must be empty (RenderSingleWithPass just flushed it), the pass must be valid (the masks argument is the VertexInputMasks ApplyMaterialPass returned:
// ApplyBuiltinInstanceProps resets the sheet without flushing when its int16 at +2 is -1), the BatchRenderer must record on the TLS device, and the device must
// not be in stereo instancing (the job writes the array properties then).
inline bool MotionGuardsHold(void* self, void* device, uint32_t masks) {
    const uint8_t* const batch = static_cast<const uint8_t*>(self);
    if (*reinterpret_cast<void* const*>(batch + kBatchDeviceOffset) != device) return false;
    if ((masks >> 16) == 0xFFFFu) return false;
    if (*reinterpret_cast<const uint64_t*>(batch + kBatchSheetCountOffset) != 0 || *reinterpret_cast<const uint64_t*>(batch + kBatchQueueCountOffset) != 0) return false;
    return *reinterpret_cast<const int32_t*>(static_cast<const uint8_t*>(device) + kDeviceStereoOffset) == 0;
}

// Adds one matrix property and copies the 16 floats in at once: a later insertion by name moves the data of earlier properties of the same buffer (the engine
// updates their metas), so a pointer is only valid until the next AddNewPropertyUninitialized. Same sequence as 0x42C818..0x42C979.
void SetSheetMatrix(uint8_t* sheet, uint32_t name, const float* matrix) {
    const int index = g_addNewProperty(sheet, name, kSheetTypeMatrix, 1);
    const uint64_t* const meta = *reinterpret_cast<uint64_t* const*>(sheet + kSheetMetaOffset);
    uint8_t* const data = *reinterpret_cast<uint8_t* const*>(sheet + kSheetDataOffset);
    const int offset = static_cast<int>(meta[index] & 0xFFFFF) + *reinterpret_cast<const int*>(sheet + kSheetRegionBase + kSheetTypeMatrix * 8);
    memcpy(data + offset, matrix, 16 * sizeof(float));
}

void ApplyMotionOverrides(void* self, uint32_t masks, const FtoVmFrame* frame, int index) {
    uint8_t* const batch = static_cast<uint8_t*>(self);
    uint8_t* const sheet = batch + kBatchSheetOffset;
    SetSheetMatrix(sheet, g_nameNonJitteredVP, frame->nonJitteredVPRel);
    SetSheetMatrix(sheet, g_namePreviousVP, frame->previousVPRel);
    SetSheetMatrix(sheet, g_namePreviousM, frame->prevRelMatrix[index]);
    uint32_t passInfo = masks;
    g_applyBuiltinInstanceProps(batch, &passInfo);
}

void __fastcall HookRenderBatch(void* self, const BatchInstanceData* batch, uint64_t count, uint32_t masks) {
    FtoVmShared* const s = &g_shared;
    if (s->enabled == 0) {
        g_original(self, batch, count, masks);
        return;
    }
    const uintptr_t returnAddress = reinterpret_cast<uintptr_t>(_ReturnAddress());
    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->callsArmed));

    uint8_t* const base = static_cast<uint8_t*>(self);
    if (count == 0 || *reinterpret_cast<const int32_t*>(base + kBatchBrgIndexOffset) != -1) {
        g_original(self, batch, count, masks);
        return;
    }
    // Only published frames are read; the frame managed code fills next has ready == 0 and is never touched here. A ready frame with count == 0 still
    // takes part in the view match (an optic render that could not be described supersedes the previous optic frame) but owns no id.
    FtoVmFrame* const frames = s->frames;
    bool ready[FTO_VM_FRAME_COUNT];
    int n[FTO_VM_FRAME_COUNT];
    bool any = false;
    for (int f = 0; f < FTO_VM_FRAME_COUNT; f++) {
        ready[f] = frames[f].ready != 0;
        n[f] = ready[f] ? frames[f].count : 0;
        if (n[f] > FTO_VM_MAX) n[f] = FTO_VM_MAX;
        if (n[f] < 0) n[f] = 0;
        any = any || n[f] > 0;
    }
    if (!any) {
        g_original(self, batch, count, masks);
        return;
    }
    // Instanced batches (count > 1) take RenderMultipleMeshes, which never reads the node matrix. Their BatchInstanceData
    // entries are not guaranteed to index the node array (crash 2026-11-06: AV reading node+0x188 here), so they are not
    // inspected at all; skippedInstanced stays 0.
    if (count != 1) {
        g_original(self, batch, count, masks);
        return;
    }

    uint8_t* const nodes = **reinterpret_cast<uint8_t***>(base + kBatchQueueOffset);
    uint8_t* const node = nodes + static_cast<size_t>(batch->nodeIndex) * kNodeStride;
    const int32_t id = *reinterpret_cast<const int32_t*>(node + kNodeIdOffset);
    int index[FTO_VM_FRAME_COUNT];
    bool found = false;
    for (int f = 0; f < FTO_VM_FRAME_COUNT; f++) {
        index[f] = FindId(&frames[f], n[f], id);
        found = found || index[f] >= 0;
    }
    if (!found) {
        g_original(self, batch, count, masks);
        return;
    }

    bool stackTruncated;
    const Caller caller = ClassifyCaller(returnAddress, &stackTruncated);
    const bool motion = caller == kMotionVectors;
    if (caller != kGBuffer && caller != kForward && !motion) {
        InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->skippedOtherCaller));
        volatile LONG64* counter;
        switch (caller) {
            case kShadow: counter = &s->skippedShadow; break;
            case kDepth: counter = &s->skippedDepth; break;
            case kOtherJob: counter = &s->skippedOtherJob; break;
            default:
                counter = &s->skippedUnclassified;
                InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->lastUnclassifiedRva), static_cast<LONG>(returnAddress - g_base));
                if (stackTruncated) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->unclassifiedTruncated));
                break;
        }
        InterlockedIncrement64(counter);
        g_original(self, batch, count, masks);
        return;
    }

    // The device RenderBatch itself draws through: GetGfxDevice() == TLS g_ThreadedGfxDevice == this job's GfxDeviceClient.
    void* const device = g_getGfxDevice();
    void** const vtable = device ? *static_cast<void***>(device) : nullptr;
    if (!vtable || !KnownSlot(vtable, kSlotSetWorldMatrix, kRvaSetWorldMatrixClient, kRvaSetWorldMatrixBase, 0) ||
        !KnownSlot(vtable, kSlotSetViewMatrix, kRvaSetViewMatrixClient, kRvaSetViewMatrixBase, kRvaSetViewMatrixD3D11) ||
        !KnownSlot(vtable, kSlotGetViewMatrix, kRvaGetViewMatrixBase, 0, 0)) {
        InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->viewRestoreFailures));
        if (motion) CountMotionSkip(s, nullptr);
        g_original(self, batch, count, masks);
        return;
    }
    const SetMatrixFn setWorld = reinterpret_cast<SetMatrixFn>(vtable[kSlotSetWorldMatrix]);
    const SetMatrixFn setView = reinterpret_cast<SetMatrixFn>(vtable[kSlotSetViewMatrix]);
    const GetMatrixFn getView = reinterpret_cast<GetMatrixFn>(vtable[kSlotGetViewMatrix]);

    alignas(16) float savedView[16];
    alignas(16) float savedNode[16];
    memcpy(savedView, getView(device), sizeof(savedView));

    // The camera is identified by its view matrix: a camera's draws carry exactly the matrix managed code published as viewOrig, FPS camera in frames 0/1
    // and optic camera in frames 2/3 (exact compare first, then a 1e-4 per-element fallback; the highest frameId among the matches wins). Every other
    // camera has a different view; a view that equals a published opticView is counted as noMatchOptic and not recorded. Motion-vector draws use the same
    // match (the MV job's device view is a byte copy of the camera's context, docs §9) but keep their own counters.
    int chosen = -1;
    for (int pass = 0; pass < 2 && chosen < 0; pass++) {
        const float tolerance = pass == 0 ? 0.0f : 1e-4f;
        for (int f = 0; f < FTO_VM_FRAME_COUNT; f++) {
            if (!ready[f] || !ViewMatches(savedView, frames[f].viewOrig, tolerance)) continue;
            if (chosen < 0 || frames[f].frameId - frames[chosen].frameId > 0) chosen = f;
        }
    }
    if (chosen < 0 || index[chosen] < 0) {
        if (motion) {
            CountMotionSkip(s, &s->motionNoFrame);
        } else {
            InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->skippedNoFrameMatch));
            InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(caller == kGBuffer ? &s->noMatchGBuffer : &s->noMatchForward));
            if (chosen >= 0) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->noMatchIdMissing));
            if (chosen >= FTO_VM_OPTIC_FIRST || (chosen < 0 && MatchesOpticView(frames, n, savedView))) {
                InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->noMatchOptic));
            } else {
                InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->noMatchOther));
                RecordNoMatch(s, frames, n, savedView, caller, id, chosen < 0 ? 1 : 2);
            }
        }
        g_original(self, batch, count, masks);
        return;
    }
    FtoVmFrame* const frame = &frames[chosen];
    const int i = index[chosen];
    const int32_t flags = frame->flags;
    if (motion) {
        // Reasons in this order: flag off, nothing to describe the previous render with, guards (BatchRenderer / sheet / device) not holding.
        volatile LONG64* reason = nullptr;
        if (!(flags & 32)) reason = reinterpret_cast<volatile LONG64*>(&s->motionFlagOff);
        else if (!frame->hasPrev[i]) reason = reinterpret_cast<volatile LONG64*>(&s->motionNoPrev);
        else if (!MotionGuardsHold(self, device, masks)) reason = reinterpret_cast<volatile LONG64*>(&s->motionGuard);
        if (reason) {
            CountMotionSkip(s, reason);
            g_original(self, batch, count, masks);
            return;
        }
    } else if ((caller == kGBuffer && !(flags & 1)) || (caller == kForward && !(flags & 2))) {
        g_original(self, batch, count, masks);
        return;
    }

    // Per-entry claim: two threads swapping the same RenderNode would each save the other's relative matrix as the "original".
    if (InterlockedCompareExchange(reinterpret_cast<volatile LONG*>(&frame->busy[i]), 1, 0) != 0) {
        InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->skippedBusy));
        if (motion) CountMotionSkip(s, nullptr);
        g_original(self, batch, count, masks);
        return;
    }

    memcpy(savedNode, node, sizeof(savedNode));
    {
        const float* const orig = frame->origMatrix[i];
        const float dx = savedNode[12] - orig[12], dy = savedNode[13] - orig[13], dz = savedNode[14] - orig[14];
        RaiseMax(&s->maxNodeVsOrigDelta, sqrtf(dx * dx + dy * dy + dz * dz));
    }

    // G-buffer / forward: builtin vectors first, so the stream reads: [SetShaderPropertiesCopied(offsets)] [SetViewMatrix(rel)] [world matrix + draw]
    // [SetViewMatrix(real)] [world matrix] [SetShaderPropertiesCopied(restore)].
    // Motion vectors: [SetShaderPropertiesCopied(_NonJitteredVP, _PreviousVP, _PreviousM)] [SetViewMatrix(rel)] [world matrix + draw] [SetViewMatrix(real)]
    // [world matrix]; no restore, the job rewrites and flushes all three for its next node (docs §9).
    BuiltinPlan plan;
    plan.count = 0;
    int builtinState = 0;
    if (motion) {
        ApplyMotionOverrides(self, masks, frame, i);
    } else {
        const int32_t builtinFlags = flags & (4 | 8 | 16);
        if (builtinFlags) {
            builtinState = BeginBuiltinOffsets(self, device, builtinFlags, frame->eyeWorld, &plan);
            if (builtinState > 0) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->builtinOverrides));
            else if (builtinState < 0) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->builtinSkipped));
        }
    }

    memcpy(node, frame->relMatrix[i], sizeof(savedNode));
    setView(device, frame->viewRel);
    g_original(self, batch, count, masks);
    setView(device, savedView);
    memcpy(node, savedNode, sizeof(savedNode));
    // SetViewMatrix resets the device's cached world matrix to identity; give it back the one a vanilla draw leaves behind.
    setWorld(device, savedNode);
    if (builtinState > 0) EndBuiltinOffsets(&plan);
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&frame->busy[i]), 0);

    if (memcmp(getView(device), savedView, sizeof(savedView)) != 0) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->viewRestoreFailures));
    if (motion) {
        InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->swapsMotion));
        if (chosen >= FTO_VM_OPTIC_FIRST) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->swapsMotionOptic));
        InterlockedIncrement(reinterpret_cast<volatile LONG*>(&frame->swapsM[i]));
    } else {
        InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(caller == kGBuffer ? &s->swapsGBuffer : &s->swapsForward));
        if (chosen >= FTO_VM_OPTIC_FIRST) InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(&s->swapsOptic));
        InterlockedIncrement(reinterpret_cast<volatile LONG*>(caller == kGBuffer ? &frame->swapsG[i] : &frame->swapsF[i]));
    }
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->lastSwapId), id);
}

// ---- Install -----------------------------------------------------------------------------------------------------------------------
int InstallLocked() {
    g_error[0] = 0;
    const HMODULE module = GetModuleHandleW(L"UnityPlayer.dll");
    if (!module) {
        ErrorWriter().Add("UnityPlayer.dll is not loaded in this process");
        return FTO_VM_E_NO_MODULE;
    }
    const uint8_t* const base = reinterpret_cast<const uint8_t*>(module);
    const IMAGE_DOS_HEADER* const dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    const IMAGE_NT_HEADERS64* const nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->FileHeader.TimeDateStamp != kImageTimeDateStamp || nt->OptionalHeader.SizeOfImage != kImageSizeOfImage) {
        ErrorWriter w;
        w.Add("UnityPlayer.dll is not the analysed build: TimeDateStamp ");
        w.AddHex32(nt->FileHeader.TimeDateStamp);
        w.Add(" (expected ");
        w.AddHex32(kImageTimeDateStamp);
        w.Add("), SizeOfImage ");
        w.AddHex32(nt->OptionalHeader.SizeOfImage);
        w.Add(" (expected ");
        w.AddHex32(kImageSizeOfImage);
        w.Add(")");
        return FTO_VM_E_IMAGE;
    }
    for (const PrologueCheck& check : kChecks) {
        if (memcmp(base + check.rva, check.bytes, sizeof(check.bytes)) != 0) {
            ErrorWriter w;
            w.Add("prologue mismatch at ");
            w.Add(check.name);
            w.Add(" (UnityPlayer.dll+");
            w.AddHex32(static_cast<uint32_t>(check.rva));
            w.Add("): expected ");
            w.AddHexBytes(check.bytes, sizeof(check.bytes));
            w.Add(", found ");
            w.AddHexBytes(base + check.rva, sizeof(check.bytes));
            return FTO_VM_E_PROLOGUE;
        }
    }

    // The FastPropertyName ids are assigned by CRT initialisers (kPreviousM 0x180019B00 and its two neighbours) when UnityPlayer.dll loads, so they are set long
    // before a plugin installs the hook; zero or equal ids mean the layout is not the analysed one.
    const uint32_t previousM = *reinterpret_cast<const uint32_t*>(base + kRvaNamePreviousM);
    const uint32_t previousVP = *reinterpret_cast<const uint32_t*>(base + kRvaNamePreviousVP);
    const uint32_t nonJitteredVP = *reinterpret_cast<const uint32_t*>(base + kRvaNameNonJitteredVP);
    if (previousM == 0 || previousVP == 0 || nonJitteredVP == 0 || previousM == previousVP || previousM == nonJitteredVP || previousVP == nonJitteredVP) {
        ErrorWriter w;
        w.Add("FastPropertyName globals not initialised or not distinct: _PreviousM ");
        w.AddHex32(previousM);
        w.Add(", _PreviousVP ");
        w.AddHex32(previousVP);
        w.Add(", _NonJitteredVP ");
        w.AddHex32(nonJitteredVP);
        return FTO_VM_E_NAMES;
    }

    g_base = reinterpret_cast<uintptr_t>(base);
    g_target = const_cast<uint8_t*>(base) + kRvaRenderBatch;
    g_getGfxDevice = reinterpret_cast<GetGfxDeviceFn>(const_cast<uint8_t*>(base) + kRvaGetGfxDevice);
    g_setVectorQueued = reinterpret_cast<SetVectorQueuedFn>(const_cast<uint8_t*>(base) + kRvaSetVectorQueued);
    g_applyBuiltinInstanceProps = reinterpret_cast<ApplyBuiltinInstancePropsFn>(const_cast<uint8_t*>(base) + kRvaApplyBuiltinInstanceProps);
    g_addNewProperty = reinterpret_cast<AddNewPropertyFn>(const_cast<uint8_t*>(base) + kRvaAddNewProperty);
    g_nameNonJitteredVP = nonJitteredVP;
    g_namePreviousVP = previousVP;
    g_namePreviousM = previousM;

    if (!g_trampoline) {
        // Allocated before any thread is suspended. Stolen prologue + absolute jump back to target+15.
        uint8_t* const memory = static_cast<uint8_t*>(VirtualAlloc(nullptr, 64, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        if (!memory) {
            ErrorWriter().Add("VirtualAlloc for the trampoline failed");
            return FTO_VM_E_ALLOC;
        }
        memcpy(memory, g_target, kStolenBytes);
        WriteAbsoluteJump(memory + kStolenBytes, reinterpret_cast<uintptr_t>(g_target) + kStolenBytes);
        DWORD old = 0;
        if (!VirtualProtect(memory, 64, PAGE_EXECUTE_READ, &old)) {
            VirtualFree(memory, 0, MEM_RELEASE);
            ErrorWriter().Add("VirtualProtect for the trampoline failed");
            return FTO_VM_E_ALLOC;
        }
        FlushInstructionCache(GetCurrentProcess(), memory, 64);
        g_trampoline = memory;
    }
    g_original = reinterpret_cast<RenderBatchFn>(g_trampoline);

    uint8_t patch[kPatchBytes];
    memcpy(g_originalBytes, g_target, kPatchBytes);
    WriteAbsoluteJump(patch, reinterpret_cast<uintptr_t>(&HookRenderBatch));
    patch[kAbsJmpBytes] = 0x90;
    const int result = ApplyPatch(patch);
    if (result == 0) InterlockedExchange(&g_installed, 1);
    return result;
}

}  // namespace

extern "C" {

__declspec(dllexport) int32_t fto_vm_install(void) {
    AcquireSRWLockExclusive(&g_lock);
    const int result = g_installed ? 0 : InstallLocked();
    ReleaseSRWLockExclusive(&g_lock);
    return result;
}

__declspec(dllexport) int32_t fto_vm_uninstall(void) {
    AcquireSRWLockExclusive(&g_lock);
    int result = 0;
    if (g_installed) {
        g_error[0] = 0;
        // A hook invocation already running keeps calling the (never freed) trampoline; only the entry patch is removed.
        result = ApplyPatch(g_originalBytes);
        if (result == 0) InterlockedExchange(&g_installed, 0);
    }
    ReleaseSRWLockExclusive(&g_lock);
    return result;
}

__declspec(dllexport) FtoVmShared* fto_vm_shared(void) { return &g_shared; }

__declspec(dllexport) const char* fto_vm_last_error(void) { return g_error; }

__declspec(dllexport) void fto_vm_reset_counters(void) {
    FtoVmShared* const s = &g_shared;
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->callsArmed), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->swapsGBuffer), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->swapsForward), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedInstanced), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedOtherCaller), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->viewRestoreFailures), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedNoFrameMatch), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedBusy), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->noMatchGBuffer), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->noMatchForward), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->noMatchIdMissing), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->builtinOverrides), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->builtinSkipped), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->noMatchOptic), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->noMatchOther), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->swapsOptic), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->swapsMotion), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->swapsMotionOptic), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->motionNoFrame), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->motionNoPrev), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->motionFlagOff), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->motionGuard), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedShadow), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedDepth), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedMotionVectors), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedOtherJob), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->skippedUnclassified), 0);
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&s->unclassifiedTruncated), 0);
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->lastUnclassifiedRva), 0);
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->maxNoMatchDelta), 0);
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->maxNodeVsOrigDelta), 0);
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&s->lastSwapId), 0);
}

}  // extern "C"
