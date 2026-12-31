using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace Sparrow;

// Only invoked by the framework thread. Never keep a collision pointer between calls.
internal sealed unsafe class Scene : IProbe
{
    private static BGCollisionModule* Read()
    {
        if (BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter == null) return null;
        var game = Framework.Instance();
        if (game == null) return null;
        var bg = game->BGCollisionModule;
        return bg == null || bg->ShuttingDown || bg->SceneManager == null || bg->LoadInProgressCounter != 0
            ? null : bg;
    }

    internal bool Ready => Read() != null;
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
    {
        hit = null;
        var bg = Read();
        if (bg == null || !float.IsFinite(direction.LengthSquared())) return false;
        var filter = new RaycastMaterialFilter { Mask = 0x2000, Value = 0x2000 };
        RaycastHit result = default;
        if (!bg->RaycastMaterialFilter(&result, &origin, &direction, distance, 1, (int*)&filter)) return true;
        if (!float.IsFinite(result.Point.LengthSquared())) return false;
        hit = result.Point;
        return true;
    }
}

