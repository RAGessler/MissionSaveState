using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.SavedMission;
using NuclearOption.SavedMission.Outcomes;
using UnityEngine;

namespace MissionSaveState;

/// <summary>State of the map itself: weather, airbases being captured, and a mission end that is counting down.</summary>
internal sealed class WorldProgress
{
    public Dictionary<string, float> Weather { get; set; }
    public Dictionary<string, AirbaseControl> Airbases { get; set; }
    public List<PendingEnd> PendingEnds { get; set; }
    public Dictionary<string, GroupFormation> Formations { get; set; }

    internal sealed class AirbaseControl
    {
        public float? Balance { get; set; }
        public string CapturingFaction { get; set; }
    }

    internal sealed class GroupFormation
    {
        public FormationShape Shape { get; set; }
        public float Spacing { get; set; }
    }

    internal sealed class PendingEnd
    {
        public string Faction { get; set; }
        public EndType Type { get; set; }
        public float Seconds { get; set; }
    }

    // The mission file only holds the weather a mission starts with. These are the live values, where they
    // are heading, and the timers of the game's random weather changes.
    private static readonly string[] WeatherFields =
    {
        "windMaxSpeed", "windPrevailingHeading", "windTargetSpeed", "windTargetHeading", "windChangeDelay", "nextWindChange",
        "targetConditions", "targetCloudHeight", "conditionsChangeDelay", "nextConditionsChange"
    };

    internal static WorldProgress Capture(ManualLogSource log)
    {
        var state = new WorldProgress();
        CampaignProgress.Try(log, "capture weather", () =>
        {
            var level = NetworkSceneSingleton<LevelInfo>.i;
            var weather = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["conditions"] = level.conditions,
                ["cloudHeight"] = level.cloudHeight,
                ["windSpeed"] = level.windSpeed,
                ["windHeading"] = level.GetWindHeading(),
                ["windTurbulence"] = level.windTurbulence
            };
            foreach (string field in WeatherFields)
                weather[field] = (float)AccessTools.Field(typeof(LevelInfo), field).GetValue(level);
            state.Weather = weather;
        });
        CampaignProgress.Try(log, "capture airbase control", () =>
        {
            var airbases = new Dictionary<string, AirbaseControl>(StringComparer.Ordinal);
            foreach (var entry in FactionRegistry.airbaseLookup)
            {
                var capture = entry.Value == null ? null : entry.Value.capture;
                if (capture == null)
                    continue;
                // Only a contested airbase differs from what the game sets up by itself.
                float settled = entry.Value.CurrentHQ != null ? 1f : 0f;
                if (capture.controlBalance == settled && capture.capturingHQ == null)
                    continue;
                airbases[entry.Key] = new AirbaseControl
                {
                    Balance = capture.controlBalance,
                    CapturingFaction = capture.capturingHQ == null ? null : capture.capturingHQ.faction.factionName
                };
            }
            state.Airbases = airbases;
        });
        CampaignProgress.Try(log, "capture group formations", () =>
        {
            var formations = new Dictionary<string, GroupFormation>(StringComparer.Ordinal);
            foreach (var group in UnitGroupRegistry.allUnitGroups)
                if (group != null && !string.IsNullOrEmpty(group.groupUniqueName) && group.members.Count > 0 && group.Formation != null)
                    formations[group.groupUniqueName] = new GroupFormation
                    {
                        Shape = group.Formation.formationShape,
                        Spacing = group.Formation.formationSpacing
                    };
            state.Formations = formations;
        });
        CampaignProgress.Try(log, "capture the pending mission end", () => state.PendingEnds = PendingEndPatches.Remaining());
        return state;
    }

    internal void Apply(ManualLogSource log)
    {
        if (Weather != null)
            CampaignProgress.Try(log, "restore weather", ApplyWeather);
        if (Airbases != null)
            foreach (var entry in Airbases)
                CampaignProgress.Try(log, $"restore control of airbase '{entry.Key}'", () => ApplyControl(entry.Key, entry.Value));
        if (Formations != null)
            foreach (var entry in Formations)
                CampaignProgress.Try(log, $"restore formation of group '{entry.Key}'", () => ApplyFormation(entry.Key, entry.Value));
        if (PendingEnds != null)
            foreach (var end in PendingEnds)
                CampaignProgress.Try(log, "restore the pending mission end", () => PendingEndPatches.Resume(end));
        log.LogInfo($"Restored weather, {Airbases?.Count ?? 0} contested airbases and {PendingEnds?.Count ?? 0} pending mission ends.");
    }

    private void ApplyWeather()
    {
        foreach (var entry in Weather)
            if (!CampaignProgress.IsFinite(entry.Value))
                throw new InvalidOperationException($"'{entry.Key}' must be finite.");
        var level = NetworkSceneSingleton<LevelInfo>.i;
        if (Weather.TryGetValue("conditions", out float conditions))
            level.Networkconditions = conditions;
        if (Weather.TryGetValue("cloudHeight", out float cloudHeight))
            level.NetworkcloudHeight = cloudHeight;
        if (Weather.TryGetValue("windTurbulence", out float turbulence))
            level.SetWindTurbulence(turbulence);
        if (Weather.TryGetValue("windSpeed", out float speed))
            level.NetworkwindSpeed = speed;
        if (Weather.TryGetValue("windHeading", out float heading))
            AccessTools.Method(typeof(LevelInfo), "UpdateWindHeading").Invoke(level, new object[] { heading });
        foreach (string field in WeatherFields)
            if (Weather.TryGetValue(field, out float value))
                AccessTools.Field(typeof(LevelInfo), field).SetValue(level, value);
    }

    private static void ApplyFormation(string name, GroupFormation saved)
    {
        if (saved == null || !CampaignProgress.IsFinite(saved.Spacing) || !Enum.IsDefined(typeof(FormationShape), saved.Shape))
            throw new InvalidOperationException("Invalid formation.");
        if (UnitGroupRegistry.TryGetGroup(name, out var group) && group.Formation != null
            && (group.Formation.formationShape != saved.Shape || group.Formation.formationSpacing != saved.Spacing))
            group.Formation.SetShape(saved.Shape, saved.Spacing);
    }

    private static void ApplyControl(string name, AirbaseControl saved)
    {
        if (saved?.Balance == null || !CampaignProgress.IsFinite(saved.Balance.Value))
            throw new InvalidOperationException("Missing or invalid control value.");
        if (!FactionRegistry.airbaseLookup.TryGetValue(name, out var airbase) || airbase == null || airbase.capture == null)
            throw new InvalidOperationException("No matching airbase.");
        var capturing = string.IsNullOrEmpty(saved.CapturingFaction) ? null : FactionRegistry.HqFromName(saved.CapturingFaction);
        AccessTools.PropertySetter(typeof(global::Capture), nameof(global::Capture.capturingHQ)).Invoke(airbase.capture, new object[] { capturing });
        AccessTools.PropertySetter(typeof(global::Capture), nameof(global::Capture.controlBalance))
            .Invoke(airbase.capture, new object[] { Mathf.Clamp01(saved.Balance.Value) });
    }

    /// <summary>
    /// The game captures airbases 100 times faster in the first ten seconds of a scene, to settle a fresh mission.
    /// In a loaded save that would decide every contested airbase at once.
    /// </summary>
    [HarmonyPatch(typeof(global::Capture), "CheckForCapture")]
    private static class CaptureSpeedPatch
    {
        private static void Prefix(ref float timeDelta)
        {
            if (Time.timeSinceLevelLoad < 10f && RestorePatches.StateFor(MissionManager.CurrentMission)?.World != null)
                timeDelta /= 100f;
        }
    }
}

/// <summary>An End Game outcome can wait before it ends the mission. The game keeps that wait only in memory.</summary>
internal static class PendingEndPatches
{
    private static readonly List<(Mission Mission, FactionHQ Hq, EndType Type, float Due)> Pending =
        new List<(Mission, FactionHQ, EndType, float)>();

    internal static List<WorldProgress.PendingEnd> Remaining()
    {
        var result = new List<WorldProgress.PendingEnd>();
        if (GameManager.gameResolution != GameResolution.Ongoing)
            return result;
        foreach (var end in Pending)
            if (end.Mission == MissionManager.CurrentMission && end.Hq != null && end.Due > Time.timeSinceLevelLoad)
                result.Add(new WorldProgress.PendingEnd
                {
                    Faction = end.Hq.faction.factionName,
                    Type = end.Type,
                    Seconds = end.Due - Time.timeSinceLevelLoad
                });
        return result;
    }

    internal static void Resume(WorldProgress.PendingEnd end)
    {
        var hq = FactionRegistry.HqFromName(end.Faction);
        if (hq == null || !CampaignProgress.IsFinite(end.Seconds))
            throw new InvalidOperationException("No matching faction or time.");
        float seconds = Mathf.Max(0f, end.Seconds);
        Add(hq, end.Type, seconds);
        UniTask.Delay((int)(seconds * 1000f)).ContinueWith(() => hq.DeclareEndGame(end.Type)).Forget();
    }

    private static void Add(FactionHQ hq, EndType type, float seconds)
    {
        Pending.RemoveAll(end => end.Mission != MissionManager.CurrentMission);
        Pending.Add((MissionManager.CurrentMission, hq, type, Time.timeSinceLevelLoad + seconds));
    }

    [HarmonyPatch(typeof(EndGameOutcome), nameof(EndGameOutcome.Complete))]
    private static class CompletePatch
    {
        private static void Postfix(EndGameOutcome __instance, Objective completedObjective)
        {
            CampaignProgress.Try(RestorePatches.Log, "track the pending mission end", () =>
            {
                float delay = ((ValueWrapperFloat)AccessTools.Field(typeof(EndGameOutcome), "endDelay").GetValue(__instance)).Value;
                var type = (ValueWrapperEnum<EndType>)AccessTools.Field(typeof(EndGameOutcome), "endType").GetValue(__instance);
                if (delay > 0f && completedObjective.FactionHQ != null)
                    Add(completedObjective.FactionHQ, type.Value, delay);
            });
        }
    }

    /// <summary>A countdown from before a quick load must not end the mission that was just loaded.</summary>
    [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.DeclareEndGame))]
    private static class StaleEndPatch
    {
        private static bool Prefix(FactionHQ __instance) => __instance != null;
    }
}
