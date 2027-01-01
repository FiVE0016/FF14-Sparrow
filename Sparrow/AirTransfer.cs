using System.Numerics;

namespace Sparrow;

// The requested destination never becomes a take-off or landing pad. A pad
// only changes the active leg. Navigation tickets are held by the whole trip.
internal sealed class AirTransfer(Vector3 goal, float radius)
{
    internal enum Step { Direct, WalkOut, Approach, Descend, WalkIn }
    internal readonly Vector3 Goal = goal;
    internal readonly float Radius = radius;
    internal Step Stage;
    internal Vector3 Pad;
    internal long Since;
    internal long WaitingSince { get; set; }
    internal long ProbeAt { get; set; }
    internal bool CheckedDeparture { get; set; }
    internal bool CheckedArrival { get; set; }
    internal int Attempts;
    internal bool Departing;
    internal Vector3 Anchor;
    internal AtlasMesh.Landing[] Options = [];
    private int next;

    internal void Candidates(AtlasMesh.Landing[] options, bool departing, Vector3 anchor, IRisk risk, bool safest)
    {
        Anchor = anchor;
        Departing = departing;
        Attempts = next = 0;
        // Keep disconnected floors out of consideration. Only rank the pads
        // already connected by the reverse mesh search.
        float Cost(AtlasMesh.Landing p)
        {
            var threat = departing ? risk.Cost(anchor, p.Point) : risk.Cost(p.Point, anchor);
            return p.Score + MathF.Max(0, threat) * (safest ? 3 : 1);
        }
        Options = options.Where(p => float.IsFinite(Cost(p))).OrderBy(Cost).ToArray();
    }

    internal bool Next(Func<Vector3,Vector3?> verify, long now)
    {
        while (next < Options.Length && Attempts < 3)
        {
            var option = Options[next++];
            if (Vector3.DistanceSquared(option.Point,Anchor) < 1 ||
                verify(option.Point) is not { } p || !(Vector3.DistanceSquared(option.Point,p) <= .6f*.6f))
                continue;
            Pad = p;
            Stage = Departing ? Step.WalkOut : Step.Approach;
            Since = now;
            Attempts++;
            return true;
        }
        return false;
    }

    internal bool AtPad(Vector3 here) =>
        MathF.Abs(here.Y-Pad.Y) <= .65f &&
        new Vector2(here.X-Pad.X,here.Z-Pad.Z).LengthSquared() <= 1.2f*1.2f;

    internal bool Touchdown(Vector3 here, bool flying, bool dry) =>
        Stage is Step.Approach or Step.Descend && !flying && dry && AtPad(here);
}
