using UnityEngine;

namespace FuckTheseOptics.OpticLock;

// Lens disc as seen by the main camera. S0 is the disc centre in main pixels; J = d pixel / d c (row-major
// m00,m01,m10,m11) and Jinv its inverse, where c is the lens camTex uv with c = 0.5 at the disc centre.
internal struct LensGeometry
{
    internal Vector2 S0;
    internal Vector4 J;
    internal Vector4 Jinv;
    internal float MarginC;
    internal Vector2 Half;
    internal int Need;
}
