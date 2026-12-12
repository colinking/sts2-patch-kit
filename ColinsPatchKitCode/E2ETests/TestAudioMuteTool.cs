using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace ColinsPatchKit.ColinsPatchKitCode.E2ETests;

// Mutes all game audio (music, sound effects, and ambience) while a test launch is on its scratch
// profile, so harness runs and sandboxes are quiet. Scoped tightly because the game has no
// per-profile volume: SettingsSave's volumes live in the one global settings.save shared by every
// profile, so writing them would mute all of them. Instead this forces the value handed to
// NAudioManager.SetMasterVol — the single path every master-volume change of the game's main audio
// engine takes (boot, the settings slider, mute-in-background) — to 0, and never touches
// SettingsSave. That master carries music, most effects, and ambience; some effects (attack hits,
// card deals and exhausts) instead play through NDebugAudioManager on Godot's own audio bus, whose
// master the game always sets alongside (SetMasterAudioVolume), so that is forced to 0 too. Moving a
// slider while muted still saves the new value for the other profiles.
//
// Only active on a test launch (any flag in TestWindowPatch's list) whose value is a profile id,
// and only while that profile is current: switching back to a real profile (RestoreProfile, or by
// hand after a sandbox) re-applies the saved volume. A normal launch is untouched, even on the
// same profile number — the mod ships on the Workshop, where another player's profile 2 is real.
[HarmonyPatch(typeof(NAudioManager), nameof(NAudioManager.SetMasterVol))]
public static class TestAudioMutePatch
{
    private static int? ScratchProfile =>
        TestWindowPatch.TryGetActiveFlag(out string? value, out _) && int.TryParse(value, out int id) ? id : null;

    internal static bool Muted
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
            MainFile.Logger.Info($"test-audio: muting audio on scratch profile {ScratchProfile} (saved volume untouched)");
            volume = 0f;
        }
    }

    // Re-applies the master volume through the patched setter so a profile switch mutes or unmutes
    // at once.
    internal static void Reapply()
    {
        if (ScratchProfile != null)
        {
            float volume = SaveManager.Instance.SettingsSave.VolumeMaster;
            NAudioManager.Instance?.SetMasterVol(volume);
            NDebugAudioManager.Instance?.SetMasterAudioVolume(volume);
        }
    }
}

// The Godot-bus effects' master (see TestAudioMutePatch); its log line is TestAudioMutePatch's.
[HarmonyPatch(typeof(NDebugAudioManager), nameof(NDebugAudioManager.SetMasterAudioVolume))]
public static class TestAudioMuteDebugBusPatch
{
    public static void Prefix(ref float linearVolume)
    {
        if (TestAudioMutePatch.Muted)
        {
            linearVolume = 0f;
        }
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SwitchProfileId))]
public static class TestAudioMuteProfileSwitchPatch
{
    public static void Postfix() => TestAudioMutePatch.Reapply();
}

// Also on every main-menu load: booting straight onto the scratch profile involves no switch, and
// the boot-time SetMasterVol runs before profiles are initialized (Muted can't tell yet then).
[HarmonyPatch(typeof(NMainMenu), "_Ready")]
public static class TestAudioMuteMainMenuPatch
{
    public static void Postfix() => TestAudioMutePatch.Reapply();
}
