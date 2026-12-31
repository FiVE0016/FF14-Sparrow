using System;
using System.Numerics;
using static Sparrow.DrivePolicy;

namespace Sparrow;

internal static class DriveTests
{
    internal static void Run(Action<bool, string> check)
    {
        check(SelectInput(false, false, false, false) == Input.Free &&
              SelectInput(false, false, true, false) == Input.Manual &&
              SelectInput(false, false, false, true) == Input.Manual, "Movement keys and native axes take priority");
        check(SelectInput(true, false, true, false) == Input.Free &&
              SelectInput(true, false, true, true) == Input.Preserve, "Typing never cancels a route or overwrites active input");
        check(SelectInput(true, true, false, false) == Input.Manual, "Mouse, gamepad and autorun win during text entry");

        var control = new Takeover();
        control.Observe(100, true);
        check(control.Held(100) && control.Held(1800), "Native takeover survives a delayed framework update");
        control.Acknowledge();
        check(!control.Held(1800), "Only ending the interrupted session acknowledges takeover");
        control.Observe(2000, true);
        control.Acknowledge();
        check(control.Held(2449) && !control.Held(2450), "Stopping immediately still leaves a short manual input guard");
        control.Observe(3000, false);
        check(control.Held(3001) && !control.Held(3450), "Manual input while idle cannot latch forever");

        check(TryAxes(new(0, 40, 1), 0, false, out var x, out var z, out var pitch) &&
              x == 0 && z == 1 && pitch == 0, "Ground input ignores height");
        check(TryAxes(Vector3.UnitX, MathF.PI / 2, false, out x, out z, out _) &&
              MathF.Abs(x) < .0001f && MathF.Abs(z - 1) < .0001f,
              "An actor facing +X moves toward +X by moving forward");
        check(TryAxes(-Vector3.UnitZ, MathF.PI, false, out x, out z, out _) &&
              MathF.Abs(x) < .0001f && MathF.Abs(z - 1) < .0001f,
              "Legacy camera heading includes the half-turn");
        check(!TryAxes(Vector3.Zero, 0, true, out _, out _, out _) &&
              !TryAxes(Vector3.UnitY, 0, false, out _, out _, out _),
              "No horizontal input at the goal or below a different floor");
        check(!TryAxes(new(float.NaN, 0, 0), 0, true, out _, out _, out _) &&
              !TryAxes(Vector3.UnitX, float.PositiveInfinity, false, out _, out _, out _),
              "Invalid destinations and headings never create movement");

        foreach (Vector3 delta in new Vector3[] { Vector3.UnitY, -Vector3.UnitY, new(3, 4, 5), new(-8, -7, -2) })
        {
            bool matches = true;
            for (int angle = -24; angle <= 24; ++angle)
            {
                float h = angle * MathF.PI / 12;
                matches &= TryAxes(delta, h, true, out x, out z, out pitch);
                var (sin, cos) = MathF.SinCos(h);
                Vector3 world = new((x * cos + z * sin) * MathF.Cos(pitch), MathF.Sin(pitch),
                    (z * cos - x * sin) * MathF.Cos(pitch));
                matches &= Vector3.DistanceSquared(world, Vector3.Normalize(delta)) < 1e-8f;
            }
            check(matches, $"Flight and dive input reconstruct world direction {delta}");
        }

        check(NextJump(0, 0, false) == Launch.Jump && NextJump(0, 0, true) == Launch.Abort,
              "Do not interfere with an existing jump");
        check(NextJump(1, 120, true) == Launch.Wait && NextJump(1, 200, false) == Launch.Wait &&
              NextJump(1, 200, true) == Launch.Jump, "Second jump requires an actual airborne interval");
        check(NextJump(1, 800, true) == Launch.Wait && NextJump(2, 300, true) == Launch.Wait &&
              NextJump(2, 1800, false) == Launch.Abort, "Launch attempts stop after two jumps or timeout");
    }
}
