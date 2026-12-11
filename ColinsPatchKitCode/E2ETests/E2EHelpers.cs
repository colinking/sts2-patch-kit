using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace ColinsPatchKit.ColinsPatchKitCode.E2ETests;

// Shared plumbing for the launch-flag e2e harnesses: scratch-profile switching
// and driving the main menu into a throwaway singleplayer run.
internal static class E2EHelpers
{
    // Handles the scratch-profile switch dance from a NMainMenu._Ready postfix.
    // Returns true once the menu is running on the target profile; otherwise
    // requests the switch (at most once, tracked via originalProfileId) and
    // returns false — the menu reload re-enters the caller's postfix.
    public static bool EnsureProfile(SceneTree tree, int targetProfile, ref int originalProfileId, string tag)
    {
        if (SaveManager.Instance.CurrentProfileId == targetProfile)
        {
            // Booted straight onto the scratch profile: the game saves the last-used profile, so a
            // previous test launch that was killed before RestoreProfile left it here. Recover the
            // real profile it recorded, so this run still switches back at the end.
            if (originalProfileId < 0 && ReadReturnProfile() is { } pending && pending != targetProfile)
            {
                originalProfileId = pending;
                MainFile.Logger.Info($"{tag}: booted on scratch profile {targetProfile} (an earlier test launch "
                    + $"didn't switch back); will return to profile {pending}");
            }
            return true;
        }
        if (originalProfileId >= 0)
        {
            return false;
        }
        originalProfileId = SaveManager.Instance.CurrentProfileId;
        int from = originalProfileId;
        WriteReturnProfile(from);
        tree.CreateTimer(1.0).Timeout += () =>
        {
            MainFile.Logger.Info($"{tag}: switching profile {from} -> {targetProfile}");
            SaveManager.Instance.SwitchProfileId(targetProfile);
            SaveManager.Instance.InitPrefsData();
            SaveManager.Instance.InitProgressData();
            NGame.Instance!.ReloadMainMenu();
        };
        return false;
    }

    // Switches back to the profile the harness started on. Waits first: the game records a fight's stats (wins,
    // kills) into the CURRENT profile's progress.save a moment after combat ends, so switching right after a kill
    // writes the throwaway fight into the real profile. --relicpulse-e2e did that to profile 1 on 2026-10-23 (+1
    // win, +2 kills). Saves are Steam Cloud authoritative, so that can't be undone by editing files afterwards.
    public static async Task RestoreProfile(int originalProfileId, string tag)
    {
        if (originalProfileId < 0)
        {
            return;
        }
        await Task.Delay(3000);
        MainFile.Logger.Info($"{tag}: switching back to profile {originalProfileId}");
        SaveManager.Instance.SwitchProfileId(originalProfileId);
        SaveManager.Instance.InitPrefsData();
        SaveManager.Instance.InitProgressData();
        ClearReturnProfile();
    }

    // The real profile a test launch switched away from, kept on disk until RestoreProfile switches
    // back, so a launch killed in between (a timeout, a manual kill) doesn't strand the game on the
    // scratch profile: the next test launch reads it in EnsureProfile. Plain file in the game's user
    // data dir (not a save, so Steam Cloud never syncs it).
    private static string ReturnProfilePath =>
        System.IO.Path.Combine(OS.GetUserDataDir(), "colinspatchkit-e2e-return-profile.txt");

    private static int? ReadReturnProfile()
    {
        try
        {
            return System.IO.File.Exists(ReturnProfilePath)
                && int.TryParse(System.IO.File.ReadAllText(ReturnProfilePath).Trim(), out int id) ? id : null;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"e2e: could not read {ReturnProfilePath}: {e.Message}");
            return null;
        }
    }

    private static void WriteReturnProfile(int profileId)
    {
        try
        {
            System.IO.File.WriteAllText(ReturnProfilePath, profileId.ToString());
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"e2e: could not write {ReturnProfilePath}: {e.Message}");
        }
    }

    private static void ClearReturnProfile()
    {
        try
        {
            System.IO.File.Delete(ReturnProfilePath);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"e2e: could not delete {ReturnProfilePath}: {e.Message}");
        }
    }

    // Waits for the main menu with FTUEs off, abandoning any leftover test run on the current
    // (scratch) profile so a fresh run can start. Returns the main menu node.
    public static async Task<Control> PrepareMainMenu(SceneTree tree, string tag, CancellationToken ct)
    {
        SaveManager.Instance.SetFtuesEnabled(enabled: false);
        Control mainMenu = await WaitHelper.ForNode<Control>(tree.Root, "/root/Game/RootSceneContainer/MainMenu", ct, TimeSpan.FromSeconds(30));

        NButton? abandon = mainMenu.GetNodeOrNull<NButton>("MainMenuTextButtons/AbandonRunButton");
        if (abandon != null && abandon.Visible)
        {
            MainFile.Logger.Info($"{tag}: abandoning leftover test run on the scratch profile");
            await UiHelper.Click(abandon);
            await WaitHelper.Until(() => NModalContainer.Instance?.OpenModal != null,
                ct, TimeSpan.FromSeconds(15), "abandon confirmation did not appear");
            Node modal = (Node)NModalContainer.Instance!.OpenModal!;
            await UiHelper.Click(modal.GetNode<NButton>("VerticalPopup/YesButton"));
            await WaitHelper.Until(() => NModalContainer.Instance.OpenModal == null,
                ct, TimeSpan.FromSeconds(15), "abandon confirmation did not close");
        }

        return mainMenu;
    }

    // Abandons any leftover test run on the current (scratch) profile, then
    // clicks through the main menu and character select into a fresh
    // singleplayer run. Returns once a room is assigned and settled.
    // preferredCharacterId (a SCREAMING_SNAKE model id entry, e.g. "IRONCLAD") selects that
    // character when it is unlocked; null keeps the default of the first unlocked character.
    public static async Task<RunState> StartThrowawayRun(SceneTree tree, string tag, CancellationToken ct,
        string? preferredCharacterId = null)
    {
        Control mainMenu = await PrepareMainMenu(tree, tag, ct);

        MainFile.Logger.Info($"{tag}: starting run");
        await UiHelper.Click(mainMenu.GetNode<NButton>("MainMenuTextButtons/SingleplayerButton"));
        Control? charSelect = null;
        NButton? standardButton = null;
        await WaitHelper.Until(() =>
        {
            charSelect = mainMenu.GetNodeOrNull<Control>("Submenus/CharacterSelectScreen");
            // v0.113.0 nested it under a ButtonContainer and marked it unique (%StandardButton).
            Control? submenu = mainMenu.GetNodeOrNull<Control>("Submenus/SingleplayerSubmenu");
            standardButton = submenu?.GetNodeOrNull<NButton>("%StandardButton")
                ?? submenu?.GetNodeOrNull<NButton>("StandardButton");
            return (charSelect?.Visible ?? false) || (standardButton?.Visible ?? false);
        }, ct, TimeSpan.FromSeconds(15), "no singleplayer submenu or character select");
        if ((standardButton?.Visible ?? false) && !(charSelect?.Visible ?? false))
        {
            await UiHelper.Click(standardButton!);
            await WaitHelper.Until(() => mainMenu.GetNodeOrNull<Control>("Submenus/CharacterSelectScreen")?.Visible ?? false,
                ct, TimeSpan.FromSeconds(15), "character select did not appear");
            charSelect = mainMenu.GetNode<Control>("Submenus/CharacterSelectScreen");
        }

        Node buttonContainer = charSelect!.GetNode("CharSelectButtons/ButtonContainer");
        List<NCharacterSelectButton> characters = UiHelper.FindAll<NCharacterSelectButton>(buttonContainer);
        foreach (NCharacterSelectButton button in characters)
        {
            button.UnlockIfPossible();
        }
        NCharacterSelectButton chosen =
            (preferredCharacterId != null
                ? characters.FirstOrDefault(b => !b.IsLocked && b.Character.Id.Entry == preferredCharacterId)
                : null)
            ?? characters.First(b => !b.IsLocked && !b.IsRandom && b.Visible);
        if (preferredCharacterId != null && chosen.Character.Id.Entry != preferredCharacterId)
        {
            MainFile.Logger.Info($"{tag}: '{preferredCharacterId}' not available, falling back to {chosen.Character.Id.Entry}");
        }
        MainFile.Logger.Info($"{tag}: selecting {chosen.Character.Id}");
        chosen.Select();
        await Task.Delay(200);
        await UiHelper.Click(await WaitHelper.ForNode<NButton>(mainMenu, "Submenus/CharacterSelectScreen/ConfirmButton", ct));

        await WaitHelper.Until(() => RunManager.Instance.DebugOnlyGetState() != null, ct, TimeSpan.FromSeconds(60), "run did not start");
        RunState runState = RunManager.Instance.DebugOnlyGetState()!;
        await WaitHelper.Until(() => runState.CurrentRoom != null && runState.CurrentRoom.RoomType != RoomType.Unassigned,
            ct, TimeSpan.FromSeconds(30), "no room assigned");
        await Task.Delay(1500);
        return runState;
    }

    public static async Task Shot(SceneTree tree, string path, string tag)
    {
        await Task.Delay(100);
        Image image = tree.Root.GetTexture().GetImage();
        Error err = image.SavePng(path);
        MainFile.Logger.Info($"{tag}: shot '{path}' ({err})");
    }
}
