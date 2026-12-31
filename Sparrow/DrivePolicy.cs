using System;
using System.Numerics;

namespace Sparrow;

internal static class DrivePolicy
{
    internal enum Input { Unavailable, Free, Manual, Preserve }

    // A non-zero native sample is never ours to overwrite. Typing can produce
    // transient key states without signalling that navigation should end.
    internal static Input SelectInput(bool typing, bool direct, bool key, bool axes)
    {
        if (direct || !typing && (key || axes)) return Input.Manual;
        return axes ? Input.Preserve : Input.Free;
    }

    // Heading zero points along +Z. Native air input expects pitch in radians,
    // including on a vertical leg where horizontal heading is immaterial.
    internal static bool TryAxes(Vector3 delta, float heading, bool spatial,
        out float left, out float forward, out float pitch)
    {
        left = forward = pitch = 0;
        if (!float.IsFinite(delta.LengthSquared()) || !float.IsFinite(heading)) return false;
        float horizontal = new Vector2(delta.X, delta.Z).Length();
        if (horizontal < .001f)
        {
            if (!spatial || MathF.Abs(delta.Y) < .001f) return false;
            forward = 1;
            pitch = MathF.CopySign(MathF.PI / 2, delta.Y);
            return true;
        }
        var (sin, cos) = MathF.SinCos(heading);
        left = (delta.X * cos - delta.Z * sin) / horizontal;
        forward = (delta.X * sin + delta.Z * cos) / horizontal;
        if (spatial) pitch = MathF.Atan2(delta.Y, horizontal);
        return true;
    }

    internal enum Launch { Wait, Jump, Abort }

    // Only follow a successful first jump with a second if the character really
    // left the ground. Never keep hopping after landing in a no-fly area.
    internal static Launch NextJump(int sent, long elapsed, bool jumping)
    {
        if (sent == 0) return jumping ? Launch.Abort : Launch.Jump;
        if (elapsed < 0 || elapsed >= 1800) return Launch.Abort;
        if (sent == 1 && jumping && elapsed is >= 160 and <= 750) return Launch.Jump;
        return Launch.Wait;
    }
}
