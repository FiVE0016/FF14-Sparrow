using System.Numerics;

namespace Sparrow;

internal static class FactoryDrop
{
    internal static bool Allowed(Vector3 here, Vector3 end)
    {
        bool Lane(Vector3 at, float stop, float width) =>
            Vector3.DistanceSquared(end, at with { Z = stop }) <= .01f &&
            Math.Abs(here.X - at.X) < width && Math.Abs(here.Y - at.Y) < 1.6f &&
            here.Z <= at.Z + 1.6f && here.Z > stop - .3f;
        return Lane(new(-500,484.25f,221),215,1.8f) || Lane(new(-500,424.25f,25),17,1.8f) ||
            Lane(new(-558.0682f,383.3f,-139),-142.05f,.8f);
    }
}

// Calculate only. No movement, no background scene access, and never report a
// partial path as a complete ground route to combat or travel callers.
internal sealed class GroundSearch
{
    private readonly ITerrain terrain;
    private readonly IRisk risk;
    private readonly Vector3 goal;
    private readonly float tolerance;
    private readonly List<Vector3> chain = [];
    private Vector3 cursor;
    private Planner? planner;
    private bool finished;
    private Task<Vector3[]>? global;
    private Vector3[] candidate=[];
    private int current;
    internal IReadOnlyList<Vector3> Result { get; private set; } = [];

    internal GroundSearch(ITerrain terrain, IRisk risk, Vector3 start, Vector3 goal, float tolerance = .45f,
        AtlasMesh? mesh=null,CancellationToken cancel=default)
    {
        this.terrain = terrain;
        this.risk = risk;
        cursor = start;
        this.goal = goal;
        this.tolerance = tolerance;
        if(mesh!=null && Vector3.DistanceSquared(start,goal)>12*12)
            global=Task.Run(()=>mesh.Route(start,goal,tolerance,cancel),cancel);
    }

    internal bool Advance()
    {
        if (finished) return true;
        if(global is { } planning)
        {
            if(!planning.IsCompleted) return false;
            global=null;
            if(planning.IsFaulted) _=planning.Exception;
            if(planning.IsCompletedSuccessfully && planning.Result is {Length:>1} path &&
                Vector3.Distance(path[^1],goal)<=tolerance)
            {
                candidate=path;
                current=Vector3.DistanceSquared(cursor,path[0])<.36f?1:0;
            }
        }
        if(current<candidate.Length)
        {
            // IPC consumers expect a fully checked proposal. Verify one
            // edge at a time on the framework thread, including the join.
            var point=candidate[current++];
            if(terrain.Clear(chain.Count==0?cursor:chain[^1],point,TravelMode.Ground))
            {
                chain.Add(point);
                if(current<candidate.Length) return false;
                Result=chain.ToArray();
                finished=true;
                return true;
            }
            candidate=[];
            chain.Clear();
            return false;
        }
        planner ??= new(cursor, goal, TravelMode.Ground, tolerance, terrain, risk);
        if (!planner.Advance(1)) return false;
        if (chain.Count + planner.Path.Count <= 4096 && planner.Path.Count > 0)
        {
            chain.AddRange(planner.Path);
            if (planner.Reached)
                Result = chain.ToArray();
            else if (Vector3.Distance(chain[^1], goal) + .75f < Vector3.Distance(cursor, goal))
            {
                cursor = chain[^1];
                planner = null;
                return false;
            }
        }
        finished = true;
        return true;
    }

    internal static bool Accept(Vector3 start, IReadOnlyList<Vector3> planned, IReadOnlyList<Vector3> selected, bool pvp)
    {
        if (selected.Count == 0 || selected.Count > planned.Count || selected.Count > (pvp ? 256 : 4096))
            return false;
        var previous = start;
        float length = 0;
        for (int i = 0; i < selected.Count; i++)
        {
            var point = selected[i];
            var edge = point - previous;
            var step = edge.Length();
            length += step;
            if (!float.IsFinite(length) || step > 8.001f || step < .0001f ||
                (pvp && (length > 48 || MathF.Abs(point.Y - start.Y) > 4 ||
                    MathF.Abs(edge.Y) > .7f + .65f * new Vector2(edge.X,edge.Z).Length()))) return false;
            if (point != planned[i])
            {
                if (i != selected.Count - 1) return false;
                var span = planned[i] - previous;
                float t = Vector3.Dot(edge,span) / span.LengthSquared();
                if (!(t is > 0 and <= 1) || Vector3.DistanceSquared(edge,t*span) > .0001f) return false;
            }
            previous = point;
        }
        return !pvp || (length is > .5f and <= 48 && Vector3.Distance(start,previous) <= 44.5f &&
            length <= 1.4f * Vector3.Distance(start,previous) + 2f);
    }
}
