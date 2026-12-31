using System.Numerics;

namespace Sparrow;

internal readonly record struct Gate(uint From, uint To, uint Id, uint Arrival, uint Return, Vector3 Approach, Vector3 Point)
{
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
