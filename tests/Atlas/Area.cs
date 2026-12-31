using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using Entry = Lumina.Data.Parsing.Layer.LayerCommon.InstanceObject;

namespace Sparrow;

internal readonly record struct Plot(int Id, int Division, Vector3 Street, Vector3 Door, Vector3 Sign);
internal readonly record struct Shard(uint Id, int Division, Vector3 Arrival, Vector3 Interaction);
internal sealed partial record Area(uint Id, string Bg, Plot[] Plots, Shard[] Shards)
{
    public static readonly uint[] Residential = [340, 339, 341, 641, 979];

    private static void Require(bool pass, string description)
    {
        if (!pass) throw new InvalidDataException(description);
    }

    private static Vector3 Position(Entry entry)
    {
        var v = entry.Transform.Translation;
        Vector3 result = new(v.X, v.Y, v.Z);
        Require(entry.InstanceId != 0 && result.LengthSquared() is > 0 and < 4096 * 4096,
            $"Invalid point {entry.InstanceId}");
        return result;
    }

    private static LgbFile Layout(GameData game, string bg)
    {
        var path = "bg/" + bg[..(bg.LastIndexOf('/') + 1)] + "planmap.lgb";
        return game.GetFile<LgbFile>(path) ?? throw new InvalidDataException(path);
    }

    public static Area Housing(GameData game, uint zone)
    {
        var area = game.Excel.GetSheet<TerritoryType>().GetRow(zone);
        Require(area.TerritoryIntendedUse.RowId == 13 && !area.IsPvpZone, $"Not housing {zone}");
        var bg = area.Bg.ToString();
        var layout = Layout(game, bg);
        var entries = layout.Layers.SelectMany(l => l.InstanceObjects)
            .Where(o => o.AssetType is LayerEntryType.PopRange or LayerEntryType.EventObject or LayerEntryType.MapRange)
            .ToDictionary(o => o.InstanceId);
        HashSet<uint> used = [];
        Vector3 Get(uint id, LayerEntryType kind)
        {
            var obj = entries[id];
            Require(id != 0 && used.Add(id) && obj.AssetType == kind, $"{zone} {kind} {id}");
            return Position(obj);
        }

        // Match layer IDs, then independently check marker rows and subdivision.
        var land = game.Excel.GetSheet<HousingLandSet>().Single(s =>
            s.LandSet.Count == 60 && entries.ContainsKey(s.LandSet[0].MapRange));
        var markers = game.Excel.GetSubrowSheet<HousingMapMarkerInfo>().GetRow(zone);
        var plots = new Plot[60];
        foreach (var half in new[] { 1, 2 })
        {
            var name = (zone == 341 ? "LVD_escape_0" : "LVD_stackpop_0") + half;
            var streets = layout.Layers.Single(l => l.Name == name).InstanceObjects;
            Require(streets.Length == 30, $"{zone} {name}");
            for (int i = 0; i < streets.Length; i++)
            {
                int index = (half - 1) * 30 + i;
                var marker = markers[(ushort)index];
                var parcel = land.LandSet[index];
                var center = Get(parcel.MapRange, LayerEntryType.MapRange);
                var street = Get(streets[i].InstanceId, LayerEntryType.PopRange);
                var door = Get(parcel.RoomExit, LayerEntryType.PopRange);
                var sign = Get(parcel.PlacardId, LayerEntryType.EventObject);
                Require(marker.SubrowId == index && marker.Map.Value.TerritoryType.RowId == zone &&
                    (marker.Map.RowId == area.Map.RowId) == (half == 1) &&
                    entries[parcel.PlacardId].Object is LayerCommon.EventInstanceObject { ParentData.BaseId: 2002736 } &&
                    Vector2.Distance(new(marker.X, marker.Z), new(center.X, center.Z)) < .1f &&
                    Vector2.Distance(new(center.X, center.Z), new(door.X, door.Z)) <= 32 &&
                    Vector3.Distance(street, sign) is >= 2 and <= 8 &&
                    Vector3.Distance(street, door) is >= 6 and <= 25 && Math.Abs(street.Y - door.Y) <= 3,
                    $"Mismatched plot {zone} #{index + 1}");
                plots[index] = new(index + 1, half, street, door, sign);
            }
        }
        foreach (var p in plots)
        foreach (var q in plots.Where(o => o.Division == p.Division && o.Id != p.Id))
            Require(Math.Min(Vector3.Distance(p.Street, q.Sign), Vector3.Distance(q.Street, p.Sign)) >=
                Vector3.Distance(p.Street, p.Sign) + 1, $"Ambiguous street {zone} #{p.Id}");

        // The EventObject is the interactable crystal. The Level reference is
        // the arrival PopRange, which is the correct origin for walking tests.
        var events = game.Excel.GetSheet<EObj>();
        var crystals = entries.Values.Where(o => o.AssetType == LayerEntryType.EventObject &&
            o.Object is LayerCommon.EventInstanceObject).ToLookup(o =>
            events.GetRowOrDefault(((LayerCommon.EventInstanceObject)o.Object).ParentData.BaseId)?.Data.RowId ?? 0);
        List<Shard> shards = [];
        foreach (var row in game.Excel.GetSheet<HousingAethernet>().Where(r => r.TerritoryType.RowId == zone))
        {
            int half = row.PlaceName.Value.Name.ToString().Trim().StartsWith("[扩建区]", StringComparison.Ordinal) ? 2 : 1;
            var arrival = Get(row.Level.RowId, LayerEntryType.PopRange);
            var point = Get(crystals[row.RowId].Single().InstanceId, LayerEntryType.EventObject);
            Require(row.RowId != 0 && Vector3.Distance(arrival, point) <= 6 &&
                plots.MinBy(p => Vector3.DistanceSquared(arrival, p.Street)).Division == half,
                $"Mismatched shard {zone} #{row.RowId}");
            shards.Add(new(row.RowId, half, arrival, point));
        }
        Require(shards.Count == (zone == 979 ? 18 : 16) && shards.Count(n => n.Division == 1) * 2 == shards.Count &&
            shards.DistinctBy(n => n.Arrival).Count() == shards.Count, $"Shard count {zone}");
        return new(zone, bg, plots, shards.ToArray());
    }

    public Shard Nearest(Plot p) => Shards.Where(s => s.Division == p.Division)
        .OrderBy(s => Vector3.DistanceSquared(s.Arrival, p.Street)).ThenBy(s => s.Id).First();
}
