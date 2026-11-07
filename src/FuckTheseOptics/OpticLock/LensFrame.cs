using UnityEngine;

namespace FuckTheseOptics.OpticLock;

// Lens plane in mesh-local space: local(c) = O + U * (c.x - 0.5) + V * (c.y - 0.5).
internal struct LensFrame
{
    internal Vector3 O;
    internal Vector3 U;
    internal Vector3 V;
}
