using ColinsPatchKit.ColinsPatchKitCode.Patches;
using Xunit;

namespace ColinsPatchKit.Tests;

// The recorded-potion-rolls file (PotionRollRecords.cs, linked in from the mod): its JSON shape,
// which record a node trusts, and which history row a record labels.
public class PotionRollRecordsTests
{
    private static PotionRollFile SampleFile()
    {
        PotionRollFile file = new() { Seed = "4XQ2M7KD9PLA", StartTime = 1797000000 };
        file.Upsert(new PotionRoll(0, 1, "ENCOUNTER.SLIMES_WEAK", 0.4, PotionRollOutcome.Miss, null));
        file.Upsert(new PotionRoll(0, 2, "ENCOUNTER.NIBBITS_WEAK", 0.5, PotionRollOutcome.Hit, "POTION.FIRE_POTION"));
        file.Upsert(new PotionRoll(0, 5, "ENCOUNTER.SLIMES_NORMAL", 1.0, PotionRollOutcome.Forced, "POTION.ENERGY_POTION"));
        return file;
    }

    [Fact]
    public void RoundTripsThroughJson()
    {
        PotionRollFile file = SampleFile();
        PotionRollFile? read = PotionRollFile.FromJson(file.ToJson());
        Assert.NotNull(read);
        Assert.Equal(file.Seed, read!.Seed);
        Assert.Equal(file.StartTime, read.StartTime);
        Assert.Equal(file.Rolls, read.Rolls);
    }

    [Fact]
    public void WritesTheDocumentedShape()
    {
        string json = SampleFile().ToJson();
        Assert.Contains("\"version\": 1", json);
        Assert.Contains("\"seed\": \"4XQ2M7KD9PLA\"", json);
        Assert.Contains("\"startTime\": 1797000000", json);
        Assert.Contains("\"encounter\": \"ENCOUNTER.NIBBITS_WEAK\"", json);
        Assert.Contains("\"outcome\": \"miss\"", json);
        Assert.Contains("\"outcome\": \"forced\"", json);
        Assert.Contains("\"potion\": null", json);
        Assert.Contains("\"chance\": 0.4,", json);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"version\": 2, \"seed\": \"X\", \"startTime\": 1, \"rolls\": []}")]
    [InlineData("{\"version\": 0, \"seed\": \"X\", \"startTime\": 1, \"rolls\": []}")]
    public void RejectsUnreadableFiles(string? text)
    {
        Assert.Null(PotionRollFile.FromJson(text));
    }

    [Fact]
    public void ToleratesAMissingRollsList()
    {
        PotionRollFile? file = PotionRollFile.FromJson("{\"version\": 1, \"seed\": \"X\", \"startTime\": 1}");
        Assert.NotNull(file);
        Assert.Empty(file!.Rolls);
    }

    [Fact]
    public void DropsNullRolls()
    {
        PotionRollFile? file = PotionRollFile.FromJson("{\"version\": 1, \"seed\": \"X\", \"startTime\": 1, \"rolls\": [null]}");
        Assert.NotNull(file);
        Assert.Empty(file!.Rolls);
        file.Upsert(new PotionRoll(0, 1, "ENCOUNTER.A", 0.4, PotionRollOutcome.Miss, null));
        Assert.Single(file.Rolls);
    }

    [Fact]
    public void LatestRollForANodeWins()
    {
        PotionRollFile file = SampleFile();
        file.Upsert(new PotionRoll(0, 2, "ENCOUNTER.NIBBITS_WEAK", 0.5, PotionRollOutcome.Hit, "POTION.BLOCK_POTION"));
        Assert.Equal(3, file.Rolls.Count);
        Assert.Equal("POTION.BLOCK_POTION", file.Find(0, 2, new[] { "ENCOUNTER.NIBBITS_WEAK" })!.Potion);
    }

    [Fact]
    public void KeepsRollsInHistoryOrder()
    {
        PotionRollFile file = SampleFile();
        file.Upsert(new PotionRoll(1, 0, "ENCOUNTER.A", 0.4, PotionRollOutcome.Miss, null));
        file.Upsert(new PotionRoll(0, 3, "ENCOUNTER.B", 0.4, PotionRollOutcome.Miss, null));
        Assert.Equal(new[] { (0, 1), (0, 2), (0, 3), (0, 5), (1, 0) }, file.Rolls.Select(r => (r.Act, r.Node)));
    }

    [Fact]
    public void FindsARecordOnlyAtItsOwnFight()
    {
        PotionRollFile file = SampleFile();
        Assert.NotNull(file.Find(0, 2, new[] { "ENCOUNTER.NIBBITS_WEAK" }));
        // An event that starts a fight records its event room too.
        Assert.NotNull(file.Find(0, 2, new[] { "EVENT.PUNCH_OFF", "ENCOUNTER.NIBBITS_WEAK" }));
        // A restored older save put another fight at this position.
        Assert.Null(file.Find(0, 2, new[] { "ENCOUNTER.SLIMES_WEAK" }));
        Assert.Null(file.Find(0, 2, new string?[] { null }));
        Assert.Null(file.Find(0, 3, new[] { "ENCOUNTER.NIBBITS_WEAK" }));
        Assert.Null(file.Find(1, 2, new[] { "ENCOUNTER.NIBBITS_WEAK" }));
    }

    [Fact]
    public void NamesFilesByProfileAndStartTime()
    {
        string name = PotionRollFile.NameFor(2, 1797000000);
        Assert.Equal("potion-rolls/2-1797000000.json", name);
        // ModStorage refuses names over 72 characters.
        Assert.True(PotionRollFile.NameFor(int.MaxValue, long.MaxValue).Length <= 72);
    }

    [Fact]
    public void LabelsTheOnlyPotionRow()
    {
        var choices = new[] { ("POTION.FIRE_POTION", true) };
        Assert.Equal((true, 0), PotionRollFile.RewardPotionRow(choices, "POTION.FIRE_POTION"));
    }

    [Fact]
    public void LabelsASkippedReward()
    {
        var choices = new[] { ("POTION.BLOCK_POTION", true), ("POTION.FIRE_POTION", false) };
        Assert.Equal((false, 0), PotionRollFile.RewardPotionRow(choices, "POTION.FIRE_POTION"));
    }

    [Fact]
    public void SkipsPotionsGainedDuringTheFight()
    {
        // Alchemize made two potions in the fight; the reward came last.
        var choices = new[] { ("POTION.BLOCK_POTION", true), ("POTION.SWIFT_POTION", true), ("POTION.FIRE_POTION", true) };
        Assert.Equal((true, 2), PotionRollFile.RewardPotionRow(choices, "POTION.FIRE_POTION"));
    }

    [Fact]
    public void TakesTheLastRowWhenIdsRepeat()
    {
        var choices = new[] { ("POTION.FIRE_POTION", true), ("POTION.BLOCK_POTION", false), ("POTION.FIRE_POTION", true) };
        Assert.Equal((true, 1), PotionRollFile.RewardPotionRow(choices, "POTION.FIRE_POTION"));
    }

    [Fact]
    public void FindsNoRowWithoutAMatch()
    {
        var choices = new[] { ("POTION.BLOCK_POTION", true) };
        Assert.Null(PotionRollFile.RewardPotionRow(choices, "POTION.FIRE_POTION"));
        Assert.Null(PotionRollFile.RewardPotionRow(choices, null));
        Assert.Null(PotionRollFile.RewardPotionRow(Array.Empty<(string, bool)>(), "POTION.FIRE_POTION"));
    }
}
