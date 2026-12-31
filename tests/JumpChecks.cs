using System.Numerics;

namespace Sparrow;

internal static class JumpChecks
{
    internal static void Run(Action<bool,string> check)
    {
        Vector3 start = new(12,7,-8);
        Vector3 target = start + 9 * Vector3.UnitX;
        var floor = new Box(-3,8,-5,0);
        var rail = new Box(1.65f,1.83f,0,.78f);
        var bank = new Box(-3,1.20f,-5,0);
        var far = new Box(2.18f,8,-5,0);
        Course Scene(params Box[] boxes) => new(start,Vector3.UnitX,boxes);
        bool Plan(Course map) => JumpGeometry.TryPlan(map,start,target,out _);
        void Pass(Course map,Vector3 forward,string label)
        {
            var end = start+forward*3.6f;
            check(!new Terrain(map).Clear(start,end,TravelMode.Ground),label+" blocks ordinary walking");
            check(JumpGeometry.TryPlan(map,start,start+forward*9,out var landing) &&
                  Vector3.Distance(landing,end)<.001f,label+" lands on the verified floor");
        }

        Pass(Scene(floor,rail),Vector3.UnitX,"low rail");
        Pass(Scene(bank,far,new(1.20f,2.18f,-5,-1.05f)),Vector3.UnitX,"short shallow trench");
        Pass(new Course(start,-Vector3.UnitZ,floor,rail),-Vector3.UnitZ,"rotated rail");
        check(!Plan(Scene(floor)),"clear road does not cause a jump");
        check(!Plan(Scene(floor,new(1.65f,1.83f,0,1.5f))),"high wall intersects the arc");
        check(!Plan(Scene(floor,new(.16f,.38f,0,.78f))),"rail too close for lift-off");
        check(!Plan(Scene(bank,far,new(1.20f,2.18f,-5,-2.4f))),"deep pit cannot be jumped");
        check(!Plan(Scene(bank,far)),"unobserved bottom is not a shallow trench");
        check(!Plan(Scene(new(-3,.80f,-5,0),new(.80f,2.48f,-5,-1.05f),new(2.48f,8,-5,0))),
            "long trench exceeds the supported span");
        check(!Plan(Scene(floor,rail,new(1.4f,2.2f,2.5f,2.8f))),"low ceiling intersects the head arc");
        check(!Plan(Scene(floor,rail,new(1.4f,2.2f,.9f,2.8f,.25f,.4f))),"side clearance on ascent");
        check(!Plan(Scene(new(-3,4.2f,-5,0),rail)),"short runout after landing");
        check(!Plan(Scene(new(-3,2.6f,-5,0),new(2.6f,8,-5,0,-.20f,.20f),rail)),
            "landing needs support on both sides");
        check(!Plan(Scene(floor,rail,new(4.1f,4.2f,0,1.4f))),"blocked landing runout");
        check(!Plan(Scene(floor,rail,new(2.8f,8,0,.3f))),"landing elevation is too high");
        check(!JumpGeometry.TryPlan(Scene(floor,rail),start,start+Vector3.UnitX*3,out _),
            "insufficient horizontal approach");
        check(!JumpGeometry.TryPlan(Scene(floor,rail),start,start+Vector3.UnitY*8,out _),
            "pure vertical target");
        check(!JumpGeometry.TryPlan(Scene(floor,rail),start,target with { X=float.NaN },out _) &&
              !JumpGeometry.TryPlan(Scene(floor,rail),start with { Y=float.PositiveInfinity },target,out _),
            "non-finite coordinates");
        check(!Plan(new Course(start,Vector3.UnitX,floor,rail){ FailAt=1 }),
            "missing initial collision probe");
        check(!Plan(new Course(start,Vector3.UnitX,floor,rail){ FailAt=30 }),
            "collision scene lost during clearance checks");
    }

    // Course coordinates are forward, up and lateral distance from take-off.
    // Use the nearest intersection of the entire ray with each solid, including
    // its sides and underside. No special treatment for jump or walking rays.
    private readonly record struct Box(float From,float To,float Bottom,float Top,float Left=-2,float Right=2)
    {
        internal bool Hit(Vector3 p,Vector3 d,float max,out float at)
        {
            var lo = new Vector3(From,Bottom,Left);
            var hi = new Vector3(To,Top,Right);
            at=0;
            for(int i=0;i<3;i++)
            {
                if(MathF.Abs(d[i])<1e-6f)
                {
                    if(p[i]<lo[i] || p[i]>hi[i]) return false;
                    continue;
                }
                float a=(lo[i]-p[i])/d[i], b=(hi[i]-p[i])/d[i];
                at=Math.Max(at,Math.Min(a,b));
                max=Math.Min(max,Math.Max(a,b));
                if(at>max) return false;
            }
            return true;
        }
    }

    private sealed class Course(Vector3 start, Vector3 forward, params Box[] boxes) : IProbe
    {
        private int calls;
        internal int FailAt { get; init; } = int.MaxValue;

        public bool Cast(Vector3 origin,Vector3 direction,float distance,out Vector3? hit)
        {
            hit=null;
            if(++calls>=FailAt) return false;
            Vector3 Local(Vector3 v) => new(Vector3.Dot(v,forward),v.Y,
                Vector3.Dot(v,Vector3.Cross(forward,Vector3.UnitY)));
            var p=Local(origin-start);
            var d=Local(direction);
            foreach(var box in boxes)
            {
                if(!box.Hit(p,d,distance,out var at)) continue;
                distance=at;
                hit=origin+direction*at;
            }
            return true;
        }
    }
}
