using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Sparrow;

/// <summary>Call Capture on the framework thread. Only static sheet indexing runs off-thread.</summary>
internal sealed class ThreatSensor(IObjectTable objects, IDataManager data, IClientState client, ICondition flags)
{
    // Start once on plugin load so the first route normally has field and rank data.
    private readonly Task<ThreatTables> loading = Task.Run(() => ThreatTables.Read(
        data.GetExcelSheet<TerritoryType>(), data.GetExcelSheet<BNpcBase>(), data.GetExcelSheet<Level>()));
    private ThreatMap current = ThreatMap.Empty;
    private SnapshotKey key;
    private long refreshAt;
    private int revision;

    internal ThreatMap Capture(bool enabled, float radius = 15f, float margin = 3f,
        ulong excludedObjectId = 0, bool includeStatic = true)
    {
        if (!enabled || !client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.BetweenAreas] ||
            flags[ConditionFlag.BetweenAreas51] || objects.LocalPlayer is not { } player || !player.IsValid())
        {
            refreshAt = 0;
            return current = ThreatMap.Empty;
        }

        var tableStatus = loading.Status;
        var tables = tableStatus == TaskStatus.RanToCompletion ? loading.Result : null;
        var territory = client.TerritoryType;
        var profile = new ThreatProfile(player.Level,
            tables?.Fields.Contains(territory) == true && !flags[ConditionFlag.BoundByDuty],
            flags[ConditionFlag.Diving], flags[ConditionFlag.Stealthed] ? Concealment.Other : Concealment.None,
            radius, margin, excludedObjectId);
        var nextKey = new SnapshotKey(territory, client.Instance, player.GameObjectId, profile, includeStatic, tableStatus);
        long now = Environment.TickCount64;
        if (now < refreshAt && nextKey == key)
            return current;

        profile = profile with { Stealth = ReadStealth(player, profile.Stealth) };
        var actors = new List<ThreatActor>();
        foreach (var obj in objects)
        {
            if (obj is not IBattleNpc npc || !npc.IsValid() || npc.BattleNpcKind != BattleNpcSubKind.Combatant ||
                !npc.IsTargetable || npc.IsDead || npc.CurrentHp == 0)
                continue;
            var status = npc.StatusFlags;
            if ((status & (StatusFlags.PartyMember | StatusFlags.AllianceMember | StatusFlags.Friend)) != 0)
                continue;
            // Hostile is the client's hostility hint, not a guaranteed server aggro rule.
            actors.Add(new ThreatActor(npc.GameObjectId, npc.BaseId, npc.Position, npc.Level,
                npc.Rotation, npc.HitboxRadius, (status & StatusFlags.Hostile) != 0,
                (status & StatusFlags.InCombat) != 0, npc.TargetObjectId == player.GameObjectId,
                tables?.Elite.Contains(npc.BaseId) == true));
        }

        var sites = includeStatic && profile.Field ? tables?.Sites.GetValueOrDefault(territory) : null;
        string note = tables != null ? "" : loading.Exception != null ? " · 表读取失败，仅实时" : " · 正在读取区域数据";
        var next = new ThreatMap(profile, player.Position, actors, sites ?? [], revision + 1, note);
        if (key.Territory != territory || key.Instance != nextKey.Instance || !next.SameAs(current))
        {
            current = next;
            revision = next.Revision;
        }
        key = nextKey;
        refreshAt = now + 350;
        return current;
    }

    private static Concealment ReadStealth(IBattleChara player, Concealment fallback)
    {
        // CN Status 47 and ActionTransient 303 / 2245 describe the +4 and +9 limits.
        foreach (var status in player.StatusList)
        {
            if (status.StatusId == 47)
                return Concealment.Sneak;
            if (status.StatusId is 614 or 615 && player.ClassJob.RowId is 29 or 30)
                return Concealment.Hide;
        }
        return fallback;
    }

    private readonly record struct SnapshotKey(uint Territory, uint Instance, ulong Player,
        ThreatProfile Profile, bool IncludeStatic, TaskStatus Status);
}

internal sealed record ThreatTables(HashSet<uint> Fields, HashSet<uint> Elite, Dictionary<uint, ThreatSite[]> Sites)
{
    internal static ThreatTables Read(ExcelSheet<TerritoryType> territories, ExcelSheet<BNpcBase> bases, ExcelSheet<Level> levels)
    {
        var fields = territories.Where(t => t.TerritoryIntendedUse.RowId == 1).Select(t => t.RowId).ToHashSet();
        var elite = bases.Where(b => b.Rank != 0).Select(b => b.RowId).ToHashSet();
        // Field placements only. Battalion 4 is the common enemy faction in these rows.
        // The Level radius is not treated as sight range. Direction and level are unknown.
        var sites = levels.Where(r => r.Type == (byte)LayerEntryType.BattleNPC &&
                fields.Contains(r.Territory.RowId) && r.EventId.RowId == 0 && r.Object.Is<BNpcBase>() &&
                bases.GetRowOrDefault(r.Object.RowId)?.Battalion.RowId == 4)
            .GroupBy(r => r.Territory.RowId)
            .ToDictionary(group => group.Key, group => group.Select(r => new ThreatSite(
                r.Object.RowId, new Vector3(r.X, r.Y, r.Z))).ToArray());
        return new(fields, elite, sites);
    }
}
