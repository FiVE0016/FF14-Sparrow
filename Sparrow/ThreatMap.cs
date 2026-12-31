using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sparrow;

internal enum Concealment { None, Sneak, Hide, Other }

internal readonly record struct ThreatProfile(
    int Level, bool Field = true, bool Diving = false, Concealment Stealth = Concealment.None,
    float Radius = 15, float Margin = 3, ulong ExcludedObjectId = 0);

internal readonly record struct ThreatActor(
    ulong Id, uint BaseId, Vector3 Position, int Level, float Rotation = 0, float Hitbox = 0,
    bool Hostile = true, bool InCombat = false, bool TargetsPlayer = false, bool Elite = false);

internal readonly record struct ThreatSite(uint BaseId, Vector3 Position);

/// <summary>Immutable estimates in world coordinates. No game memory is read during search.</summary>
internal sealed class ThreatMap : IRisk
{
    internal static ThreatMap Empty { get; } = new();
    internal int LiveCount { get; }
    internal int StaticCount => zones.Length - LiveCount;
    internal int Revision { get; }
    internal string Summary { get; } = "未启用避怪";

    private readonly Zone[] zones = [];

    private ThreatMap() { }

    internal ThreatMap(ThreatProfile profile, Vector3 player, IReadOnlyList<ThreatActor> actors,
        IReadOnlyList<ThreatSite> sites, int revision = 1, string note = "")
    {
        Revision = revision;
        float radius = float.IsFinite(profile.Radius) ? Math.Clamp(profile.Radius, 1f, 80f) : 15;
        float margin = float.IsFinite(profile.Margin) ? Math.Clamp(profile.Margin, 0f, 30f) : 3;
        var result = new List<Zone>(actors.Count + sites.Count);
        foreach (var actor in actors)
        {
            if (!Finite(actor.Position) || (profile.ExcludedObjectId != 0 && actor.Id == profile.ExcludedObjectId))
                continue;
            bool pursuing = actor.InCombat && actor.TargetsPlayer;
            if (!pursuing && (!actor.Hostile || (profile.Diving && profile.Field)))
                continue;

            // Amounts below are route preferences, not measured detection radii.
            float weight = pursuing ? 8 : actor.InCombat ? 1.5f : 6;
            if (!pursuing && profile.Field && profile.Level > 0 && actor.Level > 0)
            {
                int difference = actor.Level - profile.Level;
                bool protectedLevel = difference <= -11 ||
                    (profile.Stealth == Concealment.Sneak && difference <= 4) ||
                    (profile.Stealth == Concealment.Hide && difference <= 9);
                if (protectedLevel)
                {
                    if (!actor.Elite && !actor.InCombat)
                        continue;
                    weight *= 0.25f;
                }
                else if (profile.Stealth == Concealment.Other)
                    weight *= 0.75f;
                else if (difference > 0)
                    weight *= 1 + Math.Min(difference, 10) * 0.03f;
            }

            // Retain rear risk for turning, proximity and non-visual detection.
            var facing = Vector3.Zero;
            if (!pursuing && float.IsFinite(actor.Rotation))
                facing = new Vector3(MathF.Sin(actor.Rotation), 0, MathF.Cos(actor.Rotation)) * 0.8f;
            var hitbox = float.IsFinite(actor.Hitbox) ? Math.Clamp(actor.Hitbox, 0f, 30f) : 0;
            result.Add(MakeZone(actor.Position, hitbox, facing, weight));
        }
        LiveCount = result.Count;

        // Level has conditional placements too. Prefer observation near the player,
        // suppress duplicates of known actors (even an excluded one), and coalesce clusters.
        if (profile.Field && !profile.Diving && Finite(player))
        {
            foreach (var site in sites)
            {
                if (!Finite(site.Position) || Vector3.DistanceSquared(player, site.Position) < 45 * 45)
                    continue;
                if (HasObservation(site, actors) || HasNearbySite(site.Position, result, LiveCount))
                    continue;
                result.Add(MakeZone(site.Position, 0, Vector3.Zero, 0.28f));
            }
        }

        zones = result.ToArray();
        var state = profile.Stealth switch
        {
            Concealment.Sneak => " · 隐行",
            Concealment.Hide => " · 隐遁",
            Concealment.Other => " · 潜行",
            _ => "",
        };
        Summary = $"实时威胁 {LiveCount} · 远处推测 {StaticCount}{state}{(profile.Diving ? " · 水下" : "")}{note}";

        Zone MakeZone(Vector3 center, float hitbox, Vector3 facing, float weight)
        {
            var reach = radius + margin + hitbox;
            var height = (profile.Diving ? radius : radius * 0.35f) + margin + hitbox;
            return new Zone(center, new Vector3(reach, height, reach), facing, weight);
        }
    }

    private static bool HasObservation(ThreatSite site, IReadOnlyList<ThreatActor> actors)
    {
        for (int i = 0; i < actors.Count; i++)
            if (site.BaseId == actors[i].BaseId && Vector3.DistanceSquared(site.Position, actors[i].Position) <= 24 * 24)
                return true;
        return false;
    }

    private static bool HasNearbySite(Vector3 position, List<Zone> zones, int first)
    {
        for (int i = first; i < zones.Count; i++)
            if (Vector3.DistanceSquared(position, zones[i].Center) < 10 * 10)
                return true;
        return false;
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal bool SameAs(ThreatMap other) => Summary == other.Summary && zones.AsSpan().SequenceEqual(other.zones);

    internal IEnumerable<(Vector3 Center, float Radius, bool Live)> Markers()
    {
        for (int i = 0; i < zones.Length; i++)
            yield return (zones[i].Center, zones[i].Extent.X, i < LiveCount);
    }

    public float Cost(Vector3 from, Vector3 to)
    {
        if (zones.Length == 0)
            return 0;
        Vector3 delta = to - from;
        float length = delta.Length();
        if (!(length > 0) || !float.IsFinite(length))
            return 0;

        var low = Vector3.Min(from, to);
        var high = Vector3.Max(from, to);
        float cost = 0;
        foreach (ref readonly Zone z in zones.AsSpan())
        {
            if (Vector3.GreaterThanAny(low - z.Center, z.Extent) || Vector3.GreaterThanAny(z.Center - high, z.Extent))
                continue;

            // Clip to the ellipsoid in normalized space so a long edge cannot jump a hazard.
            var start = (from - z.Center) / z.Extent;
            var ray = delta / z.Extent;
            float span = ray.Length();
            if (!(span > 0))
                continue;
            var unit = ray / span;
            float origin = -Vector3.Dot(start, unit);
            var nearest = start + unit * origin;
            float chordSquared = 1 - nearest.LengthSquared();
            if (chordSquared <= 0)
                continue;
            float half = MathF.Sqrt(chordSquared);
            float a = MathF.Max(-half, -origin);
            float b = MathF.Min(half, span - origin);
            if (b <= a)
                continue;

            // Two-point Gauss integration is exact for this cubic density. Cost stays
            // additive when smoothing a path or leaving a zone that contains the start.
            float middle = (a + b) * 0.5f;
            float offset = (b - a) * 0.288675135f; // 1 / sqrt(12)
            var p = nearest + unit * middle;
            var d = unit * offset;
            float exposure = (Density(p - d, z.Facing) + Density(p + d, z.Facing)) * 0.5f;
            cost += exposure * z.Weight * (b - a) * (length / span);
        }
        return cost;

        // Maintain a floor inside the boundary so shortcuts tend to preserve the margin.
        static float Density(Vector3 point, Vector3 facing)
            => (0.25f + 0.75f * MathF.Max(0, 1 - point.LengthSquared())) * (1 + Vector3.Dot(point, facing));
    }

    private readonly record struct Zone(Vector3 Center, Vector3 Extent, Vector3 Facing, float Weight);
}
