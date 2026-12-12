using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using ColinsPatchKit.ColinsPatchKitCode.Patches;
using GameDevConsole = MegaCrit.Sts2.Core.DevConsole.DevConsole;

namespace ColinsPatchKit.ColinsPatchKitCode.E2ETests;

// Verifies the recorded potion rolls behind past fights' potion chances (PotionRollRecorder):
//
//   "Slay the Spire 2" --potionrolls-e2e=<profile> [--moddata-fallback]
//
// Checks the mod's data folder first: on a branch with ModStorage, that the fallback writer would
// write the very same folder and that ModStorage reads a file the fallback wrote (so records
// written on a branch without ModStorage carry over once it gains it). Then starts a throwaway run
// and fights three combats, setting the potion pity to decide each roll:
//   1. gains a potion mid-fight (as Alchemize would) and misses the roll — the case that used to
//      blank every past fight's chance; its tooltip must say "No potion" and leave the gained
//      potion's row untagged;
//   2. gains a potion mid-fight and hits; only the reward's own row may carry the chance;
//   3. with White Beast Statue, a forced drop, tagged guaranteed.
// Before each reward potion is taken, the game hasn't logged it, so the tooltip must name it in a
// row of its own under Rewards. Then it quits to the menu and continues the run, and checks the
// records load from disk (the reload rebuilds the 3rd fight's rewards, which must roll the same
// potion again). Last, a 4th fight with Sozu, which blocks the reward potion without logging it:
// the row stays under Rewards while still at the fight, then moves to Skipped once past it. Logs a
// `potionrolls-e2e: PASS <assertion>` line per check, saves /tmp/potion_rolls_*.png, and deletes the
// records file it made. With --moddata-fallback the run's records go through the fallback writer.
//
// The argument is a scratch profile id. Any run already in progress on that profile is abandoned to
// start the harness run — never pass a profile holding a real run.
[HarmonyPatch(typeof(NMainMenu), "_Ready")]
public static class PotionRollsE2EPatch
{
    private const string Tag = "potionrolls-e2e";
    private const string GainedPotion = "BLOCK_POTION";

    private static bool _started;
    private static int _originalProfileId = -1;

    private enum Plan { MissWithGainedPotion, HitWithGainedPotion, Forced, SozuBlocked }

    private sealed record Fight(int Act, int Node, PotionRollOutcome Outcome, string? Potion, string? PotionTitle);

    public static void Postfix(NMainMenu __instance)
    {
        if (!CommandLineHelper.TryGetValue("potionrolls-e2e", out string? profileArg)
            || string.IsNullOrEmpty(profileArg) || !int.TryParse(profileArg, out int targetProfile))
        {
            return;
        }
        SceneTree tree = __instance.GetTree();
        if (!E2EHelpers.EnsureProfile(tree, targetProfile, ref _originalProfileId, Tag))
        {
            return;
        }
        if (_started)
        {
            return;
        }
        _started = true;
        tree.CreateTimer(1.0).Timeout += () => TaskHelper.RunSafely(Run(tree));
    }

    private static async Task Run(SceneTree tree)
    {
        try
        {
            await RunInternal(tree);
            MainFile.Logger.Info($"{Tag}: complete");
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"{Tag}: failed: {e}");
            await E2EHelpers.Shot(tree, "/tmp/potion_rolls_fail.png", Tag);
        }
        finally
        {
            await E2EHelpers.RestoreProfile(_originalProfileId, Tag);
            await Task.Delay(500);
            tree.Quit();
        }
    }

    internal static async Task RunInternal(SceneTree tree)
    {
        CancellationToken ct = CancellationToken.None;
        CheckStorage();

        RunState runState = await E2EHelpers.StartThrowawayRun(tree, Tag, ct);
        string? fileName = PotionRollRecorder.FileNameFor(runState);
        Check(fileName != null, $"the run has a records file ({fileName})");
        try
        {
            List<Fight> fights = new()
            {
                await PlayFight(tree, runState, Plan.MissWithGainedPotion, ct),
                await PlayFight(tree, runState, Plan.HitWithGainedPotion, ct),
                await PlayFight(tree, runState, Plan.Forced, ct),
            };
            CheckFile(fileName!, fights);
            for (int i = 0; i < fights.Count; i++)
            {
                CheckTooltip(tree, runState, fights[i], $"fight {i + 1}");
            }

            // Quit to the menu and continue: a fresh RunState must read the records back from disk.
            MainFile.Logger.Info($"{Tag}: quitting to the menu to continue the run");
            await NGame.Instance!.ReturnToMainMenu();
            RunState continued = await ContinueRun(tree, runState, ct);
            Check(PotionRollRecorder.FileNameFor(continued) == fileName, "the continued run finds the same records file");
            // The save predates the 3rd fight's reward roll, so the reload rolls it again.
            NRewardButton rerolled = await WaitForReward<PotionReward>(tree, ct);
            string? rerolledPotion = (rerolled.Reward as PotionReward)?.Potion?.Id.ToString();
            Check(rerolledPotion == fights[2].Potion,
                $"the reload rolled the 3rd fight's potion again ({rerolledPotion}, first {fights[2].Potion})");
            for (int i = 0; i < 2; i++)
            {
                CheckTooltip(tree, continued, fights[i], $"fight {i + 1} after continuing");
            }
            await TakePotionReward(continued, rerolled, ct);
            CheckTooltip(tree, continued, fights[2], "fight 3 after continuing");
            CheckFile(fileName!, fights);
            await E2EHelpers.Shot(tree, "/tmp/potion_rolls_continued.png", Tag);

            // Sozu: the reward potion is claimed but never logged. White Beast Statue still forces it.
            fights.Add(await PlayFight(tree, continued, Plan.SozuBlocked, ct));
            await EnterNextFight(continued, ct);
            CheckTooltip(tree, continued, fights[3], "fight 4 after leaving it", inSkipped: true);
            CheckFile(fileName!, fights);
        }
        finally
        {
            ModDataStore.Delete(fileName!);
        }
    }

    // The data folder: ModStorage's on branches that have it, and the fallback must match it.
    private static void CheckStorage()
    {
        MainFile.Logger.Info($"{Tag}: data store is {ModDataStore.Kind} at {ModDataStore.FolderPath}");
        if (ModDataStore.Kind != "ModStorage")
        {
            Check(ModDataStore.FolderPath == ModDataStore.FallbackFolderPath(), "the fallback writes its own folder");
            return;
        }
        Check(ModDataStore.FolderPath == ModDataStore.FallbackFolderPath(),
            $"the fallback's folder is ModStorage's ({ModDataStore.FallbackFolderPath()})");
        const string name = "e2e/fallback-check.json";
        string text = $"{{\"check\": \"{Guid.NewGuid()}\"}}";
        Check(ModDataStore.WriteWithFallback(name, text), "the fallback writes a file");
        Check(ModDataStore.ReadText(name) == text, "ModStorage reads the fallback's file");
        Check(ModDataStore.Delete(name) && ModDataStore.ReadText(name) == null, "ModStorage deletes it");
    }

    private static async Task<Fight> PlayFight(SceneTree tree, RunState runState, Plan plan, CancellationToken ct)
    {
        Player player = runState.Players[0];
        if (plan == Plan.Forced)
        {
            RunCommand("relic add WHITE_BEAST_STATUE");
        }
        else if (plan == Plan.SozuBlocked)
        {
            RunCommand("relic add SOZU");
        }
        CombatRoom room = await EnterNextFight(runState, ct);
        int act = runState.MapPointHistory.Count - 1;
        int node = runState.MapPointHistory[act].Count - 1;
        MainFile.Logger.Info($"{Tag}: {plan} at history {act}/{node} ({room.Encounter.Id.Entry}, {room.RoomType})");

        if (plan is Plan.MissWithGainedPotion or Plan.HitWithGainedPotion)
        {
            // A potion gained mid-fight logs a PotionChoices row exactly like a reward potion. Discard
            // it to keep belt slots free for the rewards (stable has no `drink` console command).
            RunCommand($"potion {GainedPotion}");
            await WaitHelper.Until(() => player.PotionSlots.Any(p => p?.Id.Entry == GainedPotion), ct,
                TimeSpan.FromSeconds(10), "the gained potion never reached the belt");
            await PotionCmd.Discard(player.PotionSlots.First(p => p?.Id.Entry == GainedPotion)!);
            await WaitHelper.Until(() => player.PotionSlots.All(p => p?.Id.Entry != GainedPotion), ct,
                TimeSpan.FromSeconds(10), "the gained potion was never discarded");
        }
        // Decide the roll: a chance of 0 always misses, 1 always hits. The roll adds half the elite
        // bonus on elites, so offset the pity to land on exactly 0 or 1 either way.
        float eliteBonus = room.RoomType == RoomType.Elite ? 0.125f : 0f;
        player.PlayerOdds.PotionReward.OverrideCurrentValue((plan == Plan.MissWithGainedPotion ? 0f : 1f) - eliteBonus);

        RunCommand("win");
        await WaitHelper.Until(() => CombatManager.Instance?.IsInProgress != true, ct, TimeSpan.FromSeconds(30), "combat did not end");
        MapPointHistoryEntry entry = runState.MapPointHistory[act][node];

        if (plan == Plan.MissWithGainedPotion)
        {
            await WaitForRewards(tree, ct);
            PotionRoll? miss = PotionRollRecorder.Find(runState, entry);
            Check(miss is { Outcome: PotionRollOutcome.Miss, Potion: null, Chance: 0 }, $"fight 1 recorded a miss at 0% ({miss})");
            Check(!RewardButtons(tree).Any(b => b.Reward is PotionReward), "fight 1 offers no potion");
            return new Fight(act, node, PotionRollOutcome.Miss, null, null);
        }

        NRewardButton button = await WaitForReward<PotionReward>(tree, ct);
        PotionReward reward = (PotionReward)button.Reward!;
        string potion = reward.Potion!.Id.ToString();
        string title = reward.Potion.Title.GetFormattedText();
        PotionRollOutcome expected = plan == Plan.HitWithGainedPotion ? PotionRollOutcome.Hit : PotionRollOutcome.Forced;
        PotionRoll? roll = PotionRollRecorder.Find(runState, entry);
        Check(roll != null && roll.Outcome == expected && roll.Potion == potion
                && (expected == PotionRollOutcome.Forced || roll.Chance == 1),
            $"fight recorded {expected} with the offered {potion} ({roll})");
        Fight fight = new(act, node, expected, potion, title);
        // Still on the reward screen: the game hasn't logged the potion, so the tooltip names it.
        CheckTooltip(tree, runState, fight, $"{plan} before taking its potion");
        if (plan != Plan.SozuBlocked)
        {
            await TakePotionReward(runState, button, ct);
            return fight;
        }
        int logged = PotionChoices(entry, player).Count;
        await UiHelper.Click(button);
        await WaitHelper.Until(() => reward.ClaimedPotion != null, ct, TimeSpan.FromSeconds(10), "Sozu's fight never claimed its potion");
        await Task.Delay(500);
        Check(PotionChoices(entry, player).Count == logged && player.PotionSlots.All(p => p?.Id.ToString() != potion),
            $"Sozu blocked {potion} without logging it");
        CheckTooltip(tree, runState, fight, "Sozu's fight while still at it");
        return fight;
    }

    // Travels to the next combat with rewards along the map, walking through anything else.
    private static async Task<CombatRoom> EnterNextFight(RunState runState, CancellationToken ct)
    {
        for (int step = 0; step < 12; step++)
        {
            MapPoint? current = runState.CurrentMapPoint ?? runState.Map?.StartingMapPoint;
            MapPoint next = current!.Children
                .OrderBy(p => p.PointType switch { MapPointType.Monster => 0, MapPointType.Elite => 1, _ => 2 })
                .First();
            MainFile.Logger.Info($"{Tag}: entering {next.PointType} at {next.coord}");
            _ = TaskHelper.RunSafely(RunManager.Instance.EnterMapCoord(next.coord));
            await WaitHelper.Until(() => runState.CurrentMapPoint?.coord == next.coord && runState.CurrentRoom != null
                    && runState.CurrentRoom.RoomType != RoomType.Unassigned,
                ct, TimeSpan.FromSeconds(30), $"did not enter {next.coord}");
            await Task.Delay(2500);
            if (runState.CurrentRoom is CombatRoom { Encounter.ShouldGiveRewards: true } room
                && CombatManager.Instance?.IsInProgress == true)
            {
                return room;
            }
        }
        throw new InvalidOperationException("FAILED: no fight within 12 map steps");
    }

    private static async Task TakePotionReward(RunState runState, NRewardButton button, CancellationToken ct)
    {
        Player player = runState.Players[0];
        PotionReward reward = (PotionReward)button.Reward!;
        string potion = reward.Potion!.Id.ToString();
        MapPointHistoryEntry entry = runState.CurrentMapPointHistoryEntry!;
        int before = PotionChoices(entry, player).Count;
        await UiHelper.Click(button);
        await WaitHelper.Until(() => PotionChoices(entry, player).Count > before, ct, TimeSpan.FromSeconds(10),
            $"taking {potion} logged no potion choice");
        await Task.Delay(500);
    }

    private static List<(string Id, bool Taken)> PotionChoices(MapPointHistoryEntry entry, Player player)
    {
        return entry.PlayerStats.FirstOrDefault(s => s.PlayerId == player.NetId)?.PotionChoices
            .Select(c => (c.choice.ToString(), c.wasPicked)).ToList() ?? new();
    }

    private static void CheckFile(string fileName, List<Fight> fights)
    {
        string? json = ModDataStore.ReadText(fileName);
        MainFile.Logger.Info($"{Tag}: {fileName}:\n{json}");
        PotionRollFile? file = PotionRollFile.FromJson(json);
        Check(file != null && file.Rolls.Count == fights.Count, $"{fileName} holds {fights.Count} rolls");
        foreach (Fight fight in fights)
        {
            PotionRoll? roll = file!.Rolls.FirstOrDefault(r => r.Act == fight.Act && r.Node == fight.Node);
            Check(roll != null && roll.Outcome == fight.Outcome && roll.Potion == fight.Potion,
                $"{fileName} records {fight.Outcome} ({fight.Potion}) at {fight.Act}/{fight.Node}");
        }
    }

    // Renders the node's run-history tooltip the way the map does and checks its potion lines: exactly
    // one line carries the chance, in the Rewards section (or Skipped with `inSkipped`).
    private static void CheckTooltip(SceneTree tree, RunState runState, Fight fight, string label, bool inSkipped = false)
    {
        MapPointHistoryEntry entry = runState.MapPointHistory[fight.Act][fight.Node];
        NMapPointHistoryHoverTip tip = BranchCompat.CreateMapPointHistoryHoverTip(fight.Node + 1, LocalContext.NetId!.Value, entry, runState);
        tree.Root.AddChild(tip);
        List<string> lines, section;
        try
        {
            lines = TextLines(tip.FindChildren("*", "RichTextLabel", recursive: true, owned: false).OfType<RichTextLabel>());
            Node? rows = tip.GetNodeOrNull(inSkipped ? "%SkippedRows" : "%RewardRows");
            Node? stats = tip.GetNodeOrNull(inSkipped ? "%SkippedStats" : "%RewardStats");
            section = rows != null && stats is CanvasItem { Visible: true }
                ? TextLines(rows.GetChildren().OfType<RichTextLabel>())
                : new List<string>();
        }
        finally
        {
            tree.Root.RemoveChild(tip);
            tip.QueueFree();
        }
        MainFile.Logger.Info($"{Tag}: {label} tooltip:\n  {string.Join("\n  ", lines)}");
        List<string> tagged = lines.Where(IsTagged).ToList();
        string where = inSkipped ? "Skipped" : "Rewards";
        bool inSection = tagged.Count == 1 && section.Any(IsTagged);
        switch (fight.Outcome)
        {
            case PotionRollOutcome.Miss:
                Check(inSection && tagged[0].StartsWith("No potion (0% chance)"),
                    $"{label}: one 'No potion (0% chance)' line under {where}, the gained potion untagged ({string.Join(" | ", tagged)})");
                break;
            case PotionRollOutcome.Hit:
                Check(inSection && tagged[0].EndsWith(" (100% chance)") && tagged[0].Contains(fight.PotionTitle!),
                    $"{label}: only the reward's {fight.PotionTitle} row is tagged with the chance, under {where} ({string.Join(" | ", tagged)})");
                break;
            case PotionRollOutcome.Forced:
                Check(inSection && tagged[0].EndsWith(" (guaranteed)") && tagged[0].Contains(fight.PotionTitle!),
                    $"{label}: the reward's {fight.PotionTitle} row is tagged guaranteed, under {where} ({string.Join(" | ", tagged)})");
                break;
        }
    }

    private static bool IsTagged(string line) => line.Contains("chance)") || line.Contains("(guaranteed)");

    // Labels' text as plain lines: icons dropped (their path sits between the img tags), then the
    // remaining BBCode tags.
    private static List<string> TextLines(IEnumerable<RichTextLabel> labels)
    {
        return labels
            .SelectMany(l => Regex.Replace(Regex.Replace(l.Text, @"\[img[^\]]*\].*?\[/img\]", ""), @"\[[^\]]*\]", "").Split('\n'))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
    }

    private static async Task<RunState> ContinueRun(SceneTree tree, RunState previous, CancellationToken ct)
    {
        Control mainMenu = await WaitHelper.ForNode<Control>(tree.Root, "/root/Game/RootSceneContainer/MainMenu", ct, TimeSpan.FromSeconds(30));
        NButton continueButton = await WaitHelper.ForNode<NButton>(mainMenu, "MainMenuTextButtons/ContinueButton", ct);
        await WaitHelper.Until(() => continueButton.Visible, ct, TimeSpan.FromSeconds(15), "no Continue button");
        await Task.Delay(1000);
        await UiHelper.Click(continueButton);
        RunState? continued = null;
        await WaitHelper.Until(() =>
        {
            continued = RunManager.Instance.DebugOnlyGetState();
            return continued != null && !ReferenceEquals(continued, previous) && continued.CurrentRoom != null;
        }, ct, TimeSpan.FromSeconds(60), "the run did not continue");
        await Task.Delay(2000);
        return continued!;
    }

    private static async Task WaitForRewards(SceneTree tree, CancellationToken ct)
    {
        await WaitHelper.Until(() => RewardButtons(tree).Count > 0, ct, TimeSpan.FromSeconds(30), "reward screen did not appear");
        await Task.Delay(500);
    }

    private static async Task<NRewardButton> WaitForReward<T>(SceneTree tree, CancellationToken ct) where T : Reward
    {
        NRewardButton? button = null;
        await WaitHelper.Until(() => (button = RewardButtons(tree).FirstOrDefault(b => b.Reward is T)) != null,
            ct, TimeSpan.FromSeconds(30), $"no {typeof(T).Name} on the reward screen");
        await Task.Delay(500);
        return button!;
    }

    private static List<NRewardButton> RewardButtons(SceneTree tree)
    {
        // FindChildren matches Godot class names only, not C# ones, so search with UiHelper.
        return UiHelper.FindAll<NRewardButton>(tree.Root)
            .Where(b => b.Reward != null && b.IsVisibleInTree())
            .ToList();
    }

    private static void RunCommand(string command)
    {
        CmdResult result = new GameDevConsole(shouldAllowDebugCommands: true).ProcessCommand(command);
        MainFile.Logger.Info($"{Tag}: {command} -> {result.success} {result.msg}");
        if (!result.success)
        {
            throw new InvalidOperationException($"FAILED: console '{command}': {result.msg}");
        }
    }

    private static void Check(bool ok, string description)
    {
        if (!ok)
        {
            throw new InvalidOperationException($"ASSERT FAILED: {description}");
        }
        MainFile.Logger.Info($"{Tag}: PASS {description}");
    }
}
