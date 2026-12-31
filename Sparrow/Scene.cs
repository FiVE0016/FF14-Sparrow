using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace Sparrow;

// Only invoked by the framework thread. Never keep a collision pointer between calls.
internal sealed unsafe class Scene : IProbe
{
    private static BGCollisionModule* Read(out SceneState state)
    {
        state = SceneState.Missing;
        if (BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter == null) return null;
        var game = Framework.Instance();
        if (game == null) return null;
        var bg = game->BGCollisionModule;
        if (bg == null || bg->ShuttingDown || bg->SceneManager == null) return null;
        state = bg->LoadInProgressCounter == 0 ? SceneState.Ready : SceneState.Streaming;
        return state == SceneState.Ready ? bg : null;
    }

    internal SceneState State { get { Read(out var state); return state; } }
    internal bool Ready => State == SceneState.Ready;
    internal static string PendingReason()
    {
        if (BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter == null) return "碰撞接口未就绪";
        var game = Framework.Instance();
        if (game == null || game->BGCollisionModule == null) return "场景尚未创建";
        var bg = game->BGCollisionModule;
        if (bg->ShuttingDown) return "场景卸载中";
        if (bg->SceneManager == null) return "场景管理器未就绪";
        return $"地形加载中（{bg->LoadInProgressCounter}）";
    }
    public bool Cast(Vector3 origin, Vector3 direction, float distance, out Vector3? hit)
        => Ray(origin,direction,distance,out hit,out _);

    public bool Support(Vector3 top,float depth,out Vector3? hit,out bool water)
        => Ray(top,-Vector3.UnitY,depth,out hit,out water);

    private static bool Ray(Vector3 origin,Vector3 direction,float distance,out Vector3? hit,out bool water)
    {
        hit = null;
        water = false;
        var bg = Read(out _);
        if (bg == null || !float.IsFinite(direction.LengthSquared())) return false;
        var filter = new RaycastMaterialFilter { Mask = 0x2000, Value = 0x2000 };
        RaycastHit result = default;
        if (!bg->RaycastMaterialFilter(&result, &origin, &direction, distance, 1, (int*)&filter)) return true;
        if (!float.IsFinite(result.Point.LengthSquared())) return false;
        hit = result.Point;
        water = direction.Y < -.99f && AtlasTriangle.WaterLayer(result.Material,result.V1,result.V2,result.V3);
        return true;
    }
}

