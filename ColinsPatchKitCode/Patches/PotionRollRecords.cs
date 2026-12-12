using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ColinsPatchKit.ColinsPatchKitCode.Patches;

// The recorded potion rolls of one run: the file format and the lookups the history tooltip needs.
// Deliberately free of game types so ColinsPatchKit.Tests can compile it directly (it links this
// file) and test it without a game install. PotionRollRecorder does the game-side recording.

public enum PotionRollOutcome
{
    Miss,
    Hit,
    // A relic (White Beast Statue) forced the drop, so the chance didn't decide it.
    Forced,
}

// One combat's potion roll. `Act` and `Node` index the run's map point history (the node's position
// within its act's history, not its map coordinate). `Encounter` is the combat's encounter id as the
// node's history records it (e.g. "ENCOUNTER.SLIMES_WEAK"), so a record is only ever shown on the
// fight it came from. `Chance` includes the elite bonus. `Potion` is the reward's potion id (e.g.
// "POTION.FIRE_POTION"), null on a miss or when the reward never generated its potion.
public sealed record PotionRoll(
    int Act,
    int Node,
    string? Encounter,
    double Chance,
    PotionRollOutcome Outcome,
    string? Potion);

public sealed class PotionRollFile
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public int Version { get; set; } = CurrentVersion;

    // The run's seed, a check that the file belongs to the run its name says.
    public string Seed { get; set; } = "";

    // The run's Unix start time, the same number that names its history file and its save's
    // start_time.
    public long StartTime { get; set; }

    public List<PotionRoll> Rolls { get; set; } = new();

    // The file's name in the mod's data folder. The profile keeps two profiles' runs apart.
    public static string NameFor(int profileId, long startTime)
    {
        return $"potion-rolls/{profileId}-{startTime}.json";
    }

    // Adds a roll, replacing any earlier record for the same node (a reload rolls the same fight
    // again; the latest roll wins), and keeps the list in history order.
    public void Upsert(PotionRoll roll)
    {
        Rolls.RemoveAll(r => r.Act == roll.Act && r.Node == roll.Node);
        Rolls.Add(roll);
        Rolls.Sort((a, b) => a.Act != b.Act ? a.Act.CompareTo(b.Act) : a.Node.CompareTo(b.Node));
    }

    // The record to show for a node, or null when there is none to trust: a record only counts at
    // the node it names, and only when its encounter is one of the node's recorded rooms (a restored
    // older save may have put a different fight at that position).
    public PotionRoll? Find(int act, int node, IEnumerable<string?> nodeEncounters)
    {
        PotionRoll? roll = Rolls.LastOrDefault(r => r.Act == act && r.Node == node);
        if (roll == null || roll.Encounter == null || !nodeEncounters.Contains(roll.Encounter))
        {
            return null;
        }
        return roll;
    }

    public string ToJson()
    {
        return JsonSerializer.Serialize(this, Json);
    }

    // Null when the text isn't a records file this version understands.
    public static PotionRollFile? FromJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            PotionRollFile? file = JsonSerializer.Deserialize<PotionRollFile>(text, Json);
            if (file == null || file.Version < 1 || file.Version > CurrentVersion)
            {
                return null;
            }
            file.Rolls ??= new List<PotionRoll>();
            // A null entry (a damaged file) would break every later lookup and update.
            file.Rolls.RemoveAll(r => r == null);
            return file;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Which history-tooltip potion row is the roll's reward. The tooltip lists a node's
    // PotionChoices in order, taken ones under Rewards and skipped ones under Skipped, so the
    // answer is a section and the row's position among that section's potion rows. Other potions
    // gained at the node (Alchemize, Entropic Brew, an event's guaranteed potion) are rows too; when
    // one shares the reward's id, the last match is taken, since the reward is logged when it's
    // taken or skipped on the reward screen, after anything gained during the fight. Null when no
    // row has the id: the reward is still on the reward screen, Sozu blocked it (claimed but never
    // logged), or the potion is unknown.
    public static (bool Taken, int Ordinal)? RewardPotionRow(IReadOnlyList<(string Id, bool Taken)> choices, string? potionId)
    {
        if (potionId == null)
        {
            return null;
        }
        for (int i = choices.Count - 1; i >= 0; i--)
        {
            if (choices[i].Id != potionId)
            {
                continue;
            }
            bool taken = choices[i].Taken;
            int ordinal = 0;
            for (int j = 0; j < i; j++)
            {
                if (choices[j].Taken == taken)
                {
                    ordinal++;
                }
            }
            return (taken, ordinal);
        }
        return null;
    }
}
