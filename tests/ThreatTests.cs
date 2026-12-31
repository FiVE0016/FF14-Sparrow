using System;
using System.Linq;
using System.Numerics;

namespace Sparrow;

internal static class ThreatTests
{
    internal static void Run(Action<bool, string> check)
    {
        var origin = Vector3.Zero;
        var player = new Vector3(-100, 0, 0);
        var profile = new ThreatProfile(50, Radius: 10, Margin: 0);
        var enemy = new ThreatActor(1, 30, origin, 50);
        var area = new ThreatSite(30, origin);
        ThreatMap Map(ThreatProfile p, ThreatActor npc) => new(p, player, [npc], []);
        float Across(ThreatMap map, float z = 0, float y = 0) =>
            map.Cost(new Vector3(-40, y, z), new Vector3(40, y, z));
        float Direct(ThreatProfile p, ThreatActor npc) => Across(Map(p, npc));

        var live = Map(profile, enemy);
        float center = Across(live);
        check(Across(ThreatMap.Empty) == 0 && live.Cost(origin, origin) == 0, "Disabled and zero-length edges are free");
        check(MathF.Abs(center - 90) < 0.001f && Across(live, 10) == 0 && Across(live, 9.99f) > 0,
            "Exact crossing, tangent and grazing costs with both endpoints outside");
        check(live.Cost(-1800 * Vector3.UnitX, 3 * Vector3.UnitX) > center / 2,
            "A long edge catches hazards far from its midpoint");
        check(Across(live, 4) > Across(live, -4) && Across(live, -4) > 0 &&
            Across(Map(profile, enemy with { Rotation = MathF.PI }), 4) < Across(live, 4),
            "Facing matters and a rear approach retains some risk");
        check(Across(live, y: 4) == 0 && Across(live, y: 2) > 0,
            "Different floors are separated in world Y");
        check(Across(Map(profile with { Margin = 2 }, enemy), 11) > 0 &&
            Across(Map(profile, enemy with { Hitbox = 2 }), 11) > 0,
            "Both safety margin and hitbox enlarge the avoidance region");
        check(live.Cost(new(5, 0, 0), new(11, 0, 0)) < live.Cost(new(5, 0, 0), new(-1, 0, 0)) &&
            float.IsFinite(live.Cost(origin, Vector3.UnitX)), "Starting inside permits a finite, cheaper outward route");

        var random = new Random(873);
        bool additive = true;
        for (int i = 0; i < 200; i++)
        {
            var start = new Vector3(-150, random.NextSingle() * 8 - 4, random.NextSingle() * 20 - 10);
            var end = new Vector3(150, random.NextSingle() * 8 - 4, random.NextSingle() * 20 - 10);
            var split = Vector3.Lerp(start, end, 0.48f + random.NextSingle() * 0.04f);
            float full = live.Cost(start, end);
            additive &= full >= 0 && MathF.Abs(full - live.Cost(end, start)) < 0.002f &&
                MathF.Abs(full - live.Cost(start, split) - live.Cost(split, end)) < 0.002f;
        }
        check(additive, "Oblique edge costs are non-negative, symmetric and independent of subdivision");

        check(Direct(profile, enemy with { Hostile = false }) == 0 &&
            Direct(profile, enemy with { InCombat = true }) < center, "Passive and otherwise engaged NPCs differ");
        check(Direct(profile, enemy with { Level = 40 }) > 0 && Direct(profile, enemy with { Level = 39 }) == 0 &&
            Direct(profile, enemy with { Level = 0 }) > 0 && Direct(profile, enemy with { Level = 54 }) > center,
            "Field level difference boundaries are known only for known levels");
        check(Direct(profile with { Field = false }, enemy with { Level = 1 }) > 0 &&
            Direct(profile, enemy with { Level = 1, Elite = true }) > 0,
            "Special content and elite enemies keep risk");
        var sneak = profile with { Stealth = Concealment.Sneak };
        var hide = profile with { Stealth = Concealment.Hide };
        check(Direct(sneak, enemy with { Level = 54 }) == 0 && Direct(sneak, enemy with { Level = 55 }) > 0 &&
            Direct(hide, enemy with { Level = 59 }) == 0 && Direct(hide, enemy with { Level = 60 }) > 0,
            "Sneak and Hide have distinct level boundaries");
        var dive = profile with { Diving = true };
        var pursuing = enemy with { InCombat = true, TargetsPlayer = true, Level = 1, Hostile = false };
        check(Direct(dive, enemy) == 0 && new ThreatMap(dive, player, [], [area]).StaticCount == 0 &&
            Across(Map(dive, pursuing), y: 6) > 0 && Direct(hide, pursuing) > 0,
            "Diving ignores shore hints and actual pursuit overrides passive protections");

        var exclude = profile with { ExcludedObjectId = 1 };
        var target = new ThreatMap(exclude, player, [enemy], [area]);
        var other = new ThreatMap(exclude, player, [enemy, enemy with { Id = 2 }], [area]);
        check(Across(target) == 0 && Across(other) == center && other.LiveCount == 1,
            "Only the specified object is excluded, even when others share its base ID");
        var remote = new ThreatMap(profile, player, [], [area, area with { Position = Vector3.UnitX * 3 }]);
        check(remote.StaticCount == 1 && Across(remote) > 0 && Across(remote) < center &&
            new ThreatMap(profile, origin, [], [area]).StaticCount == 0 &&
            new ThreatMap(profile, player, [enemy], [area]).StaticCount == 0,
            "Remote candidates are low-confidence, clustered and superseded by local observation");
        var markers = new ThreatMap(profile, player, [enemy], [new(11, new Vector3(100, 0, 0))]).Markers().ToArray();
        check(markers.Length == 2 && markers[0] == (origin, 10f, true) && !markers[1].Live,
            "Overlay gets active threats followed by remote candidates");
        var moved = Map(profile, enemy with { Position = Vector3.UnitZ * 20 });
        check(live.SameAs(Map(profile, enemy)) && !live.SameAs(moved) && Across(moved) == 0 && Across(live) == center,
            "Changed positions invalidate a snapshot without mutating a running search");
        check(Direct(profile, enemy with { Position = new(float.NaN, 0, 0) }) == 0 &&
            float.IsFinite(Direct(profile with { Radius = float.NaN }, enemy with { Rotation = float.NaN, Hitbox = float.NaN })),
            "Invalid readings cannot poison route costs");
    }
}
