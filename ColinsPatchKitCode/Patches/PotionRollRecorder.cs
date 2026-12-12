using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;

namespace ColinsPatchKit.ColinsPatchKitCode.Patches;

// Records each combat's potion roll for the local player, so a past fight's history tooltip can
// show the chance it rolled at (CombatPotionChanceHistoryTooltipPatch). The pity can't be rebuilt
// from the run's history: potions gained any other way (Alchemize, Entropic Brew, events) are
// logged exactly like reward potions, so a replay can't tell which fights' rolls hit. Records live
// in one file per run in the mod's data folder (ModDataStore), named by profile and start time.
//
// Only the local player is recorded: the tooltip only ever shows your own rolls, and in co-op each
// client records its own. Blitz builds its rewards without rolling, so it records nothing.
public static class PotionRollRecorder
{
    // The records file of each live run, keyed by its RunState so a new run starts a new file.
    private static readonly ConditionalWeakTable<IRunState, RunRecords> Runs = new();

    // Reward instances whose potion hasn't been generated yet, mapped to their roll's record, so
    // the PotionReward.Populate postfix can fill in which potion it was.
    private static readonly ConditionalWeakTable<PotionReward, PotionRoll> PendingRewards = new();

    private sealed class RunRecords(string name, PotionRollFile file)
    {
        public string Name { get; } = name;
        public PotionRollFile File { get; } = file;
    }

    public readonly record struct PendingRoll(int Act, int Node, string? Encounter, double Chance, bool Forced, int RewardsBefore);

    internal static PendingRoll? BeforeRoll(ICollection<Reward> rewards, Player player, RoomType roomType)
    {
        if (!ColinsPatchKitConfig.ShowPotionChances || !LocalContext.IsMe(player))
        {
            return null;
        }
        IRunState runState = player.RunState;
        if (runState.MapPointHistory.Count == 0 || runState.CurrentMapPointHistoryEntry is not { } entry)
        {
            return null;
        }
        int act = runState.MapPointHistory.Count - 1;
        int node = runState.MapPointHistory[act].Count - 1;
        // The fight's own room is the latest one the node recorded (an event that starts a fight,
        // like Punch Off, records its event room first).
        string? encounter = entry.Rooms.LastOrDefault()?.ModelId?.ToString();
        // As PotionRewardOdds.Roll computes it: the pity plus half the elite bonus on elites.
        float chance = player.PlayerOdds.PotionReward.CurrentValue
            + (roomType == RoomType.Elite ? PotionRewardOdds.eliteBonus * 0.5f : 0f);
        bool forced = Hook.ShouldForcePotionReward(runState, player, roomType);
        return new PendingRoll(act, node, encounter, Math.Round(chance, 4), forced, rewards.Count);
    }

    internal static void AfterRoll(ICollection<Reward> rewards, Player player, PendingRoll pending)
    {
        PotionReward? reward = rewards.Count > pending.RewardsBefore ? rewards.Last() as PotionReward : null;
        PotionRollOutcome outcome = reward == null
            ? PotionRollOutcome.Miss
            : pending.Forced ? PotionRollOutcome.Forced : PotionRollOutcome.Hit;
        PotionRoll roll = new(pending.Act, pending.Node, pending.Encounter, pending.Chance, outcome, reward?.Potion?.Id.ToString());
        if (reward != null && reward.Potion == null)
        {
            PendingRewards.AddOrUpdate(reward, roll);
        }
        Save(player.RunState, roll);
    }

    internal static void AfterPopulate(PotionReward reward)
    {
        if (!PendingRewards.TryGetValue(reward, out PotionRoll? roll))
        {
            return;
        }
        PendingRewards.Remove(reward);
        if (reward.Potion != null)
        {
            Save(reward.Player.RunState, roll with { Potion = reward.Potion.Id.ToString() });
        }
    }

    // The recorded roll to show for a history entry of the live run, or null when there's none to
    // trust (see PotionRollFile.Find).
    public static PotionRoll? Find(IRunState runState, MapPointHistoryEntry entry)
    {
        if (RecordsFor(runState) is not { } records)
        {
            return null;
        }
        for (int act = 0; act < runState.MapPointHistory.Count; act++)
        {
            IReadOnlyList<MapPointHistoryEntry> nodes = runState.MapPointHistory[act];
            for (int node = 0; node < nodes.Count; node++)
            {
                if (ReferenceEquals(nodes[node], entry))
                {
                    return records.File.Find(act, node, entry.Rooms.Select(r => r.ModelId?.ToString()));
                }
            }
        }
        return null;
    }

    // The records file name of the live run, for the e2e harness.
    internal static string? FileNameFor(IRunState runState)
    {
        return RecordsFor(runState)?.Name;
    }

    private static void Save(IRunState runState, PotionRoll roll)
    {
        if (RecordsFor(runState) is not { } records)
        {
            return;
        }
        records.File.Upsert(roll);
        ModDataStore.WriteText(records.Name, records.File.ToJson());
    }

    // Loads (once per run) the run's records file, or starts an empty one. Null when the run can't
    // be identified, in which case nothing is recorded or shown rather than risk another run's file.
    private static RunRecords? RecordsFor(IRunState runState)
    {
        if (Runs.TryGetValue(runState, out RunRecords? cached))
        {
            return cached;
        }
        RunRecords? records = LoadRecords(runState);
        if (records != null)
        {
            Runs.AddOrUpdate(runState, records);
        }
        return records;
    }

    private static RunRecords? LoadRecords(IRunState runState)
    {
        try
        {
            RunManager runManager = RunManager.Instance;
            if (!ReferenceEquals(runManager.DebugOnlyGetState(), runState))
            {
                return null;
            }
            // The start time is private to RunManager; ToSave is the public way to read it (the game
            // only builds saves on singleplayer and host machines, so call it ourselves to cover
            // co-op clients too).
            long startTime = runManager.ToSave(null).StartTime;
            if (startTime <= 0)
            {
                return null;
            }
            string seed = runState.Rng.StringSeed;
            string name = PotionRollFile.NameFor(SaveManager.Instance.CurrentProfileId, startTime);
            PotionRollFile? file = PotionRollFile.FromJson(ModDataStore.ReadText(name));
            if (file == null || file.Seed != seed)
            {
                file = new PotionRollFile { Seed = seed, StartTime = startTime };
            }
            return new RunRecords(name, file);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"PotionRollRecorder: couldn't identify the run: {e.Message}");
            return null;
        }
    }
}

// RollForPotionAndAddTo is the one place combat rewards roll the potion pity, with the same shape
// on both live branches (PotionRewardOdds.Roll itself gained/lost a parameter between them).
[HarmonyPatch(typeof(RewardsSet), "RollForPotionAndAddTo")]
public static class PotionRollRecordPatch
{
    public static void Prefix(ICollection<Reward> rewards, Player player, RoomType roomType, out PotionRollRecorder.PendingRoll? __state)
    {
        __state = null;
        try
        {
            __state = PotionRollRecorder.BeforeRoll(rewards, player, roomType);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"PotionRollRecorder: failed before the roll: {e}");
        }
    }

    public static void Postfix(ICollection<Reward> rewards, Player player, PotionRollRecorder.PendingRoll? __state)
    {
        if (__state is not { } pending)
        {
            return;
        }
        try
        {
            PotionRollRecorder.AfterRoll(rewards, player, pending);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"PotionRollRecorder: failed after the roll: {e}");
        }
    }
}

// The reward's potion is only chosen when the reward set populates, after the roll.
[HarmonyPatch(typeof(PotionReward), nameof(PotionReward.Populate))]
public static class PotionRollPopulatePatch
{
    public static void Postfix(PotionReward __instance)
    {
        try
        {
            PotionRollRecorder.AfterPopulate(__instance);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"PotionRollRecorder: failed to record the reward potion: {e}");
        }
    }
}
