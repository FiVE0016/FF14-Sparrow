using System.Numerics;

namespace Sparrow;

internal sealed partial class AtlasMesh
{
    // Accumulate overlapping triangles before choosing floors. Never raise
    // a continuous bridge, roof and road into one combined surface.
    private sealed class Raster(float pitch,CancellationToken cancel)
    {
        private readonly record struct Span(float Bottom,float Top,int Next);
        private sealed class Tile
        {
            internal readonly int[] Head = new int[Side*Side];
            internal readonly List<Span> Items = [];
        }
        private readonly Dictionary<int,Tile> tiles=[];
        private Tile? previous;
        private int last;
        private int triangles,spans;
        private long tests;
        private readonly List<AtlasTriangle> boundaryCaps=[];

        private void Put(int x,int z,float lo,float hi)
        {
            int key=Page(x,z);
            if(last!=key || previous==null)
            {
                if(!tiles.TryGetValue(key,out previous))
                {
                    if(tiles.Count>=8192) throw new InvalidDataException("场景范围太大");
                    tiles[key]=previous=new Tile();
                }
                last=key;
            }
            int slot=Slot(x,z);
            var cells=previous.Items;
            // Adjacent mesh instances often duplicate the same plane. Merge
            // only like spans. Never let coalescing a wall create support.
            for(int i=previous.Head[slot];i!=0;i=cells[i-1].Next)
            {
                var s=cells[i-1];
                if(lo==hi)
                {
                    if(s.Top==s.Bottom && Math.Abs(s.Top-hi)<.015f) return;
                }
                else if(s.Top>s.Bottom && s.Bottom<=hi && lo<=s.Top)
                {
                    cells[i-1]=new(Math.Min(lo,s.Bottom),Math.Max(hi,s.Top),s.Next);
                    return;
                }
            }
            if(++spans>18_000_000) throw new InvalidDataException("场景超过网格容量");
            cells.Add(new(lo,hi,previous.Head[slot]));
            previous.Head[slot]=cells.Count;
        }

        internal void Emit(AtlasTriangle t)
        {
            // World-envelope caps can cover several square kilometres.
            // They restrict clearance, but neither side is a road.
            if((t.Material&0xffffff)==0x202411 && boundaryCaps.Count<8192)
            {
                var normal=Vector3.Cross(t.B-t.A,t.C-t.A);
                if(normal.Y*normal.Y>=.4f*normal.LengthSquared())
                {
                    boundaryCaps.Add(t);
                    return;
                }
            }
            Rasterize(t,false);
        }

        private void Rasterize(AtlasTriangle t,bool cap)
        {
            if((++triangles&1023)==0) cancel.ThrowIfCancellationRequested();
            if(triangles>4_000_000) throw new InvalidDataException("场景面数过多");
            var (a,b,c,_)=t;
            var lo=Vector3.Min(a,Vector3.Min(b,c));
            var hi=Vector3.Max(a,Vector3.Max(b,c));
            if(!float.IsFinite(a.LengthSquared()+b.LengthSquared()+c.LengthSquared()) ||
                Math.Max(lo.LengthSquared(),hi.LengthSquared())>16384f*16384f) return;
            Vector3 ab=b-a,ac=c-a,n=Vector3.Cross(ab,ac);
            float sq=n.LengthSquared();
            if(sq<.00000001f) return;
            bool horizontal=n.Y*n.Y>=.40f*sq;
            bool water=AtlasTriangle.WaterLayer(t.Material,a,b,c);
            if(!horizontal)
            {
                Wall(a,b,c);
                return;
            }
            int minX=(int)MathF.Ceiling(lo.X/pitch),maxX=(int)MathF.Floor(hi.X/pitch);
            int minZ=(int)MathF.Ceiling(lo.Z/pitch),maxZ=(int)MathF.Floor(hi.Z/pitch);
            float reciprocal=1/n.Y;
            for(int z=minZ;z<=maxZ;z++)
            {
                if((z&127)==0) cancel.ThrowIfCancellationRequested();
                if((tests+=Math.Max(0,maxX-minX+1))>350_000_000) throw new InvalidDataException("地形采样过大");
                float dz=z*pitch-a.Z;
                for(int x=minX;x<=maxX;x++)
                {
                    float dx=x*pitch-a.X;
                    float u=(dz*ac.X-dx*ac.Z)*reciprocal;
                    float v=(dx*ab.Z-dz*ab.X)*reciprocal;
                    if(u<-.00002f || v<-.00002f || u+v>1.00002f) continue;
                    float y=a.Y+ab.Y*u+ac.Y*v;
                    if(cap)
                    {
                        if(!tiles.TryGetValue(Page(x,z),out var tile)) continue;
                        for(int i=tile.Head[Slot(x,z)];i!=0;i=tile.Items[i-1].Next)
                        {
                            var s=tile.Items[i-1];
                            if(s.Top!=s.Bottom || y<=s.Top+.44f || y>=s.Top+Clearance) continue;
                            Put(x,z,y,y+.005f);
                            break;
                        }
                    }
                    // Keep the waterline as an obstruction to submerged
                    // floors, never as a road. Higher spans (bridges) survive.
                    else if(water) Put(x,z,y-Clearance,y+.005f);
                    else if(n.Y>0) Put(x,z,y,y);
                    else Put(x,z,y,y+.005f);
                }
            }
        }

        // Clip steep faces to each footprint. A thin wall or railing may not
        // cover a single sample centre; the clipped vertical span still blocks it.
        private void Wall(Vector3 a,Vector3 b,Vector3 c)
        {
            float pad=Math.Max(.32f,pitch*.52f);
            int minZ=(int)MathF.Ceiling((Math.Min(a.Z,Math.Min(b.Z,c.Z))-pad)/pitch);
            int maxZ=(int)MathF.Floor((Math.Max(a.Z,Math.Max(b.Z,c.Z))+pad)/pitch);
            Span<Vector3> row=stackalloc Vector3[8], tmp=stackalloc Vector3[8], part=stackalloc Vector3[8];
            ReadOnlySpan<Vector3> input=stackalloc Vector3[]{a,b,c};
            for(int z=minZ;z<=maxZ;z++)
            {
                if((z&127)==0) cancel.ThrowIfCancellationRequested();
                int count=Clip(input,tmp,2,z*pitch-pad,true);
                count=Clip(tmp[..count],row,2,z*pitch+pad,false);
                if(count==0) continue;
                float minX=row[0].X,maxX=minX;
                for(int i=1;i<count;i++){minX=Math.Min(minX,row[i].X);maxX=Math.Max(maxX,row[i].X);}
                int left=(int)MathF.Ceiling((minX-pad)/pitch),right=(int)MathF.Floor((maxX+pad)/pitch);
                if((tests+=Math.Max(0,right-left+1))>350_000_000) throw new InvalidDataException("障碍采样过大");
                for(int x=left;x<=right;x++)
                {
                    int m=Clip(row[..count],tmp,0,x*pitch-pad,true);
                    m=Clip(tmp[..m],part,0,x*pitch+pad,false);
                    if(m==0) continue;
                    float lo=part[0].Y,hi=lo;
                    for(int i=1;i<m;i++){lo=Math.Min(lo,part[i].Y);hi=Math.Max(hi,part[i].Y);}
                    Put(x,z,lo,hi+.002f);
                }
            }
        }
        private static int Clip(ReadOnlySpan<Vector3> poly,Span<Vector3> result,int axis,float edge,bool greater)
        {
            if(poly.IsEmpty) return 0;
            int n=0;
            var a=poly[^1];
            foreach(var b in poly)
            {
                float start=a[axis]-edge,end=b[axis]-edge;
                if(start*end<0) result[n++]=a+(b-a)*(start/(start-end));
                if(greater?end>=0:end<=0) result[n++]=b;
                a=b;
            }
            return n;
        }
        internal AtlasMesh Finish(int files)
        {
            foreach(var cap in boundaryCaps) Rasterize(cap,true);
            var points=new List<Cell>(Math.Min(spans,800_000));
            List<float> heights=[];
            foreach(var (key,tile) in tiles)
            {
                cancel.ThrowIfCancellationRequested();
                int ox=(key>>16)*Side,oz=unchecked((short)key)*Side;
                for(int k=0;k<tile.Head.Length;k++)
                {
                    int first=tile.Head[k];
                    if(first==0) continue;
                    heights.Clear();
                    for(int i=first;i!=0;i=tile.Items[i-1].Next)
                    {
                        var s=tile.Items[i-1];
                        if(s.Top!=s.Bottom) continue;
                        float y=s.Top;
                        bool clear=true;
                        for(int j=first;j!=0;j=tile.Items[j-1].Next)
                        {
                            var block=tile.Items[j-1];
                            if(block.Top>y+.44f && block.Bottom<y+Clearance){clear=false;break;}
                        }
                        if(clear) heights.Add(y);
                    }
                    if(heights.Count==0) continue;
                    heights.Sort();
                    for(int i=0;i<heights.Count;i++)
                    {
                        if(i+1<heights.Count && heights[i+1]-heights[i]<Clearance) continue;
                        if(points.Count==Limit) throw new InvalidDataException("地表容量不足");
                        points.Add(new((short)(ox+k%Side),(short)(oz+k/Side),heights[i]));
                    }
                }
                tile.Items.Clear();
            }
            previous=null;
            tiles.Clear();
            return new AtlasMesh(points.ToArray(),pitch,triangles,files,cancel);
        }
    }
}
