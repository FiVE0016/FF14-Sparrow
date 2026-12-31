using System.Numerics;

namespace Sparrow;

internal enum TravelMode { Ground, Flight, Dive }

internal interface ITerrain
{
    bool TryStep(Vector3 from, Vector3 toward, TravelMode mode, out Vector3 point);
    bool Clear(Vector3 from, Vector3 to, TravelMode mode);
}

internal interface IRisk
{
    float Cost(Vector3 from, Vector3 to);
}
