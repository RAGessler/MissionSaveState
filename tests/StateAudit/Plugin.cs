using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using Newtonsoft.Json;
using NuclearOption.SavedMission;
using UnityEngine;

namespace StateAudit;

/// <summary>
/// Test tool, never shipped. F6 writes the simple fields of the running mission to a JSON file.
/// F7 changes everything a mission outcome can change. Compare dumps from before and after a load
/// with compare.py to find state the save misses.
/// </summary>
[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public class Plugin : BaseUnityPlugin
{
    private int dumps;
    private GameResolution resolution;

    private void Update()
    {
        if (GameManager.gameResolution != resolution)
        {
            resolution = GameManager.gameResolution;
            Logger.LogInfo($"AUDIT mission is {resolution}, {Time.timeSinceLevelLoad:F0} s after the scene loaded");
        }
        if (UnityInput.Current.GetKeyDown(KeyCode.F6)) Try("dump", Dump);
        if (UnityInput.Current.GetKeyDown(KeyCode.F7)) Mutate();
    }

    private void Try(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Logger.LogWarning($"AUDIT {what} failed: {ex}"); }
    }

    private void Dump()
    {
        var root = new SortedDictionary<string, object>(StringComparer.Ordinal);
        void Add(string key, object target) => Try(key, () => root[key] = Fields(target, 1));
        Add("Level", NetworkSceneSingleton<LevelInfo>.i);
        Add("MissionManager", NetworkSceneSingleton<MissionManager>.i);
        foreach (var hq in FactionRegistry.GetAllHQs())
            Add("HQ/" + hq.faction.factionName, hq);
        foreach (var pair in FactionRegistry.airbaseLookup)
        {
            if (pair.Value == null) continue;
            Add("Airbase/" + pair.Key, pair.Value);
            Add("AirbaseSettings/" + pair.Key, pair.Value.SavedAirbase);
            Add("Capture/" + pair.Key, pair.Value.capture);
        }
        foreach (var group in FindObjectsByType<UnitGroup>(FindObjectsSortMode.None))
        {
            Add("Group/" + group.displayName, group);
            Add("GroupFormation/" + group.displayName, group.Formation);
        }
        foreach (var unit in FindObjectsByType<Unit>(FindObjectsSortMode.None))
        {
            if (unit is Missile || string.IsNullOrEmpty(unit.UniqueName)) continue;
            string name = "Unit/" + unit.UniqueName;
            var parts = new Dictionary<string, int>();
            foreach (var component in unit.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (component == null || component.GetType().Assembly != typeof(Unit).Assembly) continue;
                string id = component.GetType().Name + ":" + component.name;
                parts.TryGetValue(id, out int n);
                parts[id] = n + 1;
                Add(name + "/" + id + (n == 0 ? "" : "#" + n), component);
            }
        }
        root["Positions"] = FindObjectsByType<Unit>(FindObjectsSortMode.None).Where(u => !(u is Missile) && !u.disabled && !string.IsNullOrEmpty(u.UniqueName))
            .GroupBy(u => u.UniqueName).ToDictionary(g => g.Key, g => $"{(g.First().NetworkHQ == null ? "none" : g.First().NetworkHQ.faction.factionName)} {Simple(g.First().transform.position.ToGlobalPosition(), 0)} x{g.Count()}");
        string path = Path.Combine(Paths.BepInExRootPath, $"audit_{++dumps}.json");
        File.WriteAllText(path, JsonConvert.SerializeObject(root, Formatting.Indented));
        Logger.LogInfo($"AUDIT wrote {root.Count} objects to {path}");
    }

    private static object Read(object target, string field) => AccessTools.Field(target.GetType(), field)?.GetValue(target);

    private static SortedDictionary<string, object> Fields(object target, int depth)
    {
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        for (var type = target.GetType(); type != null && type != typeof(MonoBehaviour) && type.Namespace != "Mirage" && type != typeof(object); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                object value;
                try { value = Simple(field.GetValue(target), depth); }
                catch (Exception ex) { value = "error " + ex.GetType().Name; }
                if (value != null) result[field.Name] = value;
            }
        return result;
    }

    private static object Simple(object value, int depth)
    {
        switch (value)
        {
            case null: return "null";
            case string _: case bool _: case Enum _: return value.ToString();
            case float f: return float.IsNaN(f) || float.IsInfinity(f) ? f.ToString() : (object)Math.Round(f, 3);
            case Vector3 v: return v.ToString("F1");
            case Vector2 v: return v.ToString("F2");
            case Quaternion q: return q.eulerAngles.ToString("F0");
            case GlobalPosition p: return new Vector3(p.x, p.y, p.z).ToString("F0");
            case PersistentID id: return UnitRegistry.TryGetUnit(id, out var found) && found != null ? found.UniqueName : id.IsValid ? "id" : "none";
            case Unit unit: return unit == null ? "null" : unit.UniqueName;
            case FactionHQ hq: return hq == null ? "null" : hq.faction.factionName;
            case Airbase airbase: return airbase == null ? "null" : airbase.SavedAirbase?.UniqueName;
            case ScriptableObject asset: return asset == null ? "null" : asset.name;
            case UnityEngine.Object _: return null;
            case Delegate _: return null;
        }
        var type = value.GetType();
        if (type.IsPrimitive) return value;
        if (value is ICollection list)
        {
            // Lists can hold each other, so stop at the depth limit.
            if (depth < 0) return list.Count;
            var items = new List<string>();
            foreach (object item in list)
            {
                if (items.Count == 40) break;
                items.Add(item == null ? "null" : Text(item, depth));
            }
            items.Sort(StringComparer.Ordinal);
            return list.Count + ": " + string.Join(" | ", items);
        }
        if (type.Name.Contains("NetworkBehaviorSyncvar") || type.IsPointer || type.Namespace == "System.Threading") return null;
        return depth >= 0 ? Fields(value, depth - 1) : null;
    }

    private static string Text(object item, int depth)
    {
        var type = item.GetType();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return Text(type.GetProperty("Key").GetValue(item), depth) + "=" + Text(type.GetProperty("Value").GetValue(item), depth);
        if (item == null) return "null";
        object simple = Simple(item, depth - 1);
        return simple is IDictionary ? JsonConvert.SerializeObject(simple) : simple?.ToString() ?? type.Name;
    }

    // One change for each thing the game's outcomes can set (NuclearOption.SavedMission.Outcomes).
    private void Mutate()
    {
        var level = NetworkSceneSingleton<LevelInfo>.i;
        Try("weather", () => { level.SetWeather(0.85f, 1f); level.SetCloudHeight(1234f, 1f); });
        Try("wind", () => { level.SetWindSpeed(13f, 1f); level.SetWindHeading(123f, 1f); level.SetWindTurbulence(0.6f); });
        int k = 0;
        foreach (var hq in FactionRegistry.GetAllHQs())
        {
            k++;
            Try("faction", () =>
            {
                hq.excessFundsThreshold = 111 + k; hq.playerJoinAllowance = 21 + k; hq.playerTaxRate = 0.31f; hq.regularIncome = 41 + k;
                hq.killReward = 1.51f; hq.excessFundsDistributePercent = 0.61f; hq.NetworkpreventDonation = true;
                hq.AIAircraftLimit = 7 + k; hq.reduceAIPerFriendlyPlayer = 2.5f; hq.addAIPerEnemyPlayer = 3.5f;
                hq.warheadsReserve = 5 + k; hq.reserveAirframes = 9 + k; hq.extraReservesPerPlayer = 4; hq.reserveVehicles = 13 + k;
                hq.NetworkignoreCargoSupply = !hq.ignoreCargoSupply;
            });
        }
        var hqs = FactionRegistry.GetAllHQs().ToArray();
        FactionHQ Other(FactionHQ hq) => hqs.First(other => other != hq);

        var bases = FactionRegistry.airbaseLookup.Values.Where(a => a != null && !a.AttachedAirbase && a.CurrentHQ != null)
            .OrderBy(a => a.SavedAirbase.UniqueName, StringComparer.Ordinal).ToArray();
        Logger.LogInfo("AUDIT airbases " + string.Join(", ", bases.Select(a => a.SavedAirbase.UniqueName)));
        if (bases.Length > 0) Try("airbase capturable", () =>
        {
            var a = bases[0]; Logger.LogInfo("AUDIT capturable flipped on " + a.SavedAirbase.UniqueName);
            a.SavedAirbase.Capturable = !a.SavedAirbase.Capturable; a.capture.SetCapturable(a.SavedAirbase.Capturable);
            a.SavedAirbase.CaptureDefense = 77f;
        });
        if (bases.Length > 1) Try("airbase disabled", () =>
        {
            var a = bases[1]; Logger.LogInfo("AUDIT disabled " + a.SavedAirbase.UniqueName);
            a.SavedAirbase.Disabled = true; a.SetDisabled(true);
        });
        if (bases.Length > 2) Try("airbase captured", () =>
        {
            var a = bases[2]; Logger.LogInfo("AUDIT captured " + a.SavedAirbase.UniqueName);
            a.capture.ForceCapture(Other(a.CurrentHQ));
        });

        var units = FindObjectsByType<Unit>(FindObjectsSortMode.None).Where(u => !u.disabled && u.NetworkHQ != null && !string.IsNullOrEmpty(u.UniqueName))
            .OrderBy(u => u.UniqueName, StringComparer.Ordinal).ToArray();
        void On<T>(string what, int skip, Action<T> action) where T : Unit
        {
            var unit = units.OfType<T>().Where(u => !(u is Aircraft a) || a.Player == null).Skip(skip).FirstOrDefault();
            Logger.LogInfo($"AUDIT {what}: {(unit == null ? "none" : unit.UniqueName)}");
            if (unit != null) Try(what, () => action(unit));
        }
        On<GroundVehicle>("vehicle skill", 0, u => u.skill = 0.123f);
        On<Ship>("ship skill", 0, u => u.skill = 0.123f);
        On<Aircraft>("aircraft skill and bravery", 0, u => { u.skill = 0.123f; u.bravery = 0.234f; });
        On<GroundVehicle>("vehicle capture values", 1, u => { u.ModifyCaptureStrength(3f); u.ModifyCaptureDefense(4f); });
        On<Building>("building capture values", 1, u => { u.ModifyCaptureStrength(3f); u.ModifyCaptureDefense(4f); });
        On<GroundVehicle>("vehicle faction", 2, u => u.NetworkHQ = Other(u.NetworkHQ));
        foreach (var loose in units.OfType<Building>().Where(b => b.GetAirbase() == null).Take(1))
            Try("building faction", () => { Logger.LogInfo("AUDIT building faction: " + loose.UniqueName); loose.NetworkHQ = Other(loose.NetworkHQ); });
        On<Container>("container faction", 0, u => u.NetworkHQ = Other(u.NetworkHQ));
        Try("containers", () =>
        {
            var moved = units.OfType<Container>().Last();
            var place = moved.transform.position;
            moved.rb.position = moved.transform.position = place + Vector3.right * 40f + Vector3.up * 0.2f;
            Logger.LogInfo("AUDIT container moved: " + moved.UniqueName);
            NetworkSceneSingleton<Spawner>.i.SpawnContainer(moved.definition.unitPrefab, (place + Vector3.up * 0.2f).ToGlobalPosition(),
                moved.transform.rotation, moved.NetworkHQ, "audit_drop");
        });
        Try("scenery", () =>
        {
            var scenery = FindObjectsByType<Scenery>(FindObjectsSortMode.None).OrderBy(u => u.UniqueName, StringComparer.Ordinal).First(u => !u.BuiltIn);
            Logger.LogInfo("AUDIT scenery destroyed: " + scenery.UniqueName);
            scenery.Networkdisabled = true;
        });
        Try("contested airbase", () =>
        {
            var a = FactionRegistry.airbaseLookup.Values.First(b => b != null && b.CurrentHQ == null && b.SavedAirbase.Capturable);
            Logger.LogInfo("AUDIT contested: " + a.SavedAirbase.UniqueName);
            a.SavedAirbase.CaptureDefense = 5000f;
            AccessTools.PropertySetter(typeof(Capture), "capturingHQ").Invoke(a.capture, new object[] { hqs[0] });
            AccessTools.PropertySetter(typeof(Capture), "controlBalance").Invoke(a.capture, new object[] { 0.5f });
        });
        Try("unit group", () =>
        {
            var members = units.OfType<GroundVehicle>().Skip(3).Take(3).ToArray();
            var group = NetworkSceneSingleton<Spawner>.i.GetOrCreateUnitGroup("audit_group", members[0].NetworkHQ);
            foreach (var member in members.Where(m => m.NetworkHQ == members[0].NetworkHQ))
            {
                group.AddFormationMember(member);
                Logger.LogInfo("AUDIT group member: " + member.UniqueName);
            }
        });
        Try("formation", () =>
        {
            if (UnitGroupRegistry.TryGetGroup("audit_group", out var group)) group.Formation.SetShape(FormationShape.Box, 33f);
        });
        Logger.LogInfo("AUDIT mutated");
    }
}
