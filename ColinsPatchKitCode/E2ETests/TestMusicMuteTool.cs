using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace ColinsPatchKit.ColinsPatchKitCode.E2ETests;

// Mutes the music (BGM) while a test launch is on its scratch profile, so harness runs and
// sandboxes are quiet. Scoped tightly because the game has no per-profile music setting:
// SettingsSave.VolumeBgm lives in the one global settings.save shared by every profile, so
// writing it would mute all of them. Instead this forces the value handed to
// NAudioManager.SetBgmVol — the single path every BGM change takes (boot, the settings slider) —
// to 0, and never touches SettingsSave. Moving the slider while muted still saves the new value
// for the other profiles.
//
// Only active on a test launch (any flag in TestWindowPatch's list) whose value is a profile id,
// and only while that profile is current: switching back to a real profile (RestoreProfile, or by
// hand after a sandbox) re-applies the saved volume. A normal launch is untouched, even on the
// same profile number — the mod ships on the Workshop, where another player's profile 2 is real.
[HarmonyPatch(typeof(NAudioManager), nameof(NAudioManager.SetBgmVol))]
public static class TestMusicMutePatch
{
    private static int? ScratchProfile =>
        TestWindowPatch.TryGetActiveFlag(out string? value, out _) && int.TryParse(value, out int id) ? id : null;

    private static bool Muted
    {
        get
        {
            if (ScratchProfile is not { } id)
            {
                return false; // normal launch: never even reads the profile
            }
            try
            {
                return SaveManager.Instance.CurrentProfileId == id;
            }
            catch (InvalidOperationException)
            {
                return false; // profiles not initialized yet; the switch postfix re-applies later
            }
        }
    }

    public static void Prefix(ref float volume)
    {
        if (Muted)
        {
            MainFile.Logger.Info($"test-music: muting music on scratch profile {ScratchProfile} (saved volume untouched)");
            volume = 0f;
        }
    }

    // Re-applies BGM volume through the patched setter so a profile switch mutes or unmutes at once.
    internal static void Reapply()
    {
        if (ScratchProfile != null)
        {
            NAudioManager.Instance?.SetBgmVol(SaveManager.Instance.SettingsSave.VolumeBgm);
        }
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SwitchProfileId))]
public static class TestMusicMuteProfileSwitchPatch
{
    public static void Postfix() => TestMusicMutePatch.Reapply();
}

// Also on every main-menu load: booting straight onto the scratch profile involves no switch, and
// the boot-time SetBgmVol runs before profiles are initialized (Muted can't tell yet then).
[HarmonyPatch(typeof(NMainMenu), "_Ready")]
public static class TestMusicMuteMainMenuPatch
{
    public static void Postfix() => TestMusicMutePatch.Reapply();
}
