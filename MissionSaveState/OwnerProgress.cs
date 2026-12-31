using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using NuclearOption.Networking;

namespace MissionSaveState;

/// <summary>
/// What the host player earns credit for on a deployed unit. The mission file has no field for the player,
/// so the game spawns every saved unit without one. Each flag stands for one place the game looks.
/// </summary>
internal sealed class OwnerProgress
{
    // The vehicle's owner. Repairs pay this player.
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Vehicle { get; set; }
    // The player on the unit's permanent record. Kills and airbase captures pay this player.
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Record { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Rearm { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Refuel { get; set; }

    private static readonly System.Reflection.FieldInfo RearmPlayer = AccessTools.Field(typeof(Rearmer), "ownerPlayer");
    private static readonly System.Reflection.FieldInfo RefuelPlayer = AccessTools.Field(typeof(Refueler), "ownerPlayer");

    internal static Dictionary<string, OwnerProgress> Capture(Func<Unit, string> nameOf, ManualLogSource log)
    {
        var result = new Dictionary<string, OwnerProgress>(StringComparer.Ordinal);
        if (!GameManager.GetLocalPlayer<Player>(out var player) || player == null)
            return result;
        foreach (var unit in UnitRegistry.allUnits)
        {
            // The player's aircraft gets its player back when it spawns.
            if (unit == null || unit.disabled || !(unit is GroundVehicle || unit is Container))
                continue;
            CampaignProgress.Try(log, $"capture owner of '{unit.UniqueName}'", () =>
            {
                var owner = new OwnerProgress
                {
                    Vehicle = unit is GroundVehicle vehicle && vehicle.Networkowner == player,
                    Record = UnitRegistry.TryGetPersistentUnit(unit.persistentID, out var record) && record.player == player,
                    Rearm = unit.GetComponentInChildren<Rearmer>(true) is Rearmer rearmer && Pays(RearmPlayer, rearmer, player),
                    Refuel = unit.GetComponentInChildren<Refueler>(true) is Refueler refueler && Pays(RefuelPlayer, refueler, player)
                };
                string name = nameOf(unit);
                if (!string.IsNullOrEmpty(name) && (owner.Vehicle || owner.Record || owner.Rearm || owner.Refuel))
                    result[name] = owner;
            });
        }
        return result;
    }

    private static bool Pays(System.Reflection.FieldInfo field, object component, Player player) =>
        field.GetValue(component) as Player == player;

    internal static int Restore(Dictionary<string, OwnerProgress> owners, Player player, ManualLogSource log)
    {
        int restored = 0;
        foreach (var entry in owners)
        {
            CampaignProgress.Try(log, $"restore owner of '{entry.Key}'", () =>
            {
                if (entry.Value == null || !UnitRegistry.TryGetUnit(entry.Key, out var unit) || unit == null || unit.disabled)
                    return;
                entry.Value.Apply(unit, player);
                restored++;
            });
        }
        return restored;
    }

    private void Apply(Unit unit, Player player)
    {
        if (Vehicle && unit is GroundVehicle vehicle)
            vehicle.Networkowner = player;
        // The game fills this record once, when the unit spawns, so a later owner does not reach it.
        if (Record && UnitRegistry.TryGetPersistentUnit(unit.persistentID, out var record))
            record.player = player;
        if (Rearm && unit.GetComponentInChildren<Rearmer>(true) is Rearmer rearmer)
            RearmPlayer.SetValue(rearmer, player);
        if (Refuel && unit.GetComponentInChildren<Refueler>(true) is Refueler refueler)
            RefuelPlayer.SetValue(refueler, player);
    }
}
