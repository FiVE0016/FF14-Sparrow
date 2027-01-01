using System.Numerics;

namespace Sparrow;

internal readonly record struct Gate(uint From, uint To, uint Id, uint Arrival, uint Return, Vector3 Approach, Vector3 Point)
{
    internal const float Radius = 1.3f;
    internal bool Reached(Vector3 here) => Vector3.DistanceSquared(here,Point) <= Radius*Radius;
    internal bool Pairs(Gate other) => From == other.To && To == other.From &&
        Arrival == other.Return && Return == other.Arrival;
}

// Resolve ordinary zone lines only. Map icons and quest NPCs don't prove that
// an exit is usable on foot. Both sides must name each other's spawn.
internal sealed class Passages
{
    private readonly Dictionary<uint,Gate[]> areas = [];
    private readonly Dictionary<(uint Area,uint Id),long> skip = [];
    private readonly Dictionary<uint, Dictionary<uint,int>> cache = [];
    private long earliestExpiry = long.MaxValue;
    internal void Add(uint area, Gate[] lines)
    {
        areas[area] = lines;
        cache.Clear();
    }

    internal void Reject(Gate line, long now)
    {
        skip[(line.From,line.Id)] = now + 120000;
        earliestExpiry = Math.Min(earliestExpiry, now + 120000);
        cache.Clear();
    }

    private bool Available(Gate g, long now) => skip.GetValueOrDefault((g.From,g.Id)) <= now;
    private Dictionary<uint,int> Distances(uint goal,long now)
    {
        if (now >= earliestExpiry)
        {
            foreach (var key in skip.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                skip.Remove(key);
            earliestExpiry = skip.Values.DefaultIfEmpty(long.MaxValue).Min();
            cache.Clear();
        }
        if (cache.TryGetValue(goal,out var cached)) return cached;
        var result = new Dictionary<uint,int>();
        if (!areas.ContainsKey(goal)) return result;
        var queue = new Queue<uint>();
        queue.Enqueue(goal);
        result.Add(goal,0);
        while (queue.TryDequeue(out var to))
        {
            if (result[to] >= 16) continue;
            foreach (var back in areas[to])
            {
                if (result.ContainsKey(back.To) || !areas.TryGetValue(back.To,out var exits) ||
                    !exits.Any(g => g.Pairs(back) && Available(g,now))) continue;
                result.Add(back.To,result[to]+1);
                queue.Enqueue(back.To);
            }
        }
        cache[goal] = result;
        return result;
    }

    internal int Hops(uint from,uint goal,long now) =>
        from == goal && from > 0 ? 0 : Distances(goal,now).GetValueOrDefault(from,-1);

    internal Gate? Next(uint from,Vector3 here,uint goal,long now,AtlasMesh? mesh=null)
    {
        if (!areas.TryGetValue(from,out var exits) || !float.IsFinite(here.LengthSquared())) return null;
        var distance = Distances(goal,now);
        if (!distance.TryGetValue(from,out int left) || left == 0) return null;
        Gate? best = null;
        float cost = float.MaxValue;
        foreach (var gate in exits)
        {
            if (!Available(gate,now) || distance.GetValueOrDefault(gate.To,-1) != left-1 ||
                !areas[gate.To].Any(gate.Pairs)) continue;
            var score = Vector3.Distance(here,gate.Approach) + Vector3.Distance(gate.Approach,gate.Point);
            // Prefer a connected approach among equal-hop exits. Unknown
            // geometry remains eligible for normal live navigation.
            if(mesh!=null && !mesh.Connected(here,gate.Approach)) score+=10000;
            if (score < cost) { best = gate; cost = score; }
        }
        return best;
    }

    // A rejected approach belongs to this visit only. Only reaching the
    // crossing, then waiting unsuccessfully for a zone change, bars a gate.
    internal sealed class Attempts
    {
        private readonly Dictionary<uint,Vector3?> alternatives = [];
        internal bool Tried(Gate gate) => alternatives.ContainsKey(gate.Id);
        internal void Exclude(Gate gate) => alternatives[gate.Id] = null;
        internal Gate? Candidate(Gate gate) => !alternatives.TryGetValue(gate.Id,out var point) ? gate :
            point.HasValue ? gate with { Approach = point.Value } : null;

        internal bool Failed(Gate gate, Vector3 here, Terrain terrain, AtlasMesh? mesh)
        {
            // Stay on the entrance side. A different approach is still a
            // normal ground destination; the live planner must prove the path.
            if (!Tried(gate))
            {
                var delta = (gate.Point - gate.Approach) with { Y = 0 };
                if (delta.LengthSquared() < .25f) delta = (gate.Point - here) with { Y = 0 };
                if (delta.LengthSquared() >= .25f)
                {
                    // A return spawn can be far behind a player already at
                    // the threshold. Keep that retry local to the crossing.
                    var origin = delta.LengthSquared() > 6*6 && Vector3.DistanceSquared(here,gate.Point) < 5*5
                        ? gate.Point - Vector3.Normalize(delta)*1.5f : gate.Approach;
                    var side = Vector3.Normalize(new(-delta.Z,0,delta.X)) * 2.5f;
                    if (Vector3.Dot(side,here - origin) < 0) side = -side;
                    for (int i = 0; i < 2; i++)
                    {
                        var aim = origin + (i == 0 ? side : -side);
                        var ground = terrain.Nearest(aim,0,.9f) ?? mesh?.Project(aim,.9f);
                        if (ground is not { } p || Vector3.DistanceSquared(here,p) < 2.25f ||
                            mesh != null && mesh.Project(here) != null && mesh.Project(p) != null && !mesh.Connected(here,p))
                            continue;
                        alternatives[gate.Id] = p;
                        return true;
                    }
                }
            }
            Exclude(gate);
            return false;
        }
    }

    internal enum Recovery { Side, Skip, Closed }
    internal Recovery Recover(Attempts attempts, Gate gate, Vector3 here, bool waited,
        long now, Terrain terrain, AtlasMesh? mesh)
    {
        if (waited && gate.Reached(here))
        {
            attempts.Exclude(gate);
            Reject(gate,now);
            return Recovery.Closed;
        }
        return attempts.Failed(gate,here,terrain,mesh) ? Recovery.Side : Recovery.Skip;
    }

    internal readonly record struct Option(Gate Gate, float Meters, float Local, bool Connected);
    private sealed record Tail(uint Zone, Vector3 Start, int Hops, Tail? Next)
    {
        internal bool Visits(uint area)
        {
            for (Tail? tail=this;tail!=null;tail=tail.Next)
                if (tail.Zone == area) return true;
            return false;
        }
    }

    // Backwards search from the actual destination. A paired reverse gate's
    // approach is the arrival spawn on that side. Keep distinct landings in
    // the same territory; a nearby exit can leave a much longer walk later.
    internal Option[] Rank(uint from, Vector3 here, uint goal, Vector3 target, bool pin, long now,
        IReadOnlySet<uint> seen, Attempts attempts, AtlasMesh? mesh)
    {
        if (from == goal || seen.Contains(goal) || !float.IsFinite(here.LengthSquared()+target.LengthSquared()) ||
            !Distances(goal,now).ContainsKey(from)) return [];
        const float load = 8 * 6; // Eight seconds expressed in normal running metres.
        var best = new Dictionary<uint,Option>();
        var costs = new Dictionary<(uint Zone,uint Id,int Hops),float>();
        var queue = new PriorityQueue<Tail,float>();
        queue.Enqueue(new(goal,target,0,null),0);
        int remaining = 16 - seen.Count + (seen.Contains(from) ? 1 : 0);
        for (int n=0;n<2048 && queue.TryDequeue(out var tail,out float spent);n++)
        {
            if (tail.Hops >= remaining || !areas.TryGetValue(tail.Zone,out var entrances)) continue;
            foreach (var back in entrances)
            {
                if (back.To != from && (seen.Contains(back.To) || tail.Visits(back.To)) ||
                    !areas.TryGetValue(back.To,out var prior)) continue;
                var end = pin && tail.Hops == 0 ? target with { Y = back.Approach.Y } : tail.Start;
                float after = spent + Vector3.Distance(back.Approach,end) + load;
                foreach (var gate in prior)
                {
                    if (!gate.Pairs(back) || !Available(gate,now)) continue;
                    if (gate.From == from)
                    {
                        if (attempts.Candidate(gate) is not { } candidate) continue;
                        float local = Vector3.Distance(here,candidate.Approach);
                        float total = local + Vector3.Distance(candidate.Approach,gate.Point) + after;
                        if (best.TryGetValue(gate.Id,out var old) && old.Meters <= total) continue;
                        best[gate.Id] = new(candidate,total,local,true);
                        continue;
                    }
                    float distance = after + Vector3.Distance(gate.Approach,gate.Point);
                    var key = (gate.From,gate.Id,tail.Hops);
                    if (costs.TryGetValue(key,out var known) && known <= distance) continue;
                    costs[key] = distance;
                    queue.Enqueue(new(gate.From,gate.Approach,tail.Hops+1,tail),distance);
                }
            }
        }
        return best.Values.Select(o => o with { Connected = mesh?.Connected(here,o.Gate.Approach) ?? true })
            .OrderByDescending(o=>o.Connected).ThenBy(o=>o.Meters).ThenBy(o=>o.Gate.Id).ToArray();
    }

    // Price a short list on the immutable mesh, off the framework thread.
    // Unknown static geometry never vetoes a gate; actual motion still uses
    // RouteSession and live collision checks.
    internal static Gate Reprice(Option[] options, AtlasMesh mesh, Vector3 here, IRisk risk,
        bool safe, CancellationToken cancel)
    {
        var choice = options[0].Gate;
        float bestRisk = float.PositiveInfinity, bestLength = float.PositiveInfinity;
        Func<Vector3,Vector3,float>? penalty = risk == ThreatMap.Empty ? null : risk.Cost;
        for (int i=0;i<Math.Min(3,options.Length);i++)
        {
            var o = options[i];
            if (!o.Connected) continue;
            if (!safe && o.Meters >= bestLength) break;
            Vector3[] path;
            try { path = mesh.Route(here,o.Gate.Approach,2.7f,cancel,penalty); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            if (path.Length == 0) continue;
            float distance = o.Meters - o.Local, exposure = 0;
            var last = here;
            foreach (var point in path)
            {
                distance += Vector3.Distance(last,point);
                exposure += risk.Cost(last,point);
                last = point;
            }
            distance += Vector3.Distance(last,o.Gate.Approach);
            exposure += risk.Cost(last,o.Gate.Approach) + risk.Cost(o.Gate.Approach,o.Gate.Point);
            bool better = safe && exposure != bestRisk ? exposure < bestRisk : distance < bestLength;
            if (!better) continue;
            bestRisk = exposure;
            bestLength = distance;
            choice = o.Gate;
        }
        return choice;
    }

    internal static Gate[] Decode(uint area, byte[]? file,int spawnKind,int exitKind)
    {
        if (area == 0 || file == null || file.Length is < 40 or > 8388608 ||
            !file.AsSpan(0,4).SequenceEqual("LGB1"u8) || !file.AsSpan(12,4).SequenceEqual("LGP1"u8)) return [];
        int Int(int at) => BitConverter.ToInt32(file,at);
        float Float(int at) => BitConverter.ToSingle(file,at);
        bool Span(int at,int length) => at >= 0 && length >= 0 && at <= file.Length - length;
        if (Int(4) != file.Length || Int(8) != 1 || Int(28) != 16 || Int(32) is not (>0 and <=4096) ||
            !Span(36,4*Int(32))) return [];

        Dictionary<uint,Vector3> spawns = [];
        List<(int Offset,Vector3 Center)> links = [];
        int budget = 65536;
        for (int i=0; i<Int(32); i++)
        {
            int offset = Int(36+i*4);
            if (offset < 0 || !Span(36+offset,32)) return [];
            int layer = 36+offset;
            int count = Int(layer+12), delta = Int(layer+8);
            if (count < 0 || count > budget || delta < 0 || !Span(layer+delta,count*4)) return [];
            budget -= count;
            if (Int(layer+24) != 0 || file[layer+28] != 0 || file[layer+29] != 0) continue;
            var table = layer+delta;
            for (int j=0; j<count; j++)
            {
                int relative = Int(table+j*4), obj = table+relative;
                if (relative < 0 || !Span(obj,48)) return [];
                var type = Int(obj);
                if ((type != spawnKind && type != exitKind) || Int(obj+4)==0) continue;
                var loc = new Vector3(Float(obj+12), Float(obj+16), Float(obj+20));
                if (!(loc.LengthSquared() < 10000f*10000)) continue;
                if (type == spawnKind) spawns[(uint)Int(obj+4)] = loc;
                else if (Span(obj,88) && file[obj+54] == 1 && Int(obj+60) == 1) links.Add((obj,loc));
            }
        }
        List<Gate> result = [];
        foreach (var (at,center) in links)
        {
            uint to = BitConverter.ToUInt16(file,at+66), arrival = (uint)Int(at+72), back = (uint)Int(at+76);
            if (to == area || to == 0 || back == 0 || arrival == 0 || !spawns.TryGetValue(back,out var spawn) ||
                !float.IsFinite(Float(at+40)) || MathF.Abs(center.Y-spawn.Y) > MathF.Abs(Float(at+40))+8 ||
                Vector3.DistanceSquared(spawn,center) > 40000f) continue;
            result.Add(new(area,to,(uint)Int(at+4),arrival,back,spawn,center with { Y = spawn.Y }));
        }
        return result.ToArray();
    }
}
