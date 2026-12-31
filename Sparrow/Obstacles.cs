using System.Numerics;

namespace Sparrow;

internal enum Obstruction { Collision, NoProgress, Jump, WaterEntry, Shore }

// A short-lived planning cost for an unsuccessful direction. Never stores
// tickets, requests or movement permissions. Coordinates remain in memory.
internal sealed class Obstacles
{
    private readonly record struct Edge(Vector3 Point, Vector3 Direction, long At, Obstruction Type)
    {
        internal long Lifetime => Type is Obstruction.Collision or Obstruction.WaterEntry ? 90000 : 60000;
    }
    private readonly List<Edge> edges = [];
    private ulong owner;
    private uint world, zone, instance;
    private Vector3 goal;
    private bool projected;
    private long budgetUntil;
    private Vector3 exhaustedAt;
    internal int Count => edges.Count;
    internal bool Bound => owner != 0;
    internal bool Empty => edges.Count == 0 && budgetUntil == 0;

    internal void Clear()
    {
        edges.Clear();
        owner = world = zone = instance = 0;
        goal = default;
        exhaustedAt = default;
        budgetUntil = 0;
    }

    internal void Check(ulong player, uint server, uint area, uint copy, long now)
    {
        if (owner != player || world != server || zone != area || instance != copy)
        { Clear(); return; }
        for (int i = edges.Count - 1; i >= 0; i--)
            if (now < edges[i].At || now-edges[i].At >= edges[i].Lifetime) edges.RemoveAt(i);
        if (now >= budgetUntil) budgetUntil = 0;
    }

    internal Obstacles? Bind(ulong player, uint server, uint area, uint copy, Vector3 target, long now,bool flag = false)
    {
        Check(player,server,area,copy,now);
        if (player == 0 || server == 0 || area == 0 || !float.IsFinite(target.LengthSquared()))
        { Clear(); return null; }
        if (owner == 0 || projected != flag || new Vector2(goal.X-target.X,goal.Z-target.Z).LengthSquared() > 9 ||
            !flag && MathF.Abs(goal.Y-target.Y) > 1)
        {
            Clear();
            owner = player;
            world = server;
            zone = area;
            instance = copy;
            projected = flag;
            goal = target; // Keep the original anchor even across small successive target changes.
        }
        return this;
    }

    // Exhaustion does not prove the existence of a wall. Only vary the
    // search scale on a later request near the same start.
    internal void Exhausted(Vector3 here,long now)
    {
        if (!Bound) return;
        exhaustedAt = here;
        budgetUntil = now + 90000;
    }

    internal bool Widen(Vector3 from,long now) => now < budgetUntil &&
        MathF.Abs(from.Y-exhaustedAt.Y) < 2 && Vector3.DistanceSquared(from,exhaustedAt) <= 12*12;

    internal void Report(Vector3 from, Vector3 to, Obstruction type, long now)
    {
        if (owner == 0) return;
        var line = to-from;
        float distance = new Vector2(line.X,line.Z).Length();
        if (!(distance > .15f && distance <= 8.01f)) return;
        float fraction = MathF.Min(.9f,1.1f/distance);
        var point = from + line*fraction;
        if (!float.IsFinite(point.LengthSquared())) return;
        if (edges.Count == 16) edges.RemoveAt(0);
        edges.Add(new(point,new(line.X/distance,0,line.Z/distance),now,type));
    }

    internal bool JumpFailedHere(Vector3 here,long now)
    {
        foreach(var edge in edges)
            if(edge.Type==Obstruction.Jump && now-edge.At is >=0 and <30000 &&
                Vector3.DistanceSquared(here,edge.Point)<3.5f*3.5f) return true;
        return false;
    }

    // Freeze costs for a single search, so queue priorities remain coherent
    // while time advances. Repeated reports nearby widen the detour, but
    // retreating and moving sideways remain possible.
    internal IRisk Apply(IRisk risk,long now,bool swimming=false)
    {
        if (edges.Count == 0) return risk;
        List<Mark> marks = [];
        foreach (var edge in edges)
        {
            if (swimming != (edge.Type == Obstruction.Shore)) continue;
            float weight = 1 - (float)(now-edge.At)/edge.Lifetime;
            if (!(weight is > 0 and <= 1)) continue;
            int nearby = 0;
            foreach (var other in edges)
                if (now-other.At < other.Lifetime && MathF.Abs(edge.Point.Y-other.Point.Y) < 1 &&
                    Vector3.DistanceSquared(edge.Point,other.Point) < 64) nearby++;
            float radius = MathF.Min(6.5f,1.25f + .95f*(nearby-1));
            // Keep a narrow core closed on the next attempt, then soften
            // the penalty. A side step and the reverse direction stay open.
            bool hard = edge.Type is Obstruction.NoProgress or Obstruction.WaterEntry or Obstruction.Shore &&
                now-edge.At < (edge.Type==Obstruction.WaterEntry ? 60000 : 27000);
            marks.Add(new(edge.Point,edge.Direction,radius,weight*(edge.Type == Obstruction.Collision ? 400 : 240),hard));
        }
        return marks.Count == 0 ? risk : new Avoidance(risk,[..marks]);
    }

    private readonly record struct Mark(Vector3 Point,Vector3 Direction,float Radius,float Cost,bool Hard);

    private sealed class Avoidance(IRisk risk,Mark[] marks) : IRisk
    {
        public float Cost(Vector3 from,Vector3 to)
        {
            float extra = 0;
            foreach (var mark in marks)
            {
                float start = Vector3.Dot(mark.Point-from,mark.Direction);
                float length = Vector3.Dot(to-from,mark.Direction);
                if (!(start > 0 && length >= start)) continue;
                var offset = Vector3.Lerp(from,to,start/length)-mark.Point;
                if (MathF.Abs(offset.Y) >= 1) continue;
                float lateral = offset.X*offset.X + offset.Z*offset.Z;
                if (mark.Hard && lateral < 1.1f*1.1f) return float.PositiveInfinity;
                if (lateral < mark.Radius*mark.Radius) extra = MathF.Max(extra,mark.Cost);
            }
            return risk.Cost(from,to)+extra;
        }
    }
}
