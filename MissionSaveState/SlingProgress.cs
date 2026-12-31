using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MissionSaveState;

/// <summary>
/// A load hanging from an aircraft's sling hook. The load is exported like any other unit, this ties the two together again.
/// </summary>
internal sealed class SlingProgress
{
    public string Load { get; set; }
    public float? LineLength { get; set; }
    // Seen from the aircraft, which may spawn later than the load and in a slightly different place.
    public GlobalPosition? Position { get; set; }
    public SavedRotation Rotation { get; set; }

    private const float GiveUpSeconds = 60f;
    private static readonly System.Reflection.FieldInfo LineLengthField = AccessTools.Field(typeof(SlingloadHook), "lineLength");
    private float? giveUpAt;
    private Unit held;

    internal static Dictionary<string, SlingProgress> Capture(Func<Unit, string> nameOf, ManualLogSource log)
    {
        var result = new Dictionary<string, SlingProgress>(StringComparer.Ordinal);
        foreach (var aircraft in UnitRegistry.allAircraft)
        {
            if (aircraft == null || aircraft.disabled)
                continue;
            CampaignProgress.Try(log, $"capture sling load of '{aircraft.UniqueName}'", () =>
            {
                var hook = HookOf(aircraft);
                var load = hook == null || hook.deployState != SlingloadHook.DeployState.Connected ? null : hook.GetSuspendedUnit();
                if (load == null || load.disabled || !(load is GroundVehicle || load is Container))
                    return;
                string name = nameOf(aircraft);
                string loadName = nameOf(load);
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(loadName))
                    return;
                result[name] = new SlingProgress
                {
                    Load = loadName,
                    LineLength = hook.GetLineLength(),
                    Position = new GlobalPosition(Quaternion.Inverse(aircraft.transform.rotation)
                        * (load.transform.position - aircraft.transform.position)),
                    Rotation = SavedRotation.From(Quaternion.Inverse(aircraft.transform.rotation) * load.transform.rotation)
                };
            });
        }
        return result;
    }

    private static SlingloadHook HookOf(Aircraft aircraft) =>
        aircraft.weaponStations.SelectMany(station => station.Weapons).OfType<SlingloadHook>().FirstOrDefault(hook => hook != null);

    /// <summary>Runs every frame until each load hangs again or has been let go.</summary>
    internal static void Update(Dictionary<string, SlingProgress> slings, ManualLogSource log)
    {
        foreach (var entry in slings.ToList())
        {
            bool done = true;
            CampaignProgress.Try(log, $"restore sling load of '{entry.Key}'", () => done = entry.Value == null || entry.Value.TryAttach(entry.Key, log));
            if (!done)
                continue;
            slings.Remove(entry.Key);
            entry.Value?.LetGo();
        }
    }

    private bool TryAttach(string name, ManualLogSource log)
    {
        if (held == null && !string.IsNullOrEmpty(Load) && UnitRegistry.TryGetUnit(Load, out var unit) && unit != null
            && !unit.disabled && unit.rb != null)
            Hold(unit);

        giveUpAt ??= Time.realtimeSinceStartup + GiveUpSeconds;
        if (held != null && UnitRegistry.TryGetUnit(name, out var carrier) && carrier is Aircraft aircraft && aircraft != null
            && !aircraft.disabled && aircraft.LocalSim && aircraft.rb != null && HookOf(aircraft) is SlingloadHook hook)
        {
            Attach(aircraft, hook);
            log.LogInfo($"Restored sling load '{Load}' on '{name}'.");
            return true;
        }
        if (Time.realtimeSinceStartup < giveUpAt.Value)
            return false;
        log.LogWarning($"Sidecar could not hang '{Load}' on '{name}' again: the aircraft, its hook or the load is missing.");
        return true;
    }

    /// <summary>The load can spawn before its aircraft, so keep it from falling until then.</summary>
    private void Hold(Unit unit)
    {
        held = unit;
        // The game gives a container that spawns in the air a parachute.
        foreach (var chutes in unit.GetComponentsInChildren<CargoDeploymentSystem>())
            UnityEngine.Object.DestroyImmediate(chutes.gameObject);
        unit.rb.isKinematic = true;
    }

    private void LetGo()
    {
        if (held != null && held.rb != null)
            held.rb.isKinematic = false;
        held = null;
    }

    private void Attach(Aircraft aircraft, SlingloadHook hook)
    {
        if (!Position.HasValue || Rotation == null || !LineLength.HasValue || !CampaignProgress.IsFinite(LineLength.Value))
            throw new InvalidOperationException("The saved sling load is incomplete.");
        var load = held;
        var facing = aircraft.transform.rotation;
        var position = aircraft.transform.position + facing * UnitContinuity.CheckedVector(Position.Value);
        var rotation = facing * Rotation.ToQuaternion();
        LetGo();
        load.transform.SetPositionAndRotation(position, rotation);
        load.rb.position = position;
        load.rb.rotation = rotation;
        load.rb.linearVelocity = aircraft.rb.linearVelocity;
        load.rb.angularVelocity = Vector3.zero;
        Physics.SyncTransforms();
        aircraft.SetSlingLoadAttachment(load, SlingloadHook.DeployState.Connected);
        // The game starts from the distance to the load and pays the line out from there. Continue where it was.
        LineLengthField.SetValue(hook, Mathf.Clamp(LineLength.Value, 0f, hook.GetLineMaxLength()));
    }
}
