using System.Numerics;

namespace Sparrow;

internal interface IProbe
{
    // False means scene unavailable. Null hit means the entire ray was free.
    bool Cast(Vector3 origin, Vector3 direction, float distance, out Vector3? hit);
    bool Support(Vector3 top,float depth,out Vector3? hit,out bool water)
    {
        water=false;
        return Cast(top,-Vector3.UnitY,depth,out hit);
    }
}

// A planned exit ends this leg. Only an observed landing starts the next one.
internal sealed class WaterSurface(Terrain collision, float? swimY=null,AtlasMesh? atlas=null) : ITerrain
{
    private Vector3? goal;
    private bool requiresBank;
    internal bool MayJump {get;set;}
    internal ShoreAudit Audit {get;}=new();
    private bool destinationOnMesh;
    internal bool TryLeap(Vector3 from,Vector3 toward,out Vector3 landing)
    {
        landing=default;
        if(!MayJump || !swimY.HasValue || Bank(from)) return false;
        return collision.ShoreJump(from,toward,out landing,Audit);
    }
    internal float ExitPenalty(Vector3 point,Vector3 destination)
    {
        if(Vector3.DistanceSquared(point,destination)<64 &&
            collision.Clear(point,destination,TravelMode.Ground)) return 0;
        if(atlas==null || !destinationOnMesh || atlas.Project(point,1.2f)==null) return 1;
        return atlas.Connected(point,destination)?0:24;
    }
    internal bool Bank(Vector3 p) => swimY is {} y && p.Y >= y+.44f;
    internal bool NeedsBank(Vector3 destination)
    {
        if (goal!=destination)
        {
            goal=destination;
            destinationOnMesh=atlas?.Project(destination,2)!=null;
            requiresBank=swimY is {} y && (Math.Abs(destination.Y-y)>1 ||
                !collision.WaterAt(destination with {Y=y}));
        }
        return requiresBank;
    }
    public bool TryStep(Vector3 from, Vector3 toward, TravelMode mode, out Vector3 point)
    {
        point=from;
        float y=swimY ?? from.Y;
        var offset=(toward-from) with {Y=0};
        float length=offset.Length();
        if (!float.IsFinite(length) || length>8) return false;
        // Do not walk on a predicted landing. Stop this edge at first
        // contact, even if the requested step continues up the bank.
        if (Bank(point)) return false;
        int count=(int)MathF.Ceiling(length/.60f);
        for(int i=1;i<=count;i++)
        {
            var next=from+offset*((float)i/count);
            if (swimY==null)
            {
                if (!collision.TryStep(point,next with {Y=y},TravelMode.Dive,out point)) return false;
                continue;
            }
            if (!collision.SwimStep(point,next with {Y=y},out var end,Audit)) return false;
            point=end;
            if (Bank(point)) break;
        }
        return true;
    }
    public bool Clear(Vector3 from, Vector3 to, TravelMode mode) =>
        TryStep(from,to,mode,out var actual) && Bank(actual)==Bank(to) && Vector3.DistanceSquared(actual,to)<.58f*.58f;
}

internal sealed partial class Terrain(IProbe scene) : ITerrain
{
#if JOURNAL
    internal string LastFooting {get;private set;}="未检测";
#endif
    private static readonly Vector3 Up = Vector3.UnitY;

    internal bool WaterAt(Vector3 p) =>
        scene.Support(p+Up*.84f,1.02f,out var floor,out bool wet) && wet && floor is {} h &&
        (MathF.Abs(h.Y-p.Y-.60f)<.13f || MathF.Abs(h.Y-p.Y)<.13f);

    // Without the game's swim state a lone sheet (or a missing ray) is
    // insufficient. Probe the lower plane independently of submerged rocks.
    internal bool SwimPlane(Vector3 p,out Vector3 feet,float drop=.15f)
    {
        feet=default;
        if (!scene.Support(p+Up*.83f,.93f+drop,out var top,out bool wet) || !wet ||
            top is not {} sheet || !scene.Support(sheet-Up*.49f,.22f,out var lower,out wet) ||
            !wet || lower is not {} swim || Math.Abs(sheet.Y-swim.Y-.60f)>.085f ||
            swim.Y>p.Y+.15f || swim.Y<p.Y-drop) return false;
        feet=swim;
        return true;
    }

    // Measure the surface independently of the actor's elevation. This
    // downward search is distinct from the close-range "already swimming"
    // check. A dry bridge, a missing ray or a lone sheet is not an inlet.
    internal bool Inlet(Vector3 edge,out Vector3 feet,out bool sheetOnly)
    {
        sheetOnly=false;
        feet=default;
        if(!scene.Support(edge+Up*.83f,32,out var hit,out bool wet) || !wet || hit is not {} sheet)
            return false;
        if(SwimPlane(sheet-Up*.6f,out feet)) return true;
        sheetOnly=true;
        return false;
    }

    // Check the approach, the vertical clearance above the surface and a
    // body-wide receiving lane. A higher drop needs more clear water ahead.
    internal bool EntryLane(Vector3 lip,Vector3 first,Vector3 dir,ShoreAudit audit,out Vector3 aim)
    {
        aim=default;
        float drop=Math.Max(0,lip.Y-first.Y-.60f);
        float run=.72f+MathF.Sqrt(drop)*.98f;
        var reach=first+dir*run;
        var side=Vector3.Cross(dir,Up)*.26f;
        if(!TryStep(lip,reach with {Y=lip.Y},TravelMode.Dive,out _))
        { audit.Reject("入水方向有墙或护栏",first);return false; }
        int sections=(int)MathF.Ceiling(run/.55f);
        var prev=first;
        for(int n=0;n<=sections;n++)
        {
            var p=Vector3.Lerp(first,reach,n/(float)sections);
            for(int lane=-1;lane<=1;lane++)
            {
                var q=p+side*lane;
                if(!SwimPlane(q,out var actual) || Math.Abs(actual.Y-first.Y)>.12f)
                { audit.Reject("入水缓冲区缺少连续泳层",q);return false; }
                if(!Free(actual+Up*.73f,Up,drop+1.65f))
                { audit.Reject("水面上方有遮挡",actual);return false; }
            }
            if(n>0 && !TryStep(prev,p,TravelMode.Dive,out _))
            { audit.Reject("入水后泳道被挡",p);return false; }
            prev=p;
        }
        aim=reach;
        return true;
    }

    internal bool ShoreJump(Vector3 from,Vector3 toward,out Vector3 landing,ShoreAudit? audit=null) =>
        JumpGeometry.TryShore(scene,from,toward,out landing,audit);

    internal bool DryFooting(Vector3 p) =>
        scene.Support(p+Up*.15f,.39f,out var hit,out bool wet) && !wet && hit.HasValue;

    internal Vector3? Nearest(Vector3 point, float horizontal, float vertical)
    {
        if (!float.IsFinite(point.LengthSquared()) || !(horizontal is >= 0 and <= 32) ||
            !(vertical is >= 0 and <= 512)) return null;
        // Sample from the requested elevation first to avoid snapping up to a bridge.
        Vector3? Floor(Vector3 p)
        {
            foreach (var h in new[] { Math.Min(.65f, vertical), vertical })
            {
                if (!scene.Support(p + Up * (h + .02f), 2*h + .04f, out var hit,out var wet)) return null;
                if (wet) continue;
                if (hit is { } ground && MathF.Abs(ground.Y - p.Y) <= vertical + .001f &&
                    Free(ground + Up * .1f, Up, 1.55f)) return ground;
            }
            return null;
        }
        if (Floor(point) is { } direct) return direct;
        if (horizontal > 0)
        for (int ring = 1; ring <= 2; ring++)
        for (int n = 0; n < 8; n++)
        {
            var angle = n * MathF.PI / 4;
            var offset = new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * (horizontal * ring / 2);
            if (Floor(point + offset) is { } next) return next;
        }
        return null;
    }

    internal bool ProjectFlag(Vector3 near, out Vector3 point) =>
        ProjectFlag(near,out point,out _);

    internal bool ProjectFlag(Vector3 near, out Vector3 point,out bool water)
    {
        point = near;
        water=false;
        // Map flags don't specify a floor. Prefer the surface nearest the player's height.
        foreach (var height in new float[] { 1.4f, 12, 50, 240 })
        {
            if (!scene.Support(near + height * Up, 2 * height + 1f, out var hit,out water)) return false;
            if (hit is { } floor) { point = floor; return true; }
        }
        return false;
    }

    // A two-dimensional pin may be over a pier or a bridge. Starting a
    // downward ray at the swimmer's height would see only the water below it.
    internal bool DeckOverWater(Vector3 sheet,out Vector3 deck)
    {
        deck=default;
        float last=float.NegativeInfinity;
        foreach(float rise in new float[]{1.6f,3.2f,5.2f,7.5f,11,16,24,36})
        {
            if(!scene.Support(sheet+Up*rise,rise,out var hit,out bool wet)) break;
            if(wet || hit is not {} floor || floor.Y<sheet.Y+.12f || Math.Abs(floor.Y-last)<.04f) continue;
            last=floor.Y;
            if(!Free(floor+Up*.1f,Up,1.65f)) continue;
            int stable=0;
            for(int lane=0;lane<4;lane++)
            {
                var side=(lane<2?Vector3.UnitX:Vector3.UnitZ)*(lane%2==0?.38f:-.38f);
                if(scene.Support(floor+side+Up*.33f,.66f,out var probe,out wet) && !wet &&
                    probe is {} pad && Free(pad+Up*.10f,Up,1.65f)) stable++;
            }
            if(stable<3) continue;
            deck=floor;
            return true;
        }
        return false;
    }

    internal bool FlightGoal(Vector3 near, out Vector3 point)
    {
        if (!ProjectFlag(near,out point)) return false;
        if (!Free(point + Up * .12f, Up, 3.35f)) return false;
        point += Up * 1.8f;
        return true;
    }

    public bool Clear(Vector3 from, Vector3 to, TravelMode mode)
        => TryStep(from, to, mode, out var end) && Math.Abs(end.Y - to.Y) < 0.58f;

    public bool TryStep(Vector3 from, Vector3 toward, TravelMode mode, out Vector3 point)
        => Sample(from,toward,mode,out point,out _);

    internal bool SwimStep(Vector3 from,Vector3 next,out Vector3 point,ShoreAudit? audit=null)
    {
        point=from;
        // A swimmer's origin is below the contact plane. A real landing
        // must rise gently out of that plane and have room to stand.
        if (!scene.Support(next+Up*1.85f,2.01f,out var hit,out bool wet) || hit is not {} bank)
        { audit?.Reject("水层支撑缺失",next); return false; }
        if (wet)
        {
            if(Math.Abs(bank.Y-next.Y-.60f)>=.13f && Math.Abs(bank.Y-next.Y)>=.13f)
            { audit?.Reject("水层不连续",bank); return false; }
            if(TryStep(from,next,TravelMode.Dive,out point)) return true;
            audit?.Reject("泳道净空不足",next);
            return false;
        }
        if(bank.Y < next.Y+.44f) { audit?.Reject("落脚处仍在水下",bank);return false; }
        var lip=new Vector3(from.X,next.Y+.60f,from.Z);
        var direction=next-from;
        if(bank.Y-lip.Y > .32f) {audit?.Reject("步行岸坎过高",bank);return false;}
        if(direction.LengthSquared()<.00001f || !TryStep(lip,bank,TravelMode.Dive,out _))
        {audit?.Reject("步行入口被挡",bank);return false;}
        if(!BankPad(bank,Vector3.Normalize(direction),out point,audit)) return false;
        if(point.Y<next.Y+.44f) {audit?.Reject("岸后回落水中",point);return false;}
        return true;
    }

    // Aim inside a dry strip. A tiny rock or the vertical face of a ledge
    // is not a useful exit even when its centre ray touches a dry triangle.
    internal bool BankPad(Vector3 edge,Vector3 forward,out Vector3 inside,ShoreAudit? audit=null)
    {
        inside=default;
        var side=Vector3.Cross(forward,Up)*.28f;
        for(int lane=-1;lane<=1;lane++)
        {
            var p=edge+side*lane;
            if(!scene.Support(p+Up*.22f,.44f,out var hit,out bool wet) || wet || hit is not {} foot)
            { audit?.Reject("落点过窄或悬空",p);return false; }
            if(!Free(foot+Up*.10f,Up,1.65f))
            { audit?.Reject("落点头顶受阻",foot);return false; }
            if(!TryStep(foot,foot+forward*.48f,TravelMode.Ground,out var end) ||
               Math.Abs(end.Y-edge.Y)>.37f || !Free(end+Up*.10f,Up,1.65f))
            { audit?.Reject("岸后过陡或不通",foot);return false; }
            if(lane==0) inside=end;
        }
        return true;
    }

    // A segment may be walkable while still requiring continuous sampling
    // (stairs, slopes, or a bump in the middle of a level-looking line).
    internal bool GroundLine(Vector3 from, Vector3 to, out bool level)
    {
        bool clear = Sample(from,to,TravelMode.Ground,out var end,out level) &&
            MathF.Abs(end.Y - to.Y) < .58f;
#if JOURNAL
        if(clear) LastFooting=level?"平路通过":"起伏路段通过";
        else if(LastFooting=="检测中") LastFooting="终点高度未通过";
#endif
        level &= clear && MathF.Abs(from.Y - to.Y) <= .1f;
        return clear;
    }

    // Confirm a failed edge independently, locating the last supported step.
    // Missing collision data is never evidence for an obstacle.
    internal bool BlockedEdge(Vector3 from,Vector3 to,out Vector3 last)
    {
        var verify = new Confirmation(scene);
        return !new Terrain(verify).TryStep(from,to,TravelMode.Ground,out last) && verify.Known;
    }

    private sealed class Confirmation(IProbe source) : IProbe
    {
        internal bool Known = true;
        public bool Cast(Vector3 origin,Vector3 direction,float distance,out Vector3? hit)
            => Known &= source.Cast(origin,direction,distance,out hit);
        public bool Support(Vector3 top,float depth,out Vector3? hit,out bool water)
            => Known &= source.Support(top,depth,out hit,out water);
    }

    private bool Sample(Vector3 from, Vector3 toward, TravelMode mode, out Vector3 point, out bool level)
    {
#if JOURNAL
        LastFooting="检测中";
#endif
        level = mode == TravelMode.Ground;
        point = from;
        var offset = toward - from;
        if (mode == TravelMode.Ground) offset.Y = 0;
        var length = offset.Length();
        if (!float.IsFinite(length) || length > 8) return false;
        if (length < 0.001f) return true;
        var lateral = Vector3.Cross(offset, Up);
        lateral = lateral.LengthSquared() > 0.0001f ? Vector3.Normalize(lateral) : Vector3.UnitX;
        var ground = mode == TravelMode.Ground;
        int n = ground ? (int)MathF.Ceiling(length / 0.64f) : 1;
        for (int i = 1; i <= n; ++i)
        {
            var next = from + offset * ((float)i / n);
            if (ground)
            {
                next.Y = point.Y;
                if (!scene.Support(next + Up * 0.86f, 1.75f, out var floor,out bool wet) || wet ||
                    floor is not { } support || MathF.Abs(support.Y - point.Y) > 0.32f + length / n * 0.7f)
                {
#if JOURNAL
                    LastFooting=wet?"水面不能作为步行支撑":floor==null?"支撑未确认":"高差未通过";
#endif
                    return false;
                }
                next.Y = support.Y;
                // Subdivide abrupt descents. Stairs and continuous ramps
                // can pass, but a single ledge must not pass as a slope.
                if (point.Y-next.Y > .33f &&
                    (!scene.Support(Vector3.Lerp(point,next,.5f)+Up*.65f,1.30f,out var mid,out wet) ||
                     wet || mid is not {} m || MathF.Max(point.Y-m.Y,m.Y-next.Y) > .33f))
                {
#if JOURNAL
                    LastFooting="下坡支撑不连续";
#endif
                    return false;
                }
                level &= MathF.Abs(next.Y - point.Y) <= .075f && MathF.Abs(next.Y - from.Y) <= .10f;
            }
            var delta = next - point;
            var distance = delta.Length();
            var forward = delta / distance;
            var waist = point + Up * 0.72f;
            if (!Free(waist, forward, distance + 0.08f) ||
                !Free(waist + lateral * 0.26f, forward, distance) ||
                !Free(waist - lateral * 0.26f, forward, distance) ||
                !Free(point + Up * 1.55f, forward, distance) ||
                !ground && !Free(point + Up * 0.12f, forward, distance))
            {
#if JOURNAL
                LastFooting="身体净空未通过";
#endif
                return false;
            }
            point = next;
        }
        return true;
    }

    private bool Free(Vector3 from, Vector3 direction, float length)
        => scene.Cast(from, direction, length, out var hit) && !hit.HasValue;
}

