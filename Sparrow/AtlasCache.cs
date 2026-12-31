using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Sparrow;

internal sealed partial class AtlasMesh
{
    // Only the static walkable spans are cached. Rebuild adjacency and
    // connected components when opening the cache. Never load executable data.
    private const int Format=4, Magic=0x534D4150;
    internal static string CacheKey(string bg,string revision) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Format}\n{bg}\n{revision}")));

    internal void Save(string path,string key,CancellationToken token=default)
    {
        string staged=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=File.Open(staged,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                using(var compressed=new DeflateStream(stream,CompressionLevel.Fastest,true))
                using(var writer=new BinaryWriter(compressed))
                {
                    writer.Write(Magic);writer.Write(Format);writer.Write(Convert.FromHexString(key));
                    writer.Write(size);writer.Write(Triangles);writer.Write(Sources);writer.Write(Count);
                    int n=0;
                    foreach(var p in points)
                    {
                        if((n++&8191)==0) token.ThrowIfCancellationRequested();
                        writer.Write(p.X);writer.Write(p.Z);writer.Write(p.Height);
                    }
                }
                stream.Position=0;
                byte[] digest=SHA256.HashData(stream);
                stream.Write(digest);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staged,path,true);
        }
        finally { if(File.Exists(staged)) File.Delete(staged); }
    }

    internal static AtlasMesh Load(string path,string key,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var stream=File.OpenRead(path);
        if(stream.Length is <64 or >96_000_000) throw new InvalidDataException("无效缓存长度");
        byte[] packed=new byte[stream.Length-32];
        stream.ReadExactly(packed);
        Span<byte> digest=stackalloc byte[32];
        stream.ReadExactly(digest);
        if(!SHA256.HashData(packed).AsSpan().SequenceEqual(digest)) throw new InvalidDataException("网格缓存损坏");
        using var compressed=new DeflateStream(new MemoryStream(packed,false),CompressionMode.Decompress);
        using var reader=new BinaryReader(compressed);
        if(reader.ReadInt32()!=Magic || reader.ReadInt32()!=Format ||
            !reader.ReadBytes(32).AsSpan().SequenceEqual(Convert.FromHexString(key)))
            throw new InvalidDataException("地图或版本已改变");
        float size=reader.ReadSingle();
        int triangles=reader.ReadInt32(),sources=reader.ReadInt32(),count=reader.ReadInt32();
        if(triangles<=0 || sources<=0 || count is <=0 or >Limit) throw new InvalidDataException("网格数据不完整");
        var cells=new Cell[count];
        for(int i=0;i<count;i++)
        {
            if((i&8191)==0) token.ThrowIfCancellationRequested();
            cells[i]=new(reader.ReadInt16(),reader.ReadInt16(),reader.ReadSingle());
            if(!(Math.Abs(cells[i].Height)<16384)) throw new InvalidDataException("无效高度");
        }
        if(compressed.ReadByte()!=-1) throw new InvalidDataException("额外的网格数据");
        return new(cells,size,triangles,sources,token);
    }
}
