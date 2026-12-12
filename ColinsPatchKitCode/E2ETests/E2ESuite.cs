using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using ColinsPatchKit.ColinsPatchKitCode.Patches;

namespace ColinsPatchKit.ColinsPatchKitCode.E2ETests;

// Runs every automated e2e harness back to back in ONE game boot, instead of paying a launch, a
// profile switch, and a quit per harness:
//
//   "Slay the Spire 2" --e2e-suite=<profile> [--e2e-suite-only=relicpulse,blitzmap,...]
//
// Switches to the scratch profile once, then for each step calls the harness's own RunInternal
// body (the same code its standalone --<name>-e2e flag runs), logs one
// `e2e-suite: PASS|FAIL|SKIP <step> (<seconds>s)` line, and returns to the main menu
// (NGame.ReturnToMainMenu tears the throwaway run down; the next harness's own setup abandons
// whatever run is left on the profile). Ends with an `e2e-suite: SUMMARY ...` line, restores the
// original profile, and quits. A failing step saves /tmp/e2e_suite_<step>_fail.png and the suite
// moves on; a step that exceeds its timeout aborts the rest, since it may still be driving the UI
// and would collide with the next harness.
//
// Branch-specific steps report SKIP where they can't run: the Blitz, Byrdpip/Wuppy, and Fool steps
// need the v0.113.0+ beta, and retain slots need stable v0.107.1's Well Laid Plans selection. The argument is a scratch profile id: like every run-starting harness, the suite
// abandons any run in progress on it — never pass a profile holding a real run.
[HarmonyPatch(typeof(NMainMenu), "_Ready")]
public static class E2ESuitePatch
{
    private const string Tag = "e2e-suite";

    // SkipReason returns why the step can't run on the loaded game branch, or null to run it.
    private sealed record Step(string Name, Func<SceneTree, Task> Body, Func<string?>? SkipReason = null, int TimeoutSeconds = 240);

    private static string? NeedsBeta() =>
        GameVersionHelper.CompareTo(0, 113, 0) >= 0 ? null : "needs the v0.113.0+ branch";

    private static string? NeedsRetainSelection() =>
        RetainSlotsE2EPatch.WellLaidPlansSelects ? null
            : "Well Laid Plans has no retain selection on this branch (stable v0.107.1 only)";

    // Ordered so the harnesses that run `unlock all` (random ban, elite cycle) come after the ones
    // that don't care, keeping the earlier steps on whatever unlock state the profile already has.
    private static readonly Step[] Steps =
    [
        new("relicpulse", RelicPulseE2EPatch.RunInternal),
        new("powerpulse", PowerPulseE2EPatch.RunInternal),
        new("choosecard", ChooseCardUpgradeE2EPatch.RunInternal),
        new("simplegrid", SimpleGridUpgradeE2EPatch.RunInternal),
        new("retainslots", RetainSlotsE2EPatch.RunInternal, NeedsRetainSelection),
        new("gameover-abandon", GameOverAbandonE2EPatch.RunInternal),
        new("potionrolls", PotionRollsE2EPatch.RunInternal),
        new("restoptions", RestOptionsE2EPatch.RunInternal, NeedsBeta),
        new("blitzmap", BlitzMapTooltipE2EPatch.RunInternal, NeedsBeta, TimeoutSeconds: 300),
        new("randomban-standard", tree => RandomBanE2EPatch.RunInternal(tree, blitzScreen: false)),
        new("randomban-blitz", tree => RandomBanE2EPatch.RunInternal(tree, blitzScreen: true), NeedsBeta),
        new("elitecycle", EliteCycleE2EPatch.RunInternal, NeedsBeta, TimeoutSeconds: 600),
    ];

    private static bool _started;
    private static int _originalProfileId = -1;

    public static void Postfix(NMainMenu __instance)
    {
        if (!CommandLineHelper.TryGetValue("e2e-suite", out string? profileArg)
            || string.IsNullOrEmpty(profileArg) || !int.TryParse(profileArg, out int targetProfile))
        {
            return;
        }
        SceneTree tree = __instance.GetTree();
        if (!E2EHelpers.EnsureProfile(tree, targetProfile, ref _originalProfileId, Tag))
        {
            return;
        }
        // Every ReturnToMainMenu between steps re-enters this postfix; only the first one starts.
        if (_started)
        {
            return;
        }
        _started = true;
        tree.CreateTimer(1.0).Timeout += () => TaskHelper.RunSafely(Run(tree));
    }

    private static async Task Run(SceneTree tree)
    {
        List<(string name, string outcome, double seconds)> results = new();
        try
        {
            HashSet<string>? only = CommandLineHelper.TryGetValue("e2e-suite-only", out string? list)
                && !string.IsNullOrEmpty(list)
                    ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet()
                    : null;
            if (only != null && only.Except(Steps.Select(s => s.Name)) is var unknown && unknown.Any())
            {
                MainFile.Logger.Error($"{Tag}: unknown step(s) {string.Join(", ", unknown)}; "
                    + $"known: {string.Join(", ", Steps.Select(s => s.Name))}");
            }
            foreach (Step step in Steps)
            {
                if (only != null && !only.Contains(step.Name))
                {
                    continue;
                }
                if (step.SkipReason?.Invoke() is { } reason)
                {
                    MainFile.Logger.Info($"{Tag}: SKIP {step.Name} ({reason})");
                    results.Add((step.Name, "SKIP", 0));
                    continue;
                }

                MainFile.Logger.Info($"{Tag}: START {step.Name}");
                Stopwatch watch = Stopwatch.StartNew();
                Task body = step.Body(tree);
                Task finished = await Task.WhenAny(body, Task.Delay(TimeSpan.FromSeconds(step.TimeoutSeconds)));
                double seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
                if (finished != body)
                {
                    MainFile.Logger.Error($"{Tag}: FAIL {step.Name} ({seconds}s): timed out after {step.TimeoutSeconds}s; aborting the remaining steps");
                    await E2EHelpers.Shot(tree, $"/tmp/e2e_suite_{step.Name}_fail.png", Tag);
                    results.Add((step.Name, "TIMEOUT", seconds));
                    break;
                }
                if (body.IsFaulted)
                {
                    MainFile.Logger.Error($"{Tag}: FAIL {step.Name} ({seconds}s): {body.Exception!.GetBaseException()}");
                    await E2EHelpers.Shot(tree, $"/tmp/e2e_suite_{step.Name}_fail.png", Tag);
                    results.Add((step.Name, "FAIL", seconds));
                }
                else
                {
                    MainFile.Logger.Info($"{Tag}: PASS {step.Name} ({seconds}s)");
                    results.Add((step.Name, "PASS", seconds));
                }
                await BackToMainMenu(tree);
            }
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"{Tag}: suite aborted: {e}");
        }
        finally
        {
            int passed = results.Count(r => r.outcome == "PASS");
            int ran = results.Count(r => r.outcome != "SKIP");
            MainFile.Logger.Info($"{Tag}: SUMMARY {passed}/{ran} passed"
                + $" ({string.Join(", ", results.Select(r => $"{r.name} {r.outcome}"))})"
                + $" in {Math.Round(results.Sum(r => r.seconds))}s");
            MainFile.Logger.Info($"{Tag}: complete");
            await E2EHelpers.RestoreProfile(_originalProfileId, Tag);
            await Task.Delay(500);
            tree.Quit();
        }
    }

    // Leaves whatever run or screen a step ended on. Always a full reload, even when no run is in
    // progress: a step that failed on the character select (random ban) leaves that submenu open
    // over the menu, and the next harness drives the menu's own buttons. ReturnToMainMenu cleans
    // up any run (RunManager.CleanUp nulls the state) and loads a fresh main menu scene.
    //
    // First let any run that is still starting finish entering its first room: the random-ban steps
    // pass as soon as Embark has created the run, and tearing it down mid-StartRun (CleanUp nulls the
    // state under RunManager.EnterRoomInternal) logged a vanilla "Exception starting singleplayer
    // run: NullReferenceException". Standalone harnesses never hit this — they idle 3 s in
    // RestoreProfile before quitting.
    private static async Task BackToMainMenu(SceneTree tree)
    {
        if (RunManager.Instance.DebugOnlyGetState() is { } state)
        {
            try
            {
                await WaitHelper.Until(() => RunManager.Instance.DebugOnlyGetState() != state
                    || (state.CurrentRoom != null && state.CurrentRoom.RoomType != MegaCrit.Sts2.Core.Rooms.RoomType.Unassigned),
                    default, TimeSpan.FromSeconds(30), "run start did not settle");
            }
            catch (Exception e)
            {
                MainFile.Logger.Error($"{Tag}: {e.Message}; tearing the run down anyway");
            }
            await Task.Delay(1500);
        }
        await NGame.Instance!.ReturnToMainMenu();
        await WaitHelper.Until(() => NGame.Instance?.MainMenu != null && RunManager.Instance.DebugOnlyGetState() == null,
            default, TimeSpan.FromSeconds(30), "main menu did not come back after the step");
        await Task.Delay(1000);
    }
}
