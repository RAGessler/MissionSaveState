using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace MissionSaveState;

/// <summary>Unit settings that missions can change while they run and the mission file cannot hold.</summary>
internal sealed class UnitTraits
{
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float? Skill { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float? Bravery { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float? ExtraCaptureStrength { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float? ExtraCaptureDefense { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Group { get; set; }
    // Only for buildings that are part of the map. Mission units carry their faction in the mission file.
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string MapFaction { get; set; }

    // Still coming down under cargo parachutes.
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Parachuting { get; set; }

    private bool HasData => Parachuting || Skill.HasValue || Bravery.HasValue || ExtraCaptureStrength.HasValue
        || ExtraCaptureDefense.HasValue || Group != null || MapFaction != null;

    internal static Dictionary<string, UnitTraits> Capture(Func<Unit, string> nameOf, ManualLogSource log)
    {
        var result = new Dictionary<string, UnitTraits>(StringComparer.Ordinal);
        foreach (var unit in UnitRegistry.allUnits)
        {
            if (unit == null || unit.disabled || unit is Missile)
                continue;
            CampaignProgress.Try(log, $"capture traits of '{unit.UniqueName}'", () =>
            {
                string name = nameOf(unit);
                var traits = Capture(unit);
                if (!string.IsNullOrEmpty(name) && traits.HasData)
                    result[name] = traits;
            });
        }
        return result;
    }

    private static UnitTraits Capture(Unit unit)
    {
        var traits = new UnitTraits { Parachuting = unit.GetComponentInChildren<CargoDeploymentSystem>() != null && unit.radarAlt > 5f };
        switch (unit)
        {
            case Aircraft aircraft when aircraft.Player == null:
                traits.Skill = aircraft.skill;
                traits.Bravery = aircraft.bravery;
                break;
            case GroundVehicle vehicle: traits.Skill = vehicle.skill; break;
            case Ship ship: traits.Skill = ship.skill; break;
            case Building building when building.BuiltIn && building.GetAirbase() == null:
                traits.MapFaction = building.NetworkHQ == null ? "" : building.NetworkHQ.faction.factionName;
                break;
        }
        float strength = (float)AccessTools.Field(typeof(Unit), "extraCaptureStrength").GetValue(unit);
        // Troops on a landed aircraft add their own share again after loading.
        foreach (var troops in unit.GetComponentsInChildren<MountedTroops>())
            if ((bool)AccessTools.Field(typeof(MountedTroops), "captureActive").GetValue(troops))
                strength -= (float)AccessTools.Field(typeof(MountedTroops), "captureStrength").GetValue(troops);
        float defense = (float)AccessTools.Field(typeof(Unit), "extraCaptureDefense").GetValue(unit);
        if (Mathf.Abs(strength) > 0.001f)
            traits.ExtraCaptureStrength = strength;
        if (Mathf.Abs(defense) > 0.001f)
            traits.ExtraCaptureDefense = defense;
        if (unit.TryGetUnitGroup(out var group) && !string.IsNullOrEmpty(group.groupUniqueName))
            traits.Group = group.groupUniqueName;
        return traits;
    }

    internal static int Restore(Dictionary<string, UnitTraits> units, ManualLogSource log)
    {
        int restored = 0;
        foreach (var entry in units)
        {
            CampaignProgress.Try(log, $"restore traits of '{entry.Key}'", () =>
            {
                if (entry.Value == null || !UnitRegistry.TryGetUnit(entry.Key, out var unit) || unit == null || unit.disabled)
                    return;
                entry.Value.Apply(entry.Key, unit, log);
                restored++;
            });
        }
        return restored;
    }

    private void Apply(string name, Unit unit, ManualLogSource log)
    {
        CampaignProgress.ApplyFloat(log, $"skill of '{name}'", Skill, value =>
        {
            if (unit is Aircraft aircraft) aircraft.skill = value;
            else if (unit is GroundVehicle vehicle) vehicle.skill = value;
            else if (unit is Ship ship) ship.skill = value;
        });
        CampaignProgress.ApplyFloat(log, $"bravery of '{name}'", Bravery, value =>
        {
            if (unit is Aircraft aircraft) aircraft.bravery = value;
        });
        if (Parachuting)
            CampaignProgress.Try(log, $"reopen the parachutes of '{name}'", () =>
            {
                if (unit is GroundVehicle vehicle)
                    vehicle.RpcAirdrop(null);
                else if (unit is Container container)
                    container.RpcAirdrop(null);
            });
        // A new unit starts without extras, so adding them gives the saved total.
        CampaignProgress.ApplyFloat(log, $"capture strength of '{name}'", ExtraCaptureStrength, unit.ModifyCaptureStrength);
        CampaignProgress.ApplyFloat(log, $"capture defense of '{name}'", ExtraCaptureDefense, unit.ModifyCaptureDefense);
        if (MapFaction != null)
            CampaignProgress.Try(log, $"restore faction of '{name}'", () =>
            {
                var hq = MapFaction.Length == 0 ? null : FactionRegistry.HqFromName(MapFaction);
                if (unit.NetworkHQ != hq && (hq != null || MapFaction.Length == 0))
                    unit.NetworkHQ = hq;
            });
        if (!string.IsNullOrEmpty(Group))
            CampaignProgress.Try(log, $"restore group of '{name}'", () =>
            {
                // Later outcomes find a group's units through this name.
                if (unit.SavedUnit != null)
                    unit.SavedUnit.groupUniqueName = Group;
                if (unit.TryGetUnitGroup(out var current) && current.groupUniqueName == Group)
                    return;
                var group = NetworkSceneSingleton<Spawner>.i.GetOrCreateUnitGroup(Group, unit.NetworkHQ);
                bool leads = group.TryGetSavedUnitGroup(out var saved) && saved.leaderUniqueName == name;
                group.AddFormationMember(unit, updateFormation: true, isLeader: leads);
            });
    }
}
