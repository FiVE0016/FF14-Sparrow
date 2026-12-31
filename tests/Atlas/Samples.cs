using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using static Lumina.Data.Parsing.Layer.LayerCommon;

namespace Sparrow;

internal readonly record struct Walk(string Kind, int Division, uint From, uint To, Vector3 Start, Vector3 End,
    uint Airship = 0);
internal sealed partial record Area
{
    public static readonly uint[] Cities = [129, 130, 132, 418, 628];
    public static readonly uint[] Fields = [134, 135, 140, 148, 155, 612];

    // Remove self-pairs and the 30 opposite plots already tested by Streets.
    // Permute only within this zone and division, including on --zone reruns.
    public IEnumerable<Walk> RandomWalks(int count)
    {
        if (count == 0) yield break;
        foreach (int division in new[] { 1, 2 })
        {
            var plots = Plots.Where(p => p.Division == division).ToArray();
            var pairs = (from a in plots from b in plots
                where a.Id != b.Id && Math.Abs(a.Id - b.Id) != 15 select (a, b)).ToArray();
            Require(pairs.Length == 840 && count is >= 1 and <= 840, "Invalid random sample count");
            var rng = new Random(0x41C5EED ^ ((int)Id << 4) ^ division);
            for (int i = 0; i < count; i++)
            {
                int j = rng.Next(i, pairs.Length);
                (pairs[i], pairs[j]) = (pairs[j], pairs[i]);
                var (a, b) = pairs[i];
                bool doorA = (i & 1) == 0, doorB = (i & 2) == 0;
                var kind = $"random-{(doorA ? "door" : "street")}-{(doorB ? "door" : "street")}";
                yield return new(kind, division, (uint)a.Id, (uint)b.Id,
                    doorA ? a.Door : a.Street, doorB ? b.Door : b.Street);
            }
        }
    }

    public IEnumerable<Walk> Streets(bool sample)
    {
        foreach (var p in Plots)
        {
            if (sample && (p.Id - 1) % 30 != 0) continue;
            var shard = Nearest(p);
            int paired = (p.Id - 1) % 30;
            var other = Plots[30 * (p.Division - 1) + (paired + 15) % 30];
            yield return new("arrival-street", p.Division, shard.Id, (uint)p.Id, shard.Arrival, p.Street);
            yield return new("street-door", p.Division, (uint)p.Id, (uint)p.Id, p.Street, p.Door);
            yield return new("street-street", p.Division, (uint)p.Id, (uint)other.Id, p.Street, other.Street);
        }
        if (sample) yield break;
        foreach (var n in Shards)
        {
            var plot = Plots.Where(p => p.Division == n.Division)
                .MaxBy(p => Vector3.DistanceSquared(p.Street, n.Arrival));
            yield return new("shard-long", n.Division, n.Id, (uint)plot.Id, n.Arrival, plot.Street);
        }
    }

    // Use the native PC spawn on this side of a gate, never its trigger volume.
    // Only include gates with a reciprocal, live planmap link on the other side.
    public static (string Bg, Walk[] Samples) Ordinary(GameData game, uint zone)
    {
        var areas = game.Excel.GetSheet<TerritoryType>();
        var current = areas.GetRow(zone);
        var bg = current.Bg.ToString();
        Require(current.IsInUse && !current.IsPvpZone && current.Map.RowId > 0 &&
            current.TerritoryIntendedUse.RowId == (Cities.Contains(zone) ? 0 : 1), $"Invalid territory {zone}");
        var file = Layout(game, bg);
        static bool Spawn(InstanceObject item) => item.AssetType == LayerEntryType.PopRange &&
            item.Object is PopRangeInstanceObject { PopType: PopType.PC };
        static IEnumerable<ExitRangeInstanceObject> Gates(LgbFile f) =>
            f.Layers.Where(l => l.Name.StartsWith("LVD_zone", StringComparison.OrdinalIgnoreCase))
                .SelectMany(l => l.InstanceObjects).Where(o => o.AssetType == LayerEntryType.ExitRange)
                .Select(o => o.Object).OfType<ExitRangeInstanceObject>()
                .Where(g => g is { ParentData.Enabled: 1, ExitType: ExitType.ZoneLine, TerritoryType: > 0,
                    DestInstanceId: > 0, ReturnInstanceId: > 0 });

        var starts = file.Layers.Where(l => l.Name.StartsWith("LVD_aetheryte", StringComparison.OrdinalIgnoreCase))
            .SelectMany(l => l.InstanceObjects).Where(Spawn).OrderBy(o => o.InstanceId).ToArray();
        Require(starts.Length > 0, $"No aetheryte spawn in {zone}");
        var spawns = file.Layers.SelectMany(l => l.InstanceObjects).Where(Spawn).ToDictionary(o => o.InstanceId);
        Dictionary<uint, ExitRangeInstanceObject[]> links = [];
        List<Walk> walks = [];
        foreach (var gate in Gates(file))
        {
            if (!spawns.TryGetValue(gate.ReturnInstanceId, out var spawn) ||
                areas.GetRowOrDefault(gate.TerritoryType) is not { TerritoryIntendedUse.RowId: <= 1,
                    IsInUse: true, IsPvpZone: false } adjacent) continue;
            if (!links.TryGetValue(adjacent.RowId, out var exits))
                links[adjacent.RowId] = exits = Gates(Layout(game, adjacent.Bg.ToString())).ToArray();
            if (!exits.Any(g => g.TerritoryType == zone && g.DestInstanceId == gate.ReturnInstanceId &&
                g.ReturnInstanceId == gate.DestInstanceId)) continue;
            Add("zone", spawn);
        }
        if (Cities.Contains(zone))
        {
            var stations = game.Excel.GetSheet<Aetheryte>().Where(r => r.Territory.RowId == zone &&
                r.AethernetGroup != 0 && r.Level.Count > 0 && r.Level[0].RowId != 0).ToArray();
            var hub = stations.Single(r => !r.Invisible && r.IsAetheryte &&
                starts.Any(s => s.InstanceId == r.Level[0].RowId));
            foreach (var portal in file.Layers.Where(l => l.Name.StartsWith("LVD_townportal", StringComparison.OrdinalIgnoreCase))
                .SelectMany(l => l.InstanceObjects).Where(Spawn))
            {
                var airship = stations.SingleOrDefault(r => !r.IsAetheryte && r.Invisible &&
                    r.AethernetGroup == hub.AethernetGroup && r.Level[0].RowId == portal.InstanceId &&
                    r.AethernetName.Value.Name.ToString().EndsWith("飞艇坪", StringComparison.Ordinal));
                Add("portal", portal, airship.RowId);
            }
        }
        Require(walks.Count > 0, $"No public routes in {zone}");
        return (bg, walks.ToArray());

        void Add(string kind, InstanceObject end, uint airship = 0)
        {
            var to = Position(end);
            var first = starts.MinBy(o => Vector3.DistanceSquared(Position(o), to));
            var from = Position(first);
            if (Vector3.Distance(from, to) < 10) return;
            walks.Add(new((Cities.Contains(zone) ? "city-" : "field-") + kind, 0,
                first.InstanceId, end.InstanceId, from, to, airship));
        }
    }
}
