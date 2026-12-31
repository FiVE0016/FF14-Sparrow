using System.Numerics;
using System.Text;

namespace Sparrow;

// Static sqpack data only. No live client references, shared caches or IO outside
// the supplied game-file reader. The live scene must still validate each step.
internal static class AtlasSource
{
    internal static int Read(string bg, Func<string, byte[]?> file, Action<AtlasTriangle> emit,
        CancellationToken cancel) => new Reader(file,emit,cancel).Read(bg);

    // All file offsets in scene resources are relative to the enclosing
    // record or offset table. They can be negative for shared analytic data.
    private readonly struct Data(byte[] bytes)
    {
        public int Size => bytes.Length;
        public bool Has(int at, int count) => at >= 0 && count >= 0 && at <= bytes.Length - count;
        public byte B(int at) => bytes[at];
        public int I(int at) => BitConverter.ToInt32(bytes,at);
        public ushort U(int at) => BitConverter.ToUInt16(bytes,at);
        public ulong M(int at) => BitConverter.ToUInt64(bytes,at);
        public Vector3 V(int at) => new(BitConverter.ToSingle(bytes,at),
            BitConverter.ToSingle(bytes,at+4),BitConverter.ToSingle(bytes,at+8));
        public int Ref(int at, int field = 0) => at + I(at+field);
        public bool Tag(int at, ReadOnlySpan<byte> value) =>
            Has(at,value.Length) && bytes.AsSpan(at,value.Length).SequenceEqual(value);
        public string Text(int at)
        {
            if (!Has(at,1)) return "";
            int end = Array.IndexOf(bytes,(byte)0,at,Math.Min(260,Size-at));
            return end > at ? Encoding.ASCII.GetString(bytes,at,end-at).ToLowerInvariant() : "";
        }
        public Matrix4x4 Transform(int at)
        {
            Vector3 r = V(at+12);
            return Matrix4x4.CreateScale(V(at+24)) * Matrix4x4.CreateRotationX(r.X) *
                Matrix4x4.CreateRotationY(r.Y) * Matrix4x4.CreateRotationZ(r.Z) *
                Matrix4x4.CreateTranslation(V(at));
        }
    }

    internal sealed class Reader(Func<string, byte[]?> file, Action<AtlasTriangle> emit, CancellationToken cancel)
    {
        private readonly Dictionary<string,AtlasTriangle[]> meshes = [];
        private readonly Dictionary<string,byte[]?> groups = [];
        private readonly HashSet<string> validFiles = [];
        private long totalBytes;
        private int reads, instances, layers, cachedFaces, nodes, defaultFilter;
        internal int RawFaces { get; private set; }
        internal int Faces { get; private set; }
        internal int Streamed { get; private set; }
        internal int TerrainFaces { get; private set; }
        internal int Instances { get; private set; }
        internal int Shapes { get; private set; }

        private static bool PathOk(string path) => path.Length is > 3 and < 260 &&
            (path.StartsWith("bg/",StringComparison.Ordinal) || path.StartsWith("bgcommon/",StringComparison.Ordinal)) &&
            !path.Contains("..") && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/');

        private byte[]? Load(string path)
        {
            cancel.ThrowIfCancellationRequested();
            if (!PathOk(path)) return null;
            if (++reads > 16384) throw new InvalidDataException("地图资源数量超出上限");
            var bytes = file(path);
            if (bytes == null) return null;
            totalBytes += bytes.Length;
            if (bytes.Length > 64*1024*1024 || totalBytes > 512L*1024*1024)
                throw new InvalidDataException("地图资源过大");
            return bytes;
        }

        internal int Read(string bg)
        {
            cancel.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(bg) || bg.Length > 240) return 0;
            var scene = "bg/" + bg.ToLowerInvariant();
            int level = scene.IndexOf("/level/",StringComparison.Ordinal);
            if (level < 4 || !PathOk(scene)) return 0;
            string terrain = scene[..level];
            var layout = terrain + "/level/bg.lgb";
            if (Load(scene+".lvb") is {} lvb)
            {
                var data = new Data(lvb);
                if (!data.Tag(0,"LVB1"u8) || !data.Tag(12,"SCN1"u8) || !data.Has(20,64)) return 0;
                // The first LVB filter describes the base outdoor scene.
                // Later entries are variants sharing the same layout.
                int filters = data.Ref(20,12);
                if (filters != 20 && data.Has(filters,8) && data.I(filters+4) is > 0 and <= 2048)
                {
                    int first = data.Ref(filters);
                    if (data.Has(first,28*data.I(filters+4)) && data.U(first+16)!=0 && data.U(first+18)==0)
                        defaultFilter = data.I(first+4);
                }
                int general = data.Ref(20,8);
                if (data.Has(general,8) && data.I(general+4) != 0)
                {
                    string root = data.Text(data.Ref(general,4));
                    if (PathOk(root)) terrain = root;
                }
                int table = data.Ref(20,20), count = data.I(44);
                if (count is > 0 and <= 128 && data.Has(table,count*4))
                    for (int i = 0; i < count; i++)
                    {
                        string path = data.Text(data.Ref(table,i*4));
                        if (path.EndsWith("/bg.lgb",StringComparison.Ordinal) && PathOk(path))
                        { layout = path; break; }
                    }
            }
            string dir = terrain+"/collision/";
            if (Load(dir+"list.pcb") is {} list && list.Length >= 32)
            {
                var data = new Data(list);
                int count = data.I(0);
                if (count is > 0 and <= 8192 && data.Has(32,count*32))
                    for (int i = 0; i < count; i++)
                    {
                        int id = data.I(32+32*i);
                        if (id is < 0 or > 999999) continue;
                        string path = dir+"tr"+id.ToString("D4",System.Globalization.CultureInfo.InvariantCulture)+".pcb";
                        if (!validFiles.Contains(path)) Mesh(path,Matrix4x4.Identity,0,0,true);
                    }
            }
            Streamed = validFiles.Count;
            TerrainFaces = Faces;
            if (Load(layout) is {} lgb)
            {
                var data = new Data(lgb);
                if (data.Tag(0,"LGB1"u8) && data.Tag(12,"LGP1"u8)) Group(data,20,Matrix4x4.Identity,0);
            }
            cancel.ThrowIfCancellationRequested();
            return Faces == 0 ? 0 : validFiles.Count;
        }

        private void Mesh(string path, Matrix4x4 world, ulong mask, ulong value, bool streamed = false)
        {
            if (!path.EndsWith(".pcb",StringComparison.Ordinal) || path.Contains("/dyna/")) return;
            if (!meshes.TryGetValue(path,out var triangles))
            {
                triangles = Load(path) is {} data ? Decode(new(data)) : [];
                if (!streamed)
                {
                    if ((cachedFaces += triangles.Length) > 2000000) throw new InvalidDataException("静态网格过大");
                    meshes.Add(path,triangles);
                }
            }
            if (triangles.Length == 0) return;
            validFiles.Add(path);
            if (!streamed) Instances++;
            bool mirror = world.GetDeterminant() < 0;
            foreach (var t in triangles)
            {
                var material = (t.Material & ~mask) | value;
                if (streamed) Output(t.A,t.B,t.C,material);
                else Output(Vector3.Transform(t.A,world),Vector3.Transform(mirror ? t.C : t.B,world),
                    Vector3.Transform(mirror ? t.B : t.C,world),material);
            }
        }

        private static bool Valid(Vector3 p) => p.LengthSquared() < 10000f*10000;

        private void Output(Vector3 a,Vector3 b,Vector3 c,ulong material)
        {
            if ((++RawFaces & 1023) == 0) cancel.ThrowIfCancellationRequested();
            if (RawFaces > 6000000) throw new InvalidDataException("地图碰撞面过多");
            if ((material & 0x2000) == 0 || !Valid(a) || !Valid(b) || !Valid(c) ||
                Vector3.Cross(b-a,c-a).LengthSquared() < 1e-10f) return;
            emit(new(a,b,c,material));
            Faces++;
        }

        // Version 1 and 4 PCB. A node holds raw vertices first, then 16-bit
        // coordinates relative to its own bounds. The primitive array is
        // packed immediately after them, even when not aligned to four bytes.
        private AtlasTriangle[] Decode(Data b)
        {
            if (!b.Has(0,64) || b.I(4) is not (1 or 4)) return [];
            int children = b.I(8), count = b.I(12);
            if (children < 0 || children >= b.Size/48 || count <= 0 || count > Math.Min(500000,b.Size/12)) return [];
            var result = new AtlasTriangle[count];
            var todo = new Stack<int>();
            todo.Push(16);
            int seen = 0, used = 0, end = 16;
            Span<Vector3> vertices = stackalloc Vector3[256];
            while (todo.TryPop(out var p))
            {
                if ((seen & 127) == 0) cancel.ThrowIfCancellationRequested();
                if (++nodes > 2000000) throw new InvalidDataException("碰撞节点过多");
                if (seen++ > children || p < end || !b.Has(p,48)) return [];
                for (int k = 12; k >= 8; k -= 4)
                    if (b.I(p+k) != 0) todo.Push(b.Ref(p,k));
                int packed = b.U(p+40), n = b.U(p+42), raw = b.U(p+44), v = p+48;
                if (raw+packed > vertices.Length || used+n > count || !b.Has(v,12*raw+6*packed+12*n)) return [];
                Vector3 lo = b.V(p+16), hi = b.V(p+28);
                if (!Valid(lo) || !Valid(hi)) return [];
                for (int i=0; i<raw; i++,v+=12) vertices[i] = b.V(v);
                for (int i=0; i<packed; i++,v+=6)
                    vertices[i+raw] = lo+(hi-lo)*new Vector3(b.U(v),b.U(v+2),b.U(v+4))/65535f;
                for (int i=0; i<n; i++,v+=12)
                {
                    int a = b.B(v), c = b.B(v+1), d = b.B(v+2);
                    if (Math.Max(a,Math.Max(c,d)) >= raw+packed) return [];
                    result[used++] = new(vertices[a],vertices[c],vertices[d],b.M(v+4));
                }
                end = v;
            }
            return seen == children+1 && used == count ? result : [];
        }

        private bool BaseLayer(Data b,int layer)
        {
            if (!b.Has(layer,52) || b.I(layer+24)!=0 || b.B(layer+28)!=0) return false;
            int filter = b.Ref(layer,20);
            if (filter == layer) return true;
            if (!b.Has(filter,12)) return false;
            int op = b.I(filter);
            if (op == 0) return true;
            int keys = b.Ref(filter,4), n = b.I(filter+8);
            if (defaultFilter==0 || op is not (1 or 2) || n is <= 0 or > 2048 || !b.Has(keys,n*4)) return false;
            for (int i=0;i<n;i++) if (b.I(keys+i*4)==defaultFilter) return op==1;
            return op==2;
        }

        private void Group(Data b,int header,Matrix4x4 parent,int depth,bool foundation=false)
        {
            if (!b.Has(header,16)) return;
            int table = b.Ref(header,8), count = b.I(header+12);
            if (count is <= 0 or > 4096 || !b.Has(table,count*4)) return;
            for (int i = 0; i < count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                if (++layers > 100000) throw new InvalidDataException("地图图层过多");
                int layer = b.Ref(table,i*4);
                if (!BaseLayer(b,layer)) continue;
                bool housing = b.B(layer+29)!=0;
                int objects = b.Ref(layer,8), n = b.I(layer+12);
                if (n is <= 0 or > 200000 || !b.Has(objects,n*4)) continue;
                if (depth != 0)
                {
                    // DoorRange means a proximity-operated door. Its closed
                    // state is dynamic. Keep the surrounding static frame.
                    // Only the single direct plot base is stable in housing
                    // groups. Never descend into fences, furniture or houses.
                    int bases=0;
                    if (n>8192 || foundation && count!=1) continue;
                    for (int j=0; j<n; j++)
                    {
                        int at = b.Ref(objects,j*4);
                        if (!b.Has(at,48) || b.I(at)==58) return;
                        if (!foundation || b.I(at)==6) continue;
                        if (b.I(at)!=1 || !b.Has(at,92) || b.I(at+56)!=1) return;
                        bases++;
                    }
                    if (foundation && bases!=1) return;
                }
                for (int j=0; j<n; j++)
                {
                    if ((++instances & 511) == 0) cancel.ThrowIfCancellationRequested();
                    if (instances > 1000000) throw new InvalidDataException("地图实例过多");
                    int at = b.Ref(objects,j*4);
                    if (!b.Has(at,48)) continue;
                    int type = b.I(at);
                    if (type is not (1 or 6 or 57)) continue;
                    if (foundation && type!=1 || !foundation && housing && type!=6) continue;
                    if (type == 1 && (!b.Has(at,92) || b.I(at+56)==0)) continue;
                    var world = b.Transform(at+12) * parent;
                    bool plane = type==57 && b.Has(at,84) && b.I(at+48) is 4 or 6;
                    if (!Valid(world.Translation) || !plane && !(MathF.Abs(world.GetDeterminant()) > 1e-10f)) continue;
                    if (type == 6)
                    {
                        if (depth >= 3 || !b.Has(at,52)) continue;
                        string path = b.Text(b.Ref(at,48));
                        bool baseOnly = depth==0 && housing && path.Contains("/hou/dyna/house/") &&
                            path.EndsWith("_house.sgb",StringComparison.Ordinal);
                        if (!baseOnly && (housing || !path.Contains("/shared/for_bg/") ||
                            !path.EndsWith(".sgb",StringComparison.Ordinal) || path.Contains("/dyna/"))) continue;
                        if (!groups.TryGetValue(path,out var data)) groups[path] = data = Load(path);
                        if (data == null) continue;
                        var sg = new Data(data);
                        if (sg.Tag(0,"SGB1"u8) && sg.Tag(12,"SCN1"u8) && sg.Has(20,64) && sg.I(24)==1)
                            Group(sg,sg.Ref(20),world,depth+1,baseOnly);
                        continue;
                    }
                    if (!b.Has(at,84)) continue;
                    ulong mask = (uint)b.I(at+60) | ((ulong)(uint)b.I(at+68)<<32);
                    ulong value = (uint)b.I(at+64) | ((ulong)(uint)b.I(at+72)<<32);
                    if (type == 57)
                    {
                        if (b.B(at+54) == 0 || b.B(at+76) != 0) continue;
                        int shape = b.I(at+48);
                        if (shape == 5) Mesh(b.Text(b.Ref(at,80)),world,mask,value);
                        else Shape(shape,world,value);
                    }
                    else if (b.I(at+56) == 1) Mesh(b.Text(b.Ref(at,52)),world,mask,value);
                    else if (b.I(at+56) == 2)
                    {
                        int a = b.Ref(at,76);
                        if (!b.Has(a,80)) continue;
                        Vector3 lo = b.V(a+56), hi = b.V(a+68);
                        if (!Valid(lo) || !Valid(hi)) continue;
                        var box = Matrix4x4.CreateScale((hi-lo)*.5f) * Matrix4x4.CreateTranslation((lo+hi)*.5f);
                        Shape(b.I(a+16),box*b.Transform(a+20)*world,((uint)b.I(a+4) & ~mask) | value);
                    }
                }
            }
        }

        private void Shape(int kind,Matrix4x4 world,ulong material)
        {
            if (kind is not (1 or 3 or 4 or 6)) return;
            Shapes++;
            bool mirror = world.GetDeterminant() < 0;
            Vector3 P(float x,float y,float z) => Vector3.Transform(new(x,y,z),world);
            void Tri(Vector3 a, Vector3 b, Vector3 c) => Output(a,mirror ? c : b,mirror ? b : c,material);
            void Quad(Vector3 a,Vector3 b,Vector3 c,Vector3 d) { Tri(a,b,c); Tri(a,c,d); }
            if (kind is 4 or 6)
            {
                Quad(P(-1,-1,0),P(1,-1,0),P(1,1,0),P(-1,1,0));
                return;
            }
            int sides = kind==1 ? 4 : 12;
            var top = P(0,1,0);
            var bottom = P(0,-1,0);
            Vector3 Edge(int i,float y)
            {
                if (kind == 1) return P(i is 0 or 3 ? -1 : 1,y,i <= 1 ? -1 : 1);
                float angle = i*MathF.Tau/sides;
                return P(MathF.Cos(angle),y,MathF.Sin(angle));
            }
            for (int i=0;i<sides;i++)
            {
                int j = (i+1)%sides;
                Vector3 a=Edge(i,-1), b=Edge(i,1), c=Edge(j,1), d=Edge(j,-1);
                Quad(a,b,c,d);
                Tri(top,c,b);
                Tri(bottom,a,d);
            }
        }
    }
}
