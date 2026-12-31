using System.Numerics;

namespace Sparrow;

// A short, straight, on-foot jump in the current collision scene. The height
// envelope is deliberately conservative. It is not a movement instruction.
internal static class JumpGeometry
{
    internal const float Reach = 3.6f;
    private const int Steps = 10;
    private const float Step = Reach / Steps, HalfWidth = .30f, Height = 1.75f;
    private static readonly Vector3 Up = Vector3.UnitY;

    // Swimming feet are below the waterline. Test the exposed body along
    // the arc, and require dry support only on the landing and run-out.
    internal static bool TryShore(IProbe scene,Vector3 from,Vector3 toward,out Vector3 landing,ShoreAudit? audit=null)
    {
        landing=default;
        var offset=(toward-from) with {Y=0};
        float length=offset.Length();
        if(!float.IsFinite(length) || length<.01f) return false;
        var forward=offset/length;
        var side=Vector3.Cross(forward,Up)*HalfWidth;
        var ground=new Terrain(scene);
        if(!ground.WaterAt(from)) {audit?.Reject("起跳点不在泳层",from);return false;}
        bool Clear(Vector3 p,Vector3 axis,float distance) =>
            scene.Cast(p,axis,distance,out var hit) && hit==null;
        bool dry=false;
        for(float reach=1.35f;reach<3.1f;reach+=.42f)
        {
            var probe=from+forward*reach;
            if(!scene.Support(probe+Up*2.8f,2.63f,out var at,out bool wet) || wet || at is not {} pad) continue;
            dry=true;
            if(pad.Y-from.Y is <.44f or >1.58f)
            {audit?.Reject("跳跃落点高差不符",pad);continue;}
            if(!ground.BankPad(pad,forward,out var end,audit)) continue;
            if(end.Y-from.Y is <.44f or >1.60f)
            {audit?.Reject("跳跃缓冲区高差不符",end);continue;}
            for(int lane=-1;lane<=1;lane++)
            {
                var start=from+Up*.60f+side*lane;
                var previous=start;
                for(int i=1;i<=8;i++)
                {
                    float t=i/8f;
                    var foot=Vector3.Lerp(start,end+side*lane,t)+Up*(3.4f*t*(1-t));
                    var delta=foot-previous;
                    float d=delta.Length();
                    var axis=delta/d;
                    if(!Clear(previous+Up*.10f,axis,d) || !Clear(previous+Up*.83f,axis,d) ||
                       !Clear(previous+Up*Height,axis,d) || !Clear(foot+Up*.1f,Up,Height))
                    { audit?.Reject("跳跃弧线被挡",foot);return false; }
                    previous=foot;
                }
            }
            landing=end;
            return true;
        }
        if(!dry) audit?.Reject("跳程内无干燥落点",from+forward*3);
        return false;
    }

    internal static bool TryPlan(IProbe scene, Vector3 from, Vector3 toward, out Vector3 landing)
    {
        landing = default;
        var delta = toward - from;
        if (!float.IsFinite(from.LengthSquared()) || !float.IsFinite(delta.LengthSquared())) return false;
        delta.Y = 0;
        float length = delta.Length();
        if (length < Reach - .001f) return false;
        var forward = delta / length;
        var side = Vector3.Cross(forward, Up) * HalfWidth;
        var end = from + forward * Reach;
        if (!new Terrain(scene).BlockedEdge(from, end, out _)) return false;

        bool Floor(Vector3 top, float depth, out float y)
        {
            y = default;
            if (!scene.Support(top,depth,out var hit,out bool wet) || wet || hit is not { } p ||
                !float.IsFinite(p.LengthSquared()) || p.Y > top.Y + .001f ||
                p.Y < top.Y - depth - .001f || Math.Abs(p.X - top.X) > .05f || Math.Abs(p.Z - top.Z) > .05f)
                return false;
            y = p.Y;
            return true;
        }

        bool Free(Vector3 p, Vector3 dir, float distance) =>
            scene.Cast(p, dir, distance, out var hit) && hit == null;

        bool Sweep(Vector3 a, Vector3 b)
        {
            var span = b - a;
            float distance = span.Length();
            var direction = span / distance;
            return Free(a + .10f * Up, direction, distance) &&
                   Free(a + .78f * Up, direction, distance) &&
                   Free(a + Height * Up, direction, distance);
        }

        // Require a near-level, body-wide landing strip, from 0.72 m short
        // to 1.08 m beyond the nominal endpoint. Check the runout at walking
        // height too, since the arc alone can clear a rail on the near lip.
        if (!Floor(end + .35f * Up, .70f, out var y) || Math.Abs(y - from.Y) > .22f) return false;
        end.Y = y;
        for (int lane = -1; lane <= 1; lane++)
        {
            var offset = side * lane;
            var start = from + offset;
            if (!Floor(start + .24f * Up, .48f, out var ground) || Math.Abs(ground - from.Y) > .14f ||
                !Free(start + .10f * Up, Up, Height)) return false;
            var pad = end + offset;
            if (!Sweep(pad - 2 * Step * forward, pad + 3 * Step * forward)) return false;
            for (int i = -2; i <= 3; i++)
            {
                var p = pad + (i * Step) * forward;
                if (!Floor(p + .25f * Up, .50f, out ground) || Math.Abs(ground - y) > .14f ||
                    !Free(p + .10f * Up, Up, Height)) return false;
            }
        }

        // Test the lower arc at feet, torso and head and allow extra rise
        // above the head. A missing floor is not a measurable shallow dip.
        for (int lane = -1; lane <= 1; lane++)
        {
            var offset = side * lane;
            var previous = from + offset;
            int dip = 0;
            for (int i = 1; i <= Steps; i++)
            {
                float t = (float)i / Steps;
                float rise = 4 * t * (1 - t);
                var baseline = Vector3.Lerp(from, end, t) + offset;
                var foot = baseline + Up * rise;
                if (!Sweep(previous, foot) || !Free(foot + .10f * Up, Up, Height + .25f * rise))
                    return false;
                if (i < Steps - 2)
                {
                    if (!Floor(foot + .10f * Up, rise + 1.45f, out var support) ||
                        support > foot.Y + .02f) return false;
                    if (support < baseline.Y - .50f && ++dip > 3) return false;
                }
                previous = foot;
            }
        }
        landing = end;
        return true;
    }
}
