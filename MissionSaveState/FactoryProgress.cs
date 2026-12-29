using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MissionSaveState;

internal sealed class FactoryProgress
{
    private const string Warheads = "Nuclear Warhead";

    public string Name { get; set; }
    public bool? Map { get; set; }
    // Empty when the factory produces nothing. Older sidecars left those factories out.
    public string Product { get; set; }
    public float? Interval { get; set; }
    public float? RemainingSeconds { get; set; }

    private static readonly System.Reflection.FieldInfo IsProducing = AccessTools.DeclaredField(typeof(Factory), "isProducing");
    private static readonly System.Reflection.FieldInfo Production = AccessTools.DeclaredField(typeof(Factory), "cumulatedProduction");

    private sealed class ScheduledFactory
    {
        internal Factory Factory;
        internal string Product;
        internal float[] Deadlines;
        internal int Index;
        internal (bool Map, string Name) Key;
    }

    private static List<ScheduledFactory> ReadSchedule(ManualLogSource log)
    {
        var result = new List<ScheduledFactory>();
        var runner = AccessTools.Field(typeof(SlowUpdateExtensions), "runner").GetValue(null);
        if (runner == null)
            return result;

        Type runnerType = runner.GetType();
        var calls = (Array)AccessTools.Field(runnerType, "calls").GetValue(runner);
        var deadlines = (float[])AccessTools.Field(runnerType, "nextInvokeTime").GetValue(runner);
        int count = (int)AccessTools.Field(runnerType, "count").GetValue(runner);
        Type callType = calls.GetType().GetElementType();
        var actionField = AccessTools.Field(callType, "Action");
        var cancellationField = AccessTools.Field(callType, "Cancellation");
        for (int i = 0; i < count; i++)
        {
            int index = i;
            CampaignProgress.Try(log, $"inspect schedule slot {index}", () =>
            {
                var call = calls.GetValue(index);
                var action = (Action)actionField.GetValue(call);
                if (!(action?.Target is Factory factory) || factory == null
                    || action.Method.Name != "Produce"
                    || !(factory.attachedUnit is Building building) || building == null
                    || ((CancellationToken)cancellationField.GetValue(call)).IsCancellationRequested)
                    return;
                bool producing = (bool)IsProducing.GetValue(factory) && factory.factoryType != Factory.FactoryType.None;
                string product = !producing ? "" : factory.ProductionUnit?.jsonKey
                    ?? (factory.factoryType == Factory.FactoryType.Nukes ? Warheads : null);
                result.Add(new ScheduledFactory { Factory = factory, Product = product,
                    Key = (building.BuiltIn, SaveState.BuildingName(building)),
                    Deadlines = deadlines, Index = index });
            });
        }
        return result;
    }

    internal static void Capture(List<FactoryProgress> saved, ManualLogSource log)
    {
        foreach (var group in ReadSchedule(log).GroupBy(entry => entry.Key))
        {
            CampaignProgress.Try(log, $"capture factory '{group.Key.Name}'", () =>
            {
                var entry = group.Single();
                if (string.IsNullOrEmpty(group.Key.Name) || entry.Product == null)
                    throw new InvalidOperationException("Factory name or product is missing.");
                if (entry.Product.Length == 0)
                {
                    saved.Add(new FactoryProgress
                    {
                        Map = group.Key.Map, Name = group.Key.Name, Product = "",
                        Interval = entry.Factory.ProductionInterval
                    });
                    return;
                }
                // Produce accumulates one unit of progress each second.
                float progress = (float)Production.GetValue(entry.Factory);
                float ticksAfterNext = Math.Max(0f, Mathf.Ceil(entry.Factory.ProductionInterval - progress) - 1f);
                float remaining = Math.Max(0f, entry.Deadlines[entry.Index] - Time.timeSinceLevelLoad) + ticksAfterNext;
                if (!CampaignProgress.IsFinite(remaining))
                    throw new InvalidOperationException("The production deadline is invalid.");
                saved.Add(new FactoryProgress
                {
                    Map = group.Key.Map, Name = group.Key.Name, Product = entry.Product,
                    Interval = entry.Factory.ProductionInterval, RemainingSeconds = Math.Max(0f, remaining)
                });
            });
        }
    }

    internal static int Restore(List<FactoryProgress> saved, MissionManager manager, ManualLogSource log)
    {
        if (saved == null || saved.Count == 0)
            return 0;
        var schedule = ReadSchedule(log).ToLookup(entry => entry.Key);
        int restored = 0;
        foreach (var item in saved)
        {
            CampaignProgress.Try(log, $"restore factory '{item?.Name}'", () =>
            {
                bool stopped = item?.Product?.Length == 0;
                if (item?.Map == null || string.IsNullOrEmpty(item.Name) || (!stopped && !item.RemainingSeconds.HasValue))
                    throw new InvalidOperationException("Factory name or remaining time is missing.");
                var matches = schedule[(item.Map.Value, item.Name)].ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException("No unique matching production callback.");
                var entry = matches[0];
                float remaining = stopped ? 0f : item.RemainingSeconds.Value;
                float interval = item.Interval ?? entry.Factory.ProductionInterval;
                // The game accepts any interval on a factory that produces nothing, including 0.
                if (!CampaignProgress.IsFinite(remaining) || remaining < 0f
                    || !CampaignProgress.IsFinite(interval) || (!stopped && interval <= 0f))
                    throw new InvalidOperationException("Invalid remaining time or production interval.");

                // The factory spawns with the mission's starting settings. Outcomes that changed them
                // are complete and do not run again, so put back what they had set.
                if (item.Product != null && item.Product != entry.Product)
                {
                    if (!stopped && item.Product != Warheads && !Encyclopedia.Lookup.ContainsKey(item.Product))
                        throw new InvalidOperationException($"Unknown product '{item.Product}'.");
                    entry.Factory.ChangeProductionType(item.Product);
                }
                if (interval != entry.Factory.ProductionInterval)
                    entry.Factory.ChangeProductionTime(interval);
                if (stopped)
                    return;

                float ticksAfterNext = Mathf.Clamp(Mathf.Ceil(remaining) - 1f, 0f, Mathf.Ceil(interval) - 1f);
                Production.SetValue(entry.Factory, Mathf.Ceil(interval) - 1f - ticksAfterNext);
                entry.Deadlines[entry.Index] = Time.timeSinceLevelLoad + (remaining - ticksAfterNext);
                restored++;
                CampaignProgress.ApplyFloat(log, $"{item.Name} factory display clock",
                    manager.MissionTime + remaining - interval,
                    value => entry.Factory.NetworklastProductionTime = value);
            });
        }
        return restored;
    }
}
