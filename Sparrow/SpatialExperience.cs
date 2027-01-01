using System.Numerics;

namespace Sparrow;

// A failed heading is evidence about a small portion of this flight or
// dive, not about the entire vertical column or the destination.
internal sealed class SpatialExperience
{
    private const int Capacity = 12, Lifetime = 60_000;
    private readonly List<Mark> marks = new(Capacity);
    private ulong actor;
    private uint zone, instance;
    private TravelMode mode;

    internal void Bind(ulong actor,uint zone,uint instance,TravelMode mode)
    {
        if (actor == 0 || zone == 0 || mode is not (TravelMode.Flight or TravelMode.Dive))
        { Clear(); return; }
        if (this.actor == actor && this.zone == zone && this.instance == instance && this.mode == mode) return;
        marks.Clear();
        this.actor = actor;
        this.zone = zone;
        this.instance = instance;
        this.mode = mode;
    }

    internal void Clear()
    {
        actor = zone = instance = 0;
        mode = default;
        marks.Clear();
    }

    private void Expire(long now)
    {
        for (int i=marks.Count-1; i>=0; i--)
            if (now < marks[i].At || now-marks[i].At >= Lifetime) marks.RemoveAt(i);
    }

    internal void Report(Vector3 here,Vector3 next,long now)
    {
        if (actor == 0 || now < 0) return;
        var delta = next - here;
        float length = delta.Length();
        if (!(length > .15f && float.IsFinite(length))) return;
        var direction = delta / length;
        // A clear corridor may have been reduced to a single far waypoint.
        var point = here + direction * Math.Min(1.5f,length*.8f);
        if (!float.IsFinite(point.LengthSquared())) return;
        Expire(now);
        for (int i=marks.Count-1; i>=0; i--)
        {
            var old = marks[i];
            if (Vector3.DistanceSquared(old.Point,point) < 1 && Vector3.Dot(old.Direction,direction) > .94f)
                marks.RemoveAt(i);
        }
        if (marks.Count == Capacity) marks.RemoveAt(0);
        marks.Add(new(point,direction,now));
    }

    // Only two consecutive observed positions can disprove a failed
    // heading. A planned edge, a nearby pass or a warp is not evidence.
    internal void Passed(Vector3 from,Vector3 here,long now)
    {
        if (marks.Count == 0) return;
        Expire(now);
        var delta = here - from;
        float squared = delta.LengthSquared();
        if (!(squared is > 0 and <= 64)) return;
        for (int i=marks.Count-1; i>=0; i--)
            if (marks[i].Crossed(from,delta,squared,.85f,.75f)) marks.RemoveAt(i);
    }

    internal IRisk Apply(IRisk risk,long now)
    {
        Expire(now);
        return marks.Count == 0 ? risk : new Snapshot(risk,[..marks],now);
    }

    private readonly record struct Mark(Vector3 Point,Vector3 Direction,long At)
    {
        // Intersect a disc normal to the failed heading. Each forward
        // crossing costs once, even if a search subdivides the edge.
        internal bool Crossed(Vector3 from,Vector3 delta,float squared,float cosine,float radius)
        {
            float along = Vector3.Dot(delta,Direction);
            float ahead = Vector3.Dot(Point-from,Direction);
            if (!(ahead > 0 && along >= ahead && along*along >= squared*cosine*cosine)) return false;
            return Vector3.DistanceSquared(from + delta*(ahead/along),Point) < radius*radius;
        }
    }

    private sealed class Snapshot(IRisk risk,Mark[] marks,long now) : IRisk
    {
        public float Cost(Vector3 from,Vector3 to)
        {
            var delta = to-from;
            float squared = delta.LengthSquared();
            float extra = 0;
            foreach (ref readonly var mark in marks.AsSpan())
                if (mark.Crossed(from,delta,squared,.65f,1.75f))
                    extra = MathF.Max(extra,24f*(Lifetime-(now-mark.At))/Lifetime);
            return risk.Cost(from,to) + extra;
        }
    }
}
