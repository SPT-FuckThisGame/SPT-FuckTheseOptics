using UnityEngine;

namespace FuckTheseOptics.OpticLock;

// Read-only view for the temporal capture (docs/research/temporal-capture-format.md). Valid at the main camera's pre-cull,
// after OpticLockIntegration's own postfix ran. OpticColor and OpticMotion are persistent targets owned by OpticLockIntegration.
internal struct OpticLockCaptureState
{
    internal int Size;
    internal int OgX;
    internal int OgY;
    internal int OgPrevX;
    internal int OgPrevY;
    internal bool Discontinuity;
    internal bool RenderedThisFrame;
    internal Vector2 S0Optic;
    internal Vector2 S0Main;
    internal Vector2 Jitter;
    internal Vector4 JOptic;
    internal Vector4 JMain;
    internal float MaskRadius;
    internal RenderTexture OpticColor;
    internal RenderTexture OpticMotion;
}
