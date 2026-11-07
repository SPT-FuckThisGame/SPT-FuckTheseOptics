# Native viewmodel hook (camera-relative first-person viewmodel spike)

Spike. `native/ViewmodelHook.cpp` builds `FuckTheseOpticsNative.dll`, which patches `UnityPlayer.dll` so the FPS camera's
G-buffer and forward draws of the first-person viewmodel renderers use a camera-relative object matrix and a rotation-only view matrix.
Managed side: `src/FuckTheseOptics/ViewmodelCameraRelative.cs`. Shared block layout: `native/ViewmodelHook.h`.

Tags: **CONFIRMED** = read in decompiled code, disassembly or raw bytes of the analysed image; **[INFERENCE]** = reasoned from that code.

## 1. Target identity

| Item | Value |
|---|---|
| File | `$TARKOV_SPT_INSTALL/UnityPlayer.dll`, 30,817,704 bytes, SHA-256 `bf491512c0122395c4ba0316b936f22cb2d586bbf320c9417904dac3c07cc9be` |
| Build | EFT 0.16.9.40743, Unity 2022.3.43f1, x86-64 |
| PDB | `UnityPlayer_Win64_player_mono_x64.pdb`, key `BD9605D7A8BC4F21AF766D4707334ADC1` (all names below are PDB symbols) |
| PE header (read from the file) | `TimeDateStamp = 0x66BBDD84`, `SizeOfImage = 0x01E42000`, `CheckSum = 0x01D6FDB9` |
| Ghidra image base | `0x180000000`; every RVA below is `VA - 0x180000000` |

`fto_vm_install` refuses unless `TimeDateStamp` and `SizeOfImage` match and every prologue in §6 matches byte for byte; the error text
(`fto_vm_last_error`) then carries the expected and the found values.

## 2. `BatchRenderer::RenderBatch` (RVA `0x424360`)

CONFIRMED, decompile + disassembly of `0x180424360` (size 296, ends `RET` at `0x180424487`):

```
void BatchRenderer::RenderBatch(const BatchRenderer* this /*RCX*/, const BatchInstanceData* batch /*RDX*/,
                                uint64 count /*R8*/, VertexInputMasks masks /*R9D*/) const
```

* **Argument passing.** `VertexInputMasks` is a 4-byte trivially copyable value passed by value in `R9D`: `18042436a… MOV EBX,R9D`, then
  `MOV R8D,EBX` before `CALL [RSI+0x168]` and before `CALL [RSI+0x170]`. The hook therefore declares
  `(void* self, const BatchInstanceData* batch, uint64_t count, uint32_t masks)`: four register arguments, forwardable unchanged.
* **`BatchInstanceData`** is 8 bytes: `{ u32 nodeIndex @+0; u32 subMesh @+4 }` (`MOV EAX,[RDX]` for the index, `MOV R9D,[R14+4]` becomes the 4th
  argument of the node draw function; the deferred job builds it as `local_5f8`/`local_5f4`, adjacent dwords).
* **Node lookup:** `R9 = [RCX+0x180]` (RenderNodeQueue\*), `RSI = nodeIndex * 0x198 + [R9]` (`IMUL RSI,RAX,0x198; ADD RSI,[R9]`), i.e.
  `node = *(u8**)*(void**)(this+0x180) + nodeIndex*0x198`.
* **Single-draw condition:** `CMP R8,1 / JNZ …; CMP dword ptr [RCX+0x1EC],-1 / JNZ …` = `count == 1 && *(int*)(this+0x1EC) == -1`.
  `this+0x1EC != -1` is a BatchRendererGroup batch. The single branch does `GetGfxDevice()` (`CALL 0x18070cb70`),
  `dev->vtable[0x118](dev, node, node->u8[0xB4], node)` (`GfxDevice::SetWorldMatrixAndType`), then `node->fn[+0x168](queue, nodeIndex, masks, subMesh)`.
  The other branch calls `node->fn[+0x170]` (`RenderMultipleMeshes`) with instance data: the matrices come from the instance array and the node
  matrix is never uploaded, so it cannot be swapped.
* **Node identity:** `node+0x188` is the renderer's `Object::m_InstanceID` (`BaseRenderer::FlattenBasicData` @ `0x380960` stores it),
  `node+0x00..0x3F` is the world matrix that `SetWorldMatrixAndType` uploads (it receives `node` itself
  as `Matrix4x4f const&`).

## 3. All call sites of `RenderBatch` and their classification

`get_xrefs_to(0x180424360)`: 40 references = 1 data reference (`0x181d35b70`, not a call) + 39
`E8` calls. A call is 5 bytes (`*(puVar - 8) = 0x18038dd96` for the call at `0x18038dd91` in the decompiler's own return-address spill), so
return address = call address + 5. Call lines were read with `get_functions(call_context)`; in every case the call flushes the **pending batch**
(`BatchRenderer+0x150` array, `+0x160` count) accumulated by `BatchRenderer::Add`.

| Call site (VA) | Return address | Function | Class |
|---|---|---|---|
| `0x18041a666` | `0x18041a66b` | `DeferredRenderLoopJob` | **G-buffer** (flush before reflection-probe parameters, forward-flag branch) |
| `0x18041ad7f` | `0x18041ad84` | `DeferredRenderLoopJob` | **G-buffer** (flush when the reflection sample changes) |
| `0x18041b03e` | `0x18041b043` | `DeferredRenderLoopJob` | **G-buffer** (flush when pass / material state changes: the main draw site) |
| `0x18041b285` | `0x18041b28a` | `DeferredRenderLoopJob` | **G-buffer** (final flush) |
| `0x180426e14` | `0x180426e19` | `ForwardRenderLoopJob` | **Forward** |
| `0x180427313` | `0x180427318` | `ForwardRenderLoopJob` | **Forward** |
| `0x180427509` | `0x18042750e` | `ForwardRenderLoopJob` | **Forward** |
| `0x18042781d` | `0x180427822` | `ForwardRenderLoopJob` | **Forward** |
| `0x18042795d` | `0x180427962` | `ForwardRenderLoopJob` | **Forward** |
| `0x1804279ea` | `0x1804279ef` | `ForwardRenderLoopJob` | **Forward** |
| `0x180427cb7` | `0x180427cbc` | `ForwardRenderLoopJob` | **Forward** |
| `0x1804283e4` | `0x1804283e9` | `ForwardRenderLoopJob` | **Forward** (final flush) |
| `0x180428890` | `0x180428895` | `ForwardRenderLoopJob` | **Forward** |
| `0x18042c4c3`, `0x18042c58d`, `0x18042ca8d` | `+5` | `MotionVectorRenderLoopJob` | other (vanilla) |
| `0x18042f2d4`, `0x18042f49b` | `+5` | `DepthPassJob` | other (vanilla) |
| `0x18038dd91`, `0x18038df67` | `+5` | `RenderCasters` (shadow casters) | other (vanilla) |
| `0x180547335`, `0x180547500` | `+5` | `RenderShadowCasterParts` | other (vanilla) |
| `0x18055cb21`, `0x18055cc5c`, `0x18055cd42`, `0x18055ce82`, `0x18055d254`, `0x18055d4e7` | `+5` | `ScriptableRenderLoopDraw` (SRP) | other (vanilla) |
| `0x180423f03`, `0x1804240d0`, `0x1804240ef` | `+5` | `BatchRenderer::Add` (`0x423e10`) | helper, called from Deferred, Depth, Forward, RenderCasters, RenderShadowCasterParts, SRP |
| `0x1804233ec` | `0x1804233f1` | `ApplyLightmapST` (`0x423380`) | helper, called from Deferred, Forward, SRP |
| `0x18041da3a` | `+5` | `ApplyValueOnly` (`0x41d930`, LODFadeCache) | helper, called from Deferred, Depth, Forward, RenderCasters, RenderShadowCasterParts, SRP |
| `0x180423522` | `+5` | `ApplyValueOnly` (`0x423470`) | helper, called from Deferred, SRP |
| `0x18042dd46` | `+5` | `ApplyValueOnly` (`0x42dbf0`) | helper, called from RenderShadowCasterParts, SRP |
| `0x18042480a` | `+5` | `Apply` (`0x424760`, via `ApplySH` `0x425a00`) | helper, reached from the loops through `ApplySH` |
| `0x18041e75d` | `+5` | `SetLightProbeProxyVolumeParams` (`0x41e700`) | helper, called from Deferred, Forward, SRP |
| `0x18042433a` | `+5` | `RenderSingleWithPass` (`0x424120`) | helper, called from Forward, MotionVector, `ReplacementPassJob` |
| `0x18055a7f9` | `+5` | `Apply` (`0x55a6d0`) | helper (SRP) |

**Consequence (deviation from the contract's wording).** A batch is flushed by whichever `BatchRenderer` helper notices a state change, so
the viewmodel's single-draw batch is frequently flushed from a *helper* whose return address is not inside the job (the job-internal sites
above are only the "pass changed" and "end of loop" flushes). A check of `_ReturnAddress()` against the 13 job-internal return addresses alone
would miss those draws. The hook therefore classifies by *enclosing function*: the return address is compared against the byte ranges
`DeferredRenderLoopJob [0x41A1C0, 0x41B368)` and `ForwardRenderLoopJob [0x4268B0, 0x4289A0)` (`body_end` `0x41b367` is the `C3` at
`0x41b367`, verified in the raw bytes; Forward `body_end` `0x42899e`; all 13 sites lie inside), and when it is in neither the stack is walked
with `RtlCaptureStackBackTrace` (24 frames, `Add` → job is 1 helper frame, `Apply` → `ApplySH` → job is 2) and the first frame inside either
range decides. Helpers called from the depth, motion-vector, shadow and SRP loops never have a Deferred/Forward range on their stack, so those
draws stay vanilla. The stack walk runs only for single-draw batches whose node id matched the managed table (a handful per frame).

### Caller classes of skippedOtherCaller (v4)

Verified in Ghidra (UnityPlayer.dll above): `get_functions(0x180424360, callers)` lists exactly 16 calling functions: the five loop jobs `DeferredRenderLoopJob`, `ForwardRenderLoopJob`,
`MotionVectorRenderLoopJob`, `DepthPassJob`, `ScriptableRenderLoopDraw`, the shadow functions `RenderCasters` and `RenderShadowCasterParts`, and the helpers `BatchRenderer::Add`,
`ApplyLightmapST`, three `ApplyValueOnly`, `Apply` `0x424760` (via `ApplySH`), `Apply` `0x55A6D0`, `SetLightProbeProxyVolumeParams` and `RenderSingleWithPass`. Helper callers: `Add` ← Deferred, Depth,
Forward, RenderCasters, RenderShadowCasterParts, ScriptableRenderLoopDraw; `RenderSingleWithPass` ← Forward, MotionVector, `ReplacementPassJob`; all other helpers ← Deferred/Forward/SRP/shadow-parts only.

| Class (counter) | Function | RVA range `[begin, end)` | Ghidra body |
|---|---|---|---|
| G-buffer (swap) | `DeferredRenderLoopJob` | `[0x41A1C0, 0x41B368)` | size 4520 |
| Forward (swap) | `ForwardRenderLoopJob` | `[0x4268B0, 0x4289A0)` | `body_end` `0x42899E` |
| `skippedMotionVectors` | `MotionVectorRenderLoopJob` | `[0x42C430, 0x42CB20)` | size 1776 |
| `skippedDepth` | `DepthPassJob` | `[0x42EF00, 0x42F566)` | size 1638 |
| `skippedShadow` | `RenderCasters` | `[0x38D830, 0x38E30A)` | size 2778 |
| `skippedShadow` | `RenderShadowCasterParts` | `[0x547030, 0x5475C8)` | size 1432 |
| `skippedOtherJob` | `ReplacementPassJob` | `[0x42DFA0, 0x42E2CC)` | size 812 |
| `skippedOtherJob` | `ScriptableRenderLoopDraw` | `[0x55BC50, 0x55D5B6)` | size 6502 |
| `skippedUnclassified` | none of the above on the return address or the 24-frame stack walk | | |

Every body above except Forward has `size == end - begin` (one contiguous range). The swap decision is unchanged from v3: the return address, then the stack frames, are searched
for the nearest **Deferred or Forward** range first; only when there is none does the first other range found (return address first, then nearest frame) name the class.
`skippedOtherCaller` is the sum of the five class counters. `skippedUnclassified` records `lastUnclassifiedRva` (return address - image base) and
`unclassifiedTruncated` (the 24-frame buffer was full, so a job may lie deeper); a nonzero value is the evidence that G-buffer/forward draws can be misclassified as "other".
Classification reads only return addresses; no engine memory.

## 4. Device used by `RenderBatch`, view and world matrix mechanism

* `GetGfxDevice()` @ `0x18070cb70` (prologue `48 81 EC D8 00 00 00 8B 0D F3 86 4F 01 FF 15 75`): `TlsGetValue(DAT_181c05270)` (the TLS slot of
  `g_ThreadedGfxDevice`, initialiser `0x180024f40`), after a "Graphics device is null." diagnostic if null. CONFIRMED (decompile + disassembly).
* The jobified path hands every render-loop job its **own `GfxDeviceClient`** and makes it the TLS device for the job's duration. CONFIRMED:
  * `StartRenderJobs` @ `0x180429300` schedules `ForwardRenderLoopJob` through `dev->vtable[0xA48]` = `GfxDeviceClient::ExecuteAsync` @ `0x1809f1080`
    (vtable slot checked in memory: `0x1819fa8c0 → 0x1809f1080`).
  * `ExecuteAsync` (threading mode 3, jobs): `GfxDeviceClientPool::ReserveClientDevice` @ `0x1809f2890`, `client->vtable[0xA38](client, parent)` =
    `GfxDeviceClient::CopyContextDataFrom` @ `0x1809d8270` (copies the parent's `BuiltinShaderParamValues` context block, which contains the
    camera matrices, into the job client), `scratch+0x10 = client`.
  * `ExecuteAsyncSetup` @ `0x1809f0e90`: `TlsSetValue(DAT_181c05270, client)` when `client[0x2551]` (recording) is set, then runs the job callback
    `(*param_1)(param_1[1], param_1[2])` with the scratch whose `+0x10` is that client. The job reads `*(GfxDevice**)(scratch+0x10)` and
    `GetGfxDevice()`; both are the same object. So the device `RenderBatch` calls is the recording client of the job that is flushing the batch,
    and `client[0x2551] != 0` means every state change on it is appended to that job's `ThreadedStreamBuffer` (`client+0x2558`) in call order.
* `GfxDeviceClient` vtable at RVA `0x19F9E78` (dumped: `0x1819f9f90 → 0x18070dd50`, `0x1819f9f98 → 0x1809da9a0`, `0x1819f9fa0 → 0x1809daaf0`,
  `0x1819f9fa8 → 0x1809dac10`, `0x1819f9fb0 → 0x1809dad30`, `0x1819fa010 → 0x1807119b0`). Slots used:

| Slot | Function | Evidence |
|---|---|---|
| `0x118` | `GfxDevice::SetWorldMatrixAndType` `0x70dd50` (not overridden by the client) | calls `vtable[0x120]` and `vtable[0x1B8]` |
| `0x120` | `GfxDeviceClient::SetWorldMatrix` `0x9da9a0` (base `GfxDevice::SetWorldMatrix` `0x711470`) | updates cached world `this+0x1D2C`, appends opcode `0x2722` + 64 bytes when `this[0x2551]`, else forwards to the real device's slot `0x120` |
| `0x128` | `GfxDeviceClient::SetViewMatrix` `0x9daaf0` (base `0x7114b0`, D3D11 `0x8c8030`) | calls `GfxDevice::SetViewMatrix(this,m)` on the client itself (updates the client's own state), then appends opcode `0x2723` + 64 bytes when `this[0x2551]`, else forwards to the real device's slot `0x128` |
| `0x138` | `GfxDeviceClient::UpdateViewProjectionMatrix` `0x9dad30` | appends opcode `0x2725`; **not** needed after SetViewMatrix, see below |
| `0x198` | `GfxDevice::GetViewMatrix` `0x7119b0` | `return this + 0x15BC` |

* **View state read / set.** `GfxDevice::SetViewMatrix` @ `0x7114b0` (CONFIRMED decompile): `this[0x1DFC] = this[0xDC8] = 1`; view matrix →
  `this+0x15BC` (16 floats), `InvertMatrix4x4_General3D` → `this+0x15FC`, world matrix cache `this+0x1D2C` reset to identity, **view × projection
  (`this+0x157C`) recomputed into `this+0x163C`**, `this[0x1E80] |= 1`. `UpdateViewProjectionMatrix` (`0x2725`) only repeats the VP product
  and is for projection changes. So `SetViewMatrix` alone updates the derived VP that the next draw's builtin upload uses, on the client mirror
  and, when the stream opcode `0x2723` is replayed on the render thread, on the real device (whose slot `0x128` is the same function family).
  The hook reads the current view with the virtual `GetViewMatrix` (slot `0x198`), sets the rotation-only view with slot `0x128`, calls the
  original, sets the saved view back with slot `0x128`. `[INFERENCE]` that the render-thread replay of `0x2723` calls the real device's
  `SetViewMatrix`: the jump table of the `RunCommand` function @ `0x1810c1540` (class not verified) was not traced; the client's non-recording branch (`this[0x2551]==0`)
  does exactly that call (`vtable[0x128]` of `*(this+0x2548)`).
* **Per-draw ordering.** CONFIRMED: `SetViewMatrix` (opcode `0x2723`) and `SetWorldMatrix` (`0x2722`) are appended in call order to the job client's single
  `ThreadedStreamBuffer` (`client+0x2558`) by the thread running the hook, and `RenderBatch` itself issues `SetWorldMatrixAndType` before the node draw
  function. `[INFERENCE]` that the node draw function's draw reaches the same buffer (the client's `DrawBuffers` `0x1809dec60` / `0x1809df010` append
  opcodes `0x2796` / `0x2797` to it). So `SetViewMatrix(rel); orig(); SetViewMatrix(real)` brackets this batch's draw on the render thread.
* After restoring the view the hook calls `SetWorldMatrix(original node matrix)`, because `GfxDevice::SetViewMatrix` resets the cached world matrix
  to identity while a vanilla draw leaves the node's matrix behind. `SetWorldMatrixAndType` also sets the negative-scale flag (`vtable[0x1B8]`) from
  `node+0xB4`; the swap keeps rotation and scale, so the flag stays valid.
* **Sanity guards in the hook** (count as `viewRestoreFailures`, draw left vanilla): the three vtable slots must resolve to the RVAs above; after restoring,
  `GetViewMatrix` must equal the saved view bit for bit. Camera identification by view matrix is described in §7.

## 5. Builtin vectors per draw (contract v3, flags bits 2..4)

CONFIRMED (Ghidra, UnityPlayer.dll 2022.3.43f1):

* Builtin vectors live in the recording client's `BuiltinShaderParamValues` block (`GfxDevice+0xDC8`, byte 0 dirty flag, vector `i` at `+4+16*i`). `_WorldSpaceCameraPos` is index `0x24` (`SetCameraShaderProps` `0x1803D00E0` writes device+`0x100C`).
* They are **baked per pass**: `GfxDeviceClient::SetShadersMainThread` `0x9DC9D0` (opcode `0x2736`) calls `GpuProgramParameters::PrepareValues` `0x1807030C0`, which reads `GetGfxDevice()+0xDC8`. The pass is applied (`BatchRenderer::ApplyShaderPass` `0x423980`) before the batch is flushed, so writing the block inside the `RenderBatch` hook alone is too late. The real device's `BeforeDrawCall` (`0x90C940`) refreshes only matrices (world, view, VP, inverses).
* The engine's per-batch path for builtin vectors (SH, `unity_ProbesOcclusion`, `ApplyReflectionProbeVectorParams` `0x4208F0`): write the block vector, `DynamicPropertySheet::SetVectorQueued` `0x415B70` with `FastPropertyName 0x40000000|index` (flags 2) into the BatchRenderer's embedded sheet (`BatchRenderer+0x10`), then `BatchRenderer::ApplyBuiltinInstanceProps` `0x423C00` (called at the top of `BatchRenderer::Add`) does `FlushQueue` `0x62F970` and `device->vtable[0x210]` = `SetShaderPropertiesCopied` (client `0x9DC0E0`, opcode `0x2734`, recorded in order in the job stream; D3D11 replay `0x90C880` -> `PrepareOverridingValues` `0x1807035D0`, which overrides every program value parameter whose name matches).
* The hook reproduces exactly that around a swapped draw (bits 2..4 of `frame.flags`, offsets by `frame.eyeWorld`), then restores the vectors the same way. BatchRenderer layout used: `+0x00` block pointer, `+0x08` device, `+0x10` sheet, `+0x30` sheet property count, `+0x120` queued count, `+0x1A0` pass info (int16 at +2 == -1: no pass). Guards (else `builtinSkipped++`, draw swapped without offsets): block pointer == TLS device+0xDC8, `*(self+8)` == TLS device, pass info valid, sheet empty, eye within 1e7.
* Vectors offset: bit2 `_WorldSpaceCameraPos` (0x24); bit3 `unity_SpecCube0/1_ProbePosition/BoxMin/BoxMax` (0x67/0x66/0x65, 0x6B/0x6A/0x69); bit4 `_WorldSpaceLightPos0` (0x22, only w != 0) and `unity_4LightPosX0/Y0/Z0` (0x51/0x52/0x53, all four lanes). Indices from the name table at RVA `0x1BEFC30`, cross-checked with the engine's own uses of 0x24, 0x2F, 0x44..0x4A, 0x64..0x6B.
* Not offset: `unity_ProbeVolumeMin/SizeInv/WorldToObject` (volume-local, matrix), `unity_WorldToShadow[]`, `unity_ShadowSplitSpheres0..3`, `unity_ShadowFadeCenterAndType`, `_LightPositionRange` (shadow matrices/array properties; forward-pass shadows of the viewmodel stay wrong), `unity_LightPosition0..7` (view space). Deferred lighting is screen-space and unaffected.
* `[INFERENCE]` (not run): the render-thread override of a CB-resident builtin such as UnityPerCamera's `_WorldSpaceCameraPos` goes through the same path as the SH constants (UnityPerDraw); in-game check required.

### Skinned node matrix (CONFIRMED)

`SkinnedMeshRenderer::UpdateTransformInfo` `0x180530150` writes the renderer matrix (`renderer+0x40`, copied to RenderNode+0x00). `T = GetActualRootBoneFromAnyThread` `0x18052FC50` (rootBone by id at `this+0x220`, else the renderer's own transform). With bone weights (`SupportsBoneSkinning` `0x18052BE40`) the matrix is `QuaternionToMatrix(T.rotation)` with translation `T.position` and **no scale**; only a mesh without bones whose hierarchy has scale uses `T.GetLocalToWorldMatrix`. Skin matrices use `CalculateInverseGlobalMatrixNoScale(T)` (`StartGenerateMatrices` `0x18052C820`), the same frame.

### skippedNoFrameMatch (v3 diagnostics)

The device view is `Camera::GetImplicitWorldToCameraMatrix` `0x1803DB2B0` (`CalculateInverseGlobalMatrixNoScale` x diag(1,1,-1)) re-evaluated in `DoRenderLoop` -> `SetupRender` `0x1803CFDF0` (`device->SetViewMatrix(params.view)`), i.e. after onPreCull, culling and onPreRender; jitter is projection-only. A camera transform change after the managed read makes `viewOrig` stale; capture it in `onPreRender`. v3 records per-caller counts, `noMatchIdMissing`, nearest-frame delta (max and last) and the last device view.

## 6. Inline hook

Target `RenderBatch` (RVA `0x424360`), raw bytes read from the image:

```
48 89 5C 24 08          mov [rsp+8],rbx      ; +0   boundary 5
48 89 74 24 10          mov [rsp+10h],rsi    ; +5   boundary 10
48 89 7C 24 18          mov [rsp+18h],rdi    ; +10  boundary 15
41 56                   push r14             ; +15  (first byte 41 is the 16th prologue byte)
48 83 EC 50             sub rsp,50h
```

* The first 15 bytes are exactly three whole instructions, all RSP-relative stores (no RIP-relative operand, no branch), so they can be copied
  unchanged into a trampoline.
* Trampoline (64-byte `VirtualAlloc`, RW then `PAGE_EXECUTE_READ`): `[15 stolen bytes] FF 25 00 00 00 00 <target+15>` (29 bytes). It is entered by `JMP`, so
  the stack layout equals the function entry and `RSP`-relative stores behave identically. It is never freed (a hook invocation that is already running
  keeps calling it after an uninstall).
* Patch at the target: `FF 25 00 00 00 00 <hook address>` (14 bytes) + `90` (15th byte, so no half instruction remains). Absolute jumps need no ±2 GB
  allocation; `RCX/RDX/R8/R9` are untouched by `JMP [RIP+0]`.
* Install and uninstall: thread ids are collected with a Toolhelp32 thread snapshot and opened **before** any thread is suspended (no heap use
  while suspended), every other thread is suspended, `GetThreadContext(CONTEXT_CONTROL)` `Rip` must not lie in `[target, target+15)` nor in the
  trampoline, and a thread whose context cannot be read counts as inside; otherwise everything is resumed and retried after `Sleep(1)` (200 attempts,
  then `FTO_VM_E_BUSY`); then `VirtualProtect(RWX)`, write, restore protection, `FlushInstructionCache`, resume. `fto_vm_uninstall` returns the same
  status (0 = removed or not installed, `< 0` = failure with the patch still in place, text in `fto_vm_last_error`).
* Prologue verification (all 16 bytes, install refuses on any mismatch and reports expected/found bytes):

| Function | RVA | Bytes |
|---|---|---|
| `BatchRenderer::RenderBatch` | `0x424360` | `48 89 5C 24 08 48 89 74 24 10 48 89 7C 24 18 41` |
| `GetGfxDevice` | `0x70CB70` | `48 81 EC D8 00 00 00 8B 0D F3 86 4F 01 FF 15 75` |
| `DeferredRenderLoopJob` | `0x41A1C0` | `48 8B C4 48 89 50 10 48 89 48 08 55 53 57 41 54` |
| `ForwardRenderLoopJob` | `0x4268B0` | `48 8B C4 48 89 50 10 48 89 48 08 55 57 41 54 41` |

## 7. Shared block and hook body (contract v6; motion-vector additions in §9)

Review findings that forced v2: (1) the FPS camera's recording jobs can outlive `onPostRender` and the optic camera's jobs can overlap the FPS window, so
a global `armed` window is wrong; (2) two threads swapping the same `RenderNode` could leave the relative matrix stuck in it; (3) uninstall failure was
silent; (4) a failed `GetThreadContext` was treated as safe.

Layout v5 (checked by `static_assert`s in `ViewmodelHook.cpp`; the managed side mirrors every number in `ViewmodelCameraRelative.cs` and verifies them at attach): `FtoVmFrame` size 37104
(unchanged: `ready` 0, `count` 4, `flags` 8, `frameId` 12, `viewOrig` 16, `viewRel` 80, `eyeWorld` 144, `pad0` 156, `ids` 160, `relMatrix` 1184, `origMatrix` 17568, `busy` 33952,
`swapsG` 34976, `swapsF` 36000, `opticViewValid` 37024, `pad2[3]` 37028, `opticView[16]` 37040). `FtoVmShared` size 148728: `version` 0, `enabled` 4, `writeIndex` 8,
`opticWriteIndex` 12 (the v4 `pad`), `frames[4]` from 16 (`frames[0]` 16, `frames[1]` 37120, `frames[2]` 74224, `frames[3]` 111328); int64 counters from 148432 (v4 offset + 74208):
`callsArmed` 148432, `swapsGBuffer` 148440, `swapsForward` 148448, `skippedInstanced` 148456, `skippedOtherCaller` 148464, `viewRestoreFailures` 148472,
`skippedNoFrameMatch` 148480, `skippedBusy` 148488, `noMatchGBuffer` 148496, `noMatchForward` 148504, `noMatchIdMissing` 148512, `builtinOverrides` 148520,
`builtinSkipped` 148528, `noMatchOptic` 148536, `noMatchOther` 148544, `skippedShadow` 148552, `skippedDepth` 148560, `skippedMotionVectors` 148568, `skippedOtherJob` 148576,
`skippedUnclassified` 148584, `unclassifiedTruncated` 148592; `maxNodeVsOrigDelta` 148600, `lastSwapId` 148604, `maxNoMatchDelta` 148608, `lastNoMatchDelta` 148612,
`lastNoMatchCaller` 148616, `lastNoMatchFrame` 148620, `lastNoMatchFrameId` 148624, `lastNoMatchId` 148628, `lastNoMatchReason` 148632, `noMatchSeq` 148636, `noMatchLock` 148640,
`lastNoMatchOpticDelta` 148644, `lastNoMatchView[16]` 148648, `lastUnclassifiedRva` 148712, `pad3` 148716, and the v5 counter `swapsOptic` 148720 (int64, 8-byte aligned; the block ends at 148728).

v5 optic pair: frames 0/1 are the FPS pair (protocol unchanged, `writeIndex`), frames 2/3 the optic pair with its own `opticWriteIndex`. An optic frame is an ordinary frame whose `viewOrig` is the
optic camera's `worldToCameraMatrix`, `eyeWorld` its position and `relMatrix` the node matrices relative to the optic eye; `opticViewValid` stays 0 in it. Managed fills it on the optic camera's
`Camera.onPreRender` (`ready = 0`, harvest, fill, zero `busy[]`/`swapsG[]`/`swapsF[]`, `ready = 1`, `opticWriteIndex` flipped), so an optic frame is rewritten only two optic renders after it was
published (the optic camera renders at most once per Unity frame; not at all while no scope is active, in which case its last two frames stay ready and match nothing). An optic render that cannot be
described precisely publishes its frame with `count == 0` and a current `viewOrig`: native lets a ready empty frame take part in the view match (it owns no id), so it supersedes the older optic
frame with the same view instead of letting that one swap stale matrices. `swapsOptic` counts swapped draws whose chosen frame is an optic frame (a subset of `swapsGBuffer + swapsForward`).

v4 additions: per entry `swapsG[i]` / `swapsF[i]` of the frame used are incremented (Interlocked) after each completed swapped draw (managed harvests them before it zeroes a frame it refills;
`fto_vm_reset_counters` does not touch them). `opticViewValid` / `opticView` are managed-filled in FPS frames before `ready = 1`: a no-match draw whose device view equals (<= 1e-4) the `opticView` of
a ready non-empty frame with `opticViewValid` counts `noMatchOptic` (not recorded); every other no-match counts `noMatchOther` and is recorded (`skippedNoFrameMatch == noMatchOptic + noMatchOther`).
v5 classification: a draw whose view matches an optic frame that lacks the id (entry left out or empty frame) also counts `noMatchOptic` (and `noMatchIdMissing`), so `noMatchOptic` falling to about 0 for
table renderers means every optic draw of them found its entry; `noMatchIdMissing` is a subset of `noMatchOther + noMatchOptic`. `lastNoMatchOpticDelta` is the nearest optic view difference of the recorded
mismatch (-1 when no optic view was published); `lastNoMatchFrame` is an index 0..3.

Managed alternates the two frames of a pair per render of its camera. Native reads only frames with
`ready == 1`, writes only `busy[]`, `swapsG[]`, `swapsF[]` and the counters, and identifies the camera by the device's current view matrix, so no arm/disarm window is needed.

1. `enabled == 0` → original (one volatile read and a call through the trampoline).
2. `callsArmed++`. A BatchRendererGroup batch (`this+0x1EC != -1`) or `count == 0` → original. No ready frame (of the four) with `count > 0` → original.
3. `count != 1` (instanced) → original, without reading any node. The first build looked up every instance's node id here and crashed in game on 2026-11-06 (access violation reading `node+0x188`, fault offset `0x1790` in `FuckThesePhysicsNative.dll`, the library's name while the spike lived in SPT-FuckThesePhysics): instanced `BatchInstanceData` entries do not reliably index the node array. `skippedInstanced` stays 0.
4. Single draw: node id binary-searched in each ready frame's `ids` (an empty frame has none); miss in all four → original.
5. Caller classification (§3). Neither loop → `skippedOtherCaller++` plus one class counter (`skippedShadow` / `skippedDepth` / `skippedMotionVectors` / `skippedOtherJob` / `skippedUnclassified`), original.
6. Device checks (§4), then the current view is read (slot `0x198`) and compared with each ready frame's `viewOrig` (all four, empty frames included): exact float equality first, then 1e-4 per element;
   among several matches the highest `frameId` wins. No match, or the matching frame lacks the id → `skippedNoFrameMatch++` (`noMatchOptic` or `noMatchOther`), original (other cameras have a
   different view; this replaces the former 1e-3 rotation guard and the global flag). Pass disabled in the frame's `flags` (bit0 G-buffer, bit1
   forward) → original, not counted.
7. Per-entry claim `InterlockedCompareExchange(busy[i], 0 → 1)`; failure → `skippedBusy++`, original (two threads swapping the same node would each save the
   other's relative matrix as the "original"). Claimed: save the node matrix (`node+0..0x3F`) and the device view; `maxNodeVsOrigDelta = max(|node translation −
   origMatrix translation|)` by a CAS loop on the float bits; write `relMatrix[i]` into the node; `SetViewMatrix(viewRel)`; call the original; `SetViewMatrix(saved)`;
   restore the node; `SetWorldMatrix(saved node matrix)`; release `busy[i] = 0`; verify the view bit for bit (`viewRestoreFailures` on mismatch);
   `swapsGBuffer` / `swapsForward`, `swapsG[i]` / `swapsF[i]` of the frame used, `lastSwapId`.

No allocation, no locks (the install lock is not taken by the hook), no logging, no exceptions (`/EHs-c-`), straight-line code.

## 8. Known risks (not verified at runtime)

* **Shared node.** The node memory is shared by every pass of the camera. Passes running on other worker threads at the same instant (depth, motion vectors,
  shadow casters) can read `node+0x00..0x3F` while a swapped draw has the relative matrix in it. The window is the duration of one recorded draw call
  (`SkinnedMeshRenderer_InternalRender` `0x52eb20` calls `SetWorldMatrixAndType(node,…)` again inside the draw function, which is why the node itself, not
  only the device's world matrix, must carry the relative matrix). Expect rare one-frame depth / motion-vector glitches of the viewmodel; the clean
  alternative is a second hook on `SetWorldMatrixAndType` `0x70dd50` keyed by a thread-local override. Concurrent *swaps* of one node are serialised by `busy[]`.
* **Frame lifetime.** A frame must not be refilled while a recording job can still read it: managed alternates two frames and never writes a frame published
  less than one FPS render earlier. A job that straddles more than one FPS render would break that assumption.
* **View identity.** `viewOrig` must be the exact floats the engine uploads for the FPS camera (the device's view when the draws are recorded); the 1e-4
  fallback tolerates float noise only. If the view differs (matrix convention, per-eye or jitter changes), every matching draw counts `skippedNoFrameMatch`.
* **Nested jobs.** Not verified whether a worker waiting in `ujob_wait_for` can run a depth, motion-vector or shadow job on top of a Deferred/Forward job frame;
  the stack walk would then classify those draws as G-buffer/forward. The view-matrix match still excludes other cameras, but not other passes of the FPS camera.
* **Skinned hands** keep their world-space-derived bone matrices (see `$TARKOV_KB/unityplayer-native/skinned-mesh-node-matrix-root-bone.md`); only the object matrix is made relative.
* **`_WorldSpaceCameraPos`** is unchanged (§5).
* **Instanced batches are invisible.** A table renderer drawn through an instanced batch (`count > 1`) is never inspected (crash safety, §7 step 3), so it stays vanilla and is not counted by any
  native counter; only the managed per-frame `swapsG/F == 0` harvest for entries that were visible can reveal it. [INFERENCE] that such draws exist for the viewmodel.

## 9. Motion-vector pass (contract v6, flag bit 5)

Layout v6 (asserted in `ViewmodelHook.cpp`, mirrored and verified in `ViewmodelCameraRelative.cs`): `FtoVmFrame` grows to 55664 bytes (`nonJitteredVPRel` 37104, `previousVPRel` 37168, `hasPrev[256]` 37232, `swapsM[256]` 38256, `prevRelMatrix[256][16]` 39280); `FtoVmShared` frames at 16 / 55680 / 111344 / 167008, counters from 222672 (every v5 counter + 74240), `swapsOptic` 222960, new int64 `swapsMotion` 222968, `swapsMotionOptic` 222976, `motionNoFrame` 222984, `motionNoPrev` 222992, `motionFlagOff` 223000, `motionGuard` 223008, size 223016. New install error `FTO_VM_E_NAMES` -8.

Evidence (Ghidra, UnityPlayer.dll 2022.3.43f1, EFT 0.16.9.40743, 2026-11-06). Tags: CONFIRMED = decompile/disassembly read.

* **Job sheet is the BatchRenderer's own sheet. CONFIRMED.** `MotionVectorRenderLoopJob` (0x42C430): `local_358` = `BatchRenderer local_368` + 0x10; per node it does `FindPropertyIndex(sheet, name, type)` / `AddNewPropertyUninitialized(sheet, name, type, count)` (0x63AEF0; disassembly `0x42C7AF..0x42C979`: `EDX = name global, R8D = 3, R9D = 1`) for `_HasLastPositionData`, `_ForceNoMotion`, `_BlendGrassMv` (type 0) and `_NonJitteredVP` (0x181BF990C), `_PreviousVP` (0x181BF9908), `_PreviousM` (0x181BF9904) (type 3, written as 64 bytes at `buffer(sheet+0x50) + (meta(sheet+0x30)[i] & 0xFFFFF) + int(sheet+0xC8)`). When `device+0x1E14 != 0` (stereo) it writes the array properties 0x181BF9910/9914 instead (guard `motionGuard`). The three name globals are set by CRT initialisers (`dynamic_initializer_for_'kPreviousM'` 0x180019B00 and neighbours, `FastPropertyName::Init`), read at install and checked non-zero and distinct.
* **Flush then RenderBatch. CONFIRMED.** `RenderSingleWithPass` (0x424120): `ApplyMaterialPass` (returns the VertexInputMasks `param_7`), `BuildInstancingBatcher`, `ApplyBuiltinInstanceProps(this, &param_7)`, then `RenderBatch(this, {node, submesh}, 1, param_7)`; the hook's `masks` argument is that value. `ApplyBuiltinInstanceProps` (0x423C00): when the int16 at `passInfo+2 != -1` and the sheet (+0x30) or queue (+0x120) is non-empty it runs `FlushQueue`, `device->vtable[0x210](device, sheet)` (SetShaderPropertiesCopied, recorded in the job stream) and then zeroes the counts and region bases of the sheet (+0x30..+0xF8). So at `RenderBatch` the node's own three values were already flushed, the sheet is empty, and a second flush is recorded after them and before the draw.
* **Override mechanism. CONFIRMED: a matrix property, not a count-4 vector.** `PrepareOverridingValues` (0x1807035D0) -> `PrepareValueParameters<OverridingParameterPreparer>` (0x1807086E0) looks each program parameter up by name in the sheet's range of its own type and reads from that type's region: floats `sheet+0xB0`, ints `+0xB8`, vectors `+0xC0` (16 bytes per element), matrices `+0xC8` (64 bytes per element). `AddNewPropertyUninitialized` keeps names sorted per type (`FindPropertyIndex` binary-searches `[sheet+0x70+8t, sheet+0x78+8t)`). A type-2 entry named `_PreviousM` is never found by the matrix lookup, so the hook adds three type-3 properties with the engine's own function (prologue verified at install), writes the 16 floats right after each add (a later insertion moves earlier data and updates their metas), and calls `ApplyBuiltinInstanceProps` with a local copy of `masks` as pass info. `k_ElementSize` at 0x181988D88 = 4, 4, 16, 64. No stack `ShaderPropertySheet` was needed.
* **Restore decision. CONFIRMED: none.** Every node of the job re-adds all three matrices (and the floats) into the emptied sheet and flushes them through the same call before its `RenderBatch`, so the next node overrides ours; after the last node the job's device client is released and the next `SetShaders` re-bakes the program values. The node, the view and the world matrix are restored exactly as for the G-buffer swap.
* **VP form. CONFIRMED.** `GetNonJitteredViewProjectionMatrix` (0x42C1A0, mono path): projection = `Camera+0x758` when `Camera+0x554` is set (`camera.nonJitteredProjectionMatrix`), else `GetProjectionMatrix`; view = `Camera+0x80` (re-evaluated when `+0x512`); the projection goes through device vtable `+0x1B0` with `(flag, flag == 0)`, the call `GL_CUSTOM_GetGPUProjectionMatrix_Injected` (0x18008AC20) makes with `renderIntoTexture = true`; the result is `P * V` in Unity's column-major layout. `DoMotionVectorRenderLoop` (0x42CE20) writes it to `Camera+0x618` (non-stereo) after reading `_PreviousVP` from `Camera+0x5D8`; `UpdatePreviousViewProjectionMatrix` (0x1803DBCC0, from `RenderManager::UpdatePreviousFrameMatrices` 0x1803ECA70) copies `+0x618` to `+0x5D8`; `InitializePreviousViewProjectionMatrix` (0x1803DB8A0) seeds both with the same form. `camera.previousViewProjectionMatrix` (`Camera_CUSTOM_get_previousViewProjectionMatrix_Injected` 0x18006F920) reads `+0x5D8` directly, so managed can compare the engine's `_PreviousVP` with its own float-world form (report: VP form check).
* **Hook flow.** Caller class `kMotionVectors` (stack walk finds the job; `RenderSingleWithPass` is not in a job range) goes through the same device checks and view match as G-buffer / forward. Not swapped (counted in `skippedMotionVectors` and `skippedOtherCaller` plus one reason): no frame match (`motionNoFrame`), flag 32 off (`motionFlagOff`), `hasPrev == 0` (`motionNoPrev`), guards failing (`motionGuard`: sheet not empty, device mismatch, no pass, stereo), claim taken (`skippedBusy`), device vtable mismatch (`viewRestoreFailures`). Swapped: claim `busy[i]`, add and flush the three matrices, node := `relMatrix[i]`, `SetViewMatrix(viewRel)` (the MV shader rasterises with `unity_MatrixVP`, so the relative node needs the relative view), original, view / node / world restore, `swapsMotion`, `swapsM[i]`. The instanced rule and the proven-checks order are unchanged.
* **Risks (not verified in game).** The MV job can overlap the G-buffer job: a draw that loses the `busy[i]` claim stays vanilla (G-buffer draws may now lose it to a motion draw, visible as `skippedBusy`); the sheet vectors are the engine's, their capacity is retained after the flush, so the first MV draw of a job could enter the engine allocator. The previous render is assumed to be the previous Unity frame of the same camera; the engine's `_PreviousVP` update timing relative to a second render in a frame is unverified (form check reports it).
