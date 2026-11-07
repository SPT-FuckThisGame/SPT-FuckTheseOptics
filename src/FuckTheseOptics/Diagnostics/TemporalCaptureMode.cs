namespace FuckTheseOptics.Diagnostics;

// Full records textures and metadata; PoseOnly records only the per-frame metadata and pose (docs/research/temporal-capture-format.md).
// The persisted setting value (Debug / TemporalCaptureMode) is the name.
internal enum TemporalCaptureMode
{
    Full,
    PoseOnly
}
