namespace Sparrow;

internal sealed partial class AtlasMesh
{
    internal static AtlasMesh Build(string bg,Func<string,byte[]?> file,CancellationToken cancel)
    {
        float pitch = bg.Contains("/hou/") ? .625f : bg.Contains("/fld/") ? 1.25f : .80f;
        var raster = new Raster(pitch,cancel);
        int sources=AtlasSource.Read(bg,file,raster.Emit,cancel);
        if(sources<=0) throw new InvalidDataException("未读取到静态碰撞");
        return raster.Finish(sources);
    }
}
