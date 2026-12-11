using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Modifiers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.addons.mega_text;

namespace ColinsPatchKit.ColinsPatchKitCode.Patches;

// Adds a quality-of-life info tooltip to upcoming (not-yet-visited) map nodes, summarising what
// each room type is worth. Everything shown is wiki-level information a diligent player could
// already derive (probability distributions, gold/price ranges, heal amount) — never the actual
// pre-rolled outcome of a specific node. The "?"-room distribution and potion chance are read
// live, since both drift purely from outcomes the player has already seen.
//
// Values account for the player's current relics by going through the game's own reward hooks
// where they're side-effect free: gold via Hook.ModifyGoldGained (e.g. Bowler Hat / Ectoplasm),
// forced potions via Hook.ShouldForcePotionReward (White Beast Statue), and empty chests via
// Hook.ShouldGenerateTreasure (Silver Crucible). Reward-count relics that the hooks can't be
// queried for without generating rewards (which would consume run RNG) are handled explicitly:
// White Star, Black Star and Prayer Wheel.
//
// Coexists with CurrentNodeTooltipPatch, which owns the current/traveled nodes' room-history
// tooltip; this patch only fires on upcoming, still-reachable nodes, and exposes helpers so the
// current-node tooltip can show the live potion chance mid-combat.
[HarmonyPatch(typeof(NMapPoint), "OnFocus")]
public static class MapNodeInfoTooltipPatch
{
    // Headers reuse the game's map legend loc keys so they read exactly like the legend
    // ("Enemy", "Elite", "Merchant", ...).
    private const string LocTable = "map";

    // Gold amounts are tinted with the game's gold color (StsColors.gold) via BBCode, matching the
    // vanilla convention for gold numbers. The Description hover-tip label renders BBCode.
    private const string GoldColorHex = "EFC851";

    // Disabled light-gray (StsColors.lightGray) for merchant prices the player can't afford.
    private const string DisabledColorHex = "BFBFBF";

    // Red for "missing reward" lines (the "No potion" history line and the Silver Crucible empty
    // chest), plus the potion reward icon (full path for rendering, bare filename for matching an
    // existing potion row).
    private const string MissingRewardColorHex = "FF5555";
    private const string PotionIconPath = "res://images/packed/sprite_fonts/potion_icon.png";
    private const string PotionIconMarker = "potion_icon.png";

    // The currently-hovered Unknown/Monster/Elite node, tracked so MapNodeInfoModifierPatch can
    // rebuild its tooltip (to add/remove the possible-events / possible-enemies list) when Cmd/Ctrl
    // is pressed or released. The anchor is the hovered control: an NMapPoint on the map screen, or
    // Blitz's top-bar map point (BlitzTopBarMapPointTooltipPatch), each with its own tip placement.
    private static Control? _hoveredExpandable;
    private static MapPoint? _hoveredMapPoint;
    private static IRunState? _hoveredRunState;
    private static Player? _hoveredPlayer;
    private static Action<Control, NHoverTipSet>? _hoveredPlace;
    private static bool _expandedShown;

    // Cached reflection handles for the protected ActModel._rooms field (generated room pools)
    // and NumberOfWeakEncounters property (how many opening combats use the easy pool).
    private static FieldInfo? _roomsField;
    private static PropertyInfo? _weakCountProp;

    public static void Postfix(NMapPoint __instance, IRunState ____runState, NMapScreen ____screen)
    {
        try
        {
            ShowMapNodeInfoTooltip(__instance, ____runState, ____screen);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to show map-node-info tooltip: {e}");
        }
    }

    private static void ShowMapNodeInfoTooltip(NMapPoint point, IRunState runState, NMapScreen screen)
    {
        if (!ColinsPatchKitConfig.ShowMapNodeInfoTooltips)
        {
            return;
        }
        // Upcoming nodes only. The node you're standing on and previously-visited nodes already
        // show the room-history tooltip (vanilla OnFocus + CurrentNodeTooltipPatch).
        if (point.State == MapPointState.Traveled || runState.MapLocation.coord == point.Point.coord)
        {
            return;
        }
        // Don't advertise nodes you can no longer reach (a branch you pathed away from).
        if (!IsReachable(runState, point.Point))
        {
            return;
        }
        // Mirror vanilla guards: no tooltips on controller, while traveling, or while map drawing.
        if (DirectionalNavHelper.IsUsingDirectionalNav != false || LocalContext.NetId == null)
        {
            return;
        }
        if (screen.IsTraveling || screen.Drawings.GetLocalDrawingMode() != DrawingMode.None)
        {
            return;
        }
        Player? localPlayer = runState.Players.FirstOrDefault(p => p.NetId == LocalContext.NetId.Value);
        if (localPlayer == null)
        {
            return;
        }

        ShowExpectedRewardsTooltip(point, point.Point, runState, localPlayer, AlignToMapPoint);
    }

    // Map-screen placement: beside the node, like the vanilla history tooltip. Deferred a frame so
    // the tooltip is sized before it's positioned (as in CurrentNodeTooltipPatch).
    public static void AlignToMapPoint(Control anchor, NHoverTipSet set)
    {
        Callable.From(delegate
        {
            set.SetAlignment(anchor, HoverTip.GetHoverTipAlignment(anchor));
        }).CallDeferred();
    }

    // Builds and shows the "Floor N / room type / expected rewards" tooltip for an upcoming
    // `mapPoint`, owned by `anchor` (the hovered control) and positioned by `place`. The current
    // in-combat node takes a separate path (CurrentNodeTooltipPatch, which inserts the expected
    // rewards into the vanilla history tooltip), so this only ever runs for upcoming nodes — hence
    // no Cmd-expand or asterisk-suppression handling for the current room here. Returns whether a
    // tooltip was shown (false leaves the vanilla one in place).
    public static bool ShowExpectedRewardsTooltip(Control anchor, MapPoint mapPoint, IRunState runState, Player player,
        Action<Control, NHoverTipSet> place)
    {
        MapPointType type = mapPoint.PointType;
        // Blitz rewards are fixed per room (no potion pity), so nothing can drift.
        bool dependsOnUnresolved = !BranchCompat.IsBlitz(runState) && PotionChanceDrifts(runState, mapPoint);
        (string roomTypeKey, string? body) = BuildTooltipFor(type, mapPoint, runState, player, dependsOnUnresolved);
        if (body == null)
        {
            // Ancient / Unassigned / Blitz's shop: nothing useful to add (vanilla's tooltip stays).
            return false;
        }

        NHoverTipSet.Remove(anchor);
        // Mirror the historical-node tooltip: a "Floor N" header, the room type in normal text below
        // it, then the expected-reward sections (reusing the same floor-header loc string).
        LocString header = new("run_history", "MAP_POINT_HISTORY.header");
        header.Add("FloorNum", FloorNumberFor(runState, mapPoint));
        string roomType = new LocString(LocTable, roomTypeKey).GetFormattedText();
        // Bosses fold their name into the room-type line ("Boss: Waterfall Giant") rather than
        // showing it as a separate body line.
        if (type == MapPointType.Boss && BossEncounterFor(runState, mapPoint) is { } bossEncounter)
        {
            roomType = LabelValue(roomType, bossEncounter.Title.GetFormattedText());
        }
        // A single newline keeps the room type tight under the floor header; the body's own section
        // headers provide the visual spacing.
        string description = string.IsNullOrEmpty(body) ? roomType : $"{roomType}\n{body}";
        HoverTip tip = new(header, description);
        // These tooltips are lists of short labels (plus the merchant price table), never wrapped
        // prose, so disable wrapping and let the tooltip grow to fit its widest line rather than
        // wrap at the hover tip's hardcoded 360px width. English labels mostly fit; localized ones
        // overflow and break mid-phrase. The wide-tooltip positioning this relies on is already
        // exercised by the Shop price table and the Cmd/Ctrl-expanded enemy/elite/event lists, so
        // it's a proven path — long encounter names like "Two Gremlins in a Trenchcoat" included.
        tip = BranchCompat.WithTextOverflowOverride(tip);
        NHoverTipSet? set = NHoverTipSet.CreateAndShow(anchor, tip, HoverTipAlignment.None);
        if (set == null)
        {
            return false;
        }
        // Track expandable nodes so MapNodeInfoModifierPatch can rebuild the tooltip when Cmd/Ctrl
        // is pressed/released (to expand/collapse the possible events / enemies / elites list).
        if (type is MapPointType.Unknown or MapPointType.Monster or MapPointType.Elite)
        {
            _hoveredExpandable = anchor;
            _hoveredMapPoint = mapPoint;
            _hoveredRunState = runState;
            _hoveredPlayer = player;
            _hoveredPlace = place;
            _expandedShown = IsModifierHeld();
        }
        place(anchor, set);
        return true;
    }

    // If the local player is in an in-progress Monster/Elite/Boss combat, the map point type to
    // render its expected rewards as; null otherwise (the caller then keeps the history tooltip).
    // The final act's boss still maps to Boss here, but BossRewardLines yields nothing for it (the
    // run ends, no reward), so RenderExpectedRewardsIntoHistory no-ops in that case.
    public static MapPointType? InProgressCombatType(IRunState runState)
    {
        if (runState.CurrentRoom is not CombatRoom combat || CombatManager.Instance?.IsInProgress != true)
        {
            return null;
        }
        // Combats whose encounter gives no rewards at all (Battleworn Dummy's practice fights)
        // have no gold, potion roll, or card reward to preview.
        if (combat.Encounter is { ShouldGiveRewards: false })
        {
            return null;
        }
        return combat.RoomType switch
        {
            RoomType.Monster => MapPointType.Monster,
            RoomType.Elite => MapPointType.Elite,
            RoomType.Boss => MapPointType.Boss,
            _ => null,
        };
    }

    // Inserts the expected rewards into the current room's history tooltip while its combat is still
    // in progress (CurrentNodeTooltipPatch's in-combat path). Vanilla leaves the Rewards section
    // empty mid-fight — nothing's been earned yet — so we reveal it, relabel its header "Expected
    // rewards", and fill the first reward column (exact here, since you're standing in the room).
    // The gold/relic/card estimate is the upcoming-floor info feature (ShowMapNodeInfoTooltips); the
    // potion chance is its own feature (ShowPotionChances, which covers "past, current and upcoming
    // floors"), so honor each toggle independently: the full block when info tooltips are on,
    // otherwise just the expected potion chance. No-op if neither applies, the combat grants no
    // reward (final-act boss), or the tooltip's reward nodes can't be found.
    public static void RenderExpectedRewardsIntoHistory(NMapPointHistoryHoverTip tip, IRunState runState,
        Player player, MapPoint mapPoint, MapPointType type)
    {
        // The current room's chance is exact, so dependsOnUnresolved is false (no drift asterisk).
        List<string> lines = ColinsPatchKitConfig.ShowMapNodeInfoTooltips
            ? type switch
            {
                MapPointType.Elite => EliteRewardLines(mapPoint, runState, player, dependsOnUnresolved: false),
                MapPointType.Monster => MonsterRewardLines(mapPoint, runState, player, dependsOnUnresolved: false),
                MapPointType.Boss => BossRewardLines(mapPoint, runState, player, dependsOnUnresolved: false),
                _ => new List<string>(),
            }
            : ExpectedPotionOnlyLines(runState, player, type);
        if (lines.Count == 0)
        {
            return;
        }
        Control? container = tip.GetNodeOrNull<Control>("%RewardStats");
        RichTextLabel? row = tip.GetNodeOrNull<Control>("%RewardRows")?.GetChildren().OfType<RichTextLabel>().FirstOrDefault();
        if (container == null || row == null)
        {
            return;
        }
        container.Visible = true;
        if (container.GetNodeOrNull<MegaLabel>("Header") is { } headerLabel)
        {
            headerLabel.SetTextAutoSize(Loc("EXPECTED_REWARDS"));
        }
        // Reward rows are tab-indented, one entry per line (matching vanilla's reward formatting).
        row.Text = string.Join("\n", lines.Select(l => $"\t{l}"));
    }

    // Just the expected potion-chance line for the current in-combat floor, used when the upcoming-
    // floor reward info is disabled but potion chances are on. Empty when potion chances are off or
    // the combat rolls no potion (the final act's boss).
    private static List<string> ExpectedPotionOnlyLines(IRunState runState, Player player, MapPointType type)
    {
        // Blitz potions are fixed per room, so there's no chance to show.
        if (!ColinsPatchKitConfig.ShowPotionChances || BranchCompat.IsBlitz(runState))
        {
            return new List<string>();
        }
        RoomType? roomType = type switch
        {
            MapPointType.Monster => RoomType.Monster,
            MapPointType.Elite => RoomType.Elite,
            // The final act's boss rolls no potion (BossRewardLines is empty for it), so skip the line.
            MapPointType.Boss when runState.CurrentActIndex < runState.Acts.Count - 1 => RoomType.Boss,
            _ => null,
        };
        return roomType is { } rt
            ? new List<string> { PotionRewardLine(runState, player, rt, dependsOnUnresolved: false) }
            : new List<string>();
    }

    private static (string titleKey, string? description) BuildTooltipFor(MapPointType type, MapPoint mapPoint,
        IRunState runState, Player player, bool dependsOnUnresolved)
    {
        return type switch
        {
            MapPointType.Unknown => ("LEGEND_UNKNOWN.title", BuildUnknown(runState, mapPoint)),
            MapPointType.Elite => ("LEGEND_ELITE.title", BuildElite(mapPoint, runState, player, dependsOnUnresolved)),
            MapPointType.Treasure => ("LEGEND_TREASURE.title", BuildTreasure(mapPoint, runState, player)),
            MapPointType.Monster => ("LEGEND_ENEMY.title", BuildMonster(mapPoint, runState, player, dependsOnUnresolved)),
            // Blitz's merchant hands out free picks rather than priced stock; its map hover keeps
            // vanilla's description (a null body leaves the vanilla tooltip in place).
            MapPointType.Shop => ("LEGEND_MERCHANT.title",
                BranchCompat.IsBlitz(runState) ? null : BuildMerchant(mapPoint, runState, player)),
            MapPointType.RestSite => ("LEGEND_REST.title", BuildRest(player)),
            MapPointType.Boss => ("LEGEND_BOSS.title", BuildBoss(mapPoint, runState, player, dependsOnUnresolved)),
            _ => (string.Empty, null),
        };
    }

    // "?" node: the live resolution distribution. Elite is disabled by default (base odds -1),
    // so only show it if a hook has enabled it. Relics and cards that restrict which room types a
    // "?" can resolve to (Juzu Bracelet drops Monster; Golden Compass / Lantern Key force Event on
    // their act) work through ModifyUnknownMapPointRoomTypes — a hook Roll() consults but the odds
    // object itself doesn't bake in. Query it here and drop any removed type, folding its
    // probability into Event exactly as the roll does (a removed type falls through to Event).
    private static string BuildUnknown(IRunState runState, MapPoint target)
    {
        // First-ever run: the game forces the first two "?" rooms of the run to Event and the third
        // to Monster, ignoring the odds (UnknownMapPointOdds.Roll, NumberOfRuns==0). Whenever every
        // route pins this "?" inside that forced window, show the guaranteed outcome(s) instead of the
        // live distribution (which would falsely list Treasure/Shop/Elite chances that can't occur).
        if (runState.UnlockState.NumberOfRuns == 0 && ForcedFirstRunOutcomes(runState, target) is { } forced)
        {
            // A fixed index is a certainty (100%); a route-straddling "?" is one of two outcomes
            // ("Event or Monster"), shown without a misleading per-outcome percentage. The forced
            // list holds stable logic tokens ("Event"/"Monster"); map them to localized labels here.
            string outcomeLine = forced.Count == 1
                ? LabelValue(ForcedOutcomeLabel(forced[0]), Pct(1f))
                : string.Join(Loc("OUTCOME_SEPARATOR"), forced.Select(ForcedOutcomeLabel));
            List<string> forcedLines = Section(Loc("POSSIBLE_OUTCOMES"), new[] { outcomeLine });
            // Event is a possible outcome, so keep the "list events" expansion the other "?" tooltips offer.
            if (forced.Contains("Event"))
            {
                AppendExpandableSection(forcedLines, Loc("NOUN_EVENTS"), runState, rs => Section(Loc("POSSIBLE_EVENTS"), GetPossibleEventNames(rs)));
            }
            return string.Join("\n", forcedLines);
        }

        UnknownMapPointOdds odds = runState.Odds.UnknownMapPoint;
        (RoomType Type, string Label, float Value)[] nonEvent =
        {
            (RoomType.Monster, Loc("ROOM_MONSTER"), odds.MonsterOdds),
            (RoomType.Elite, Loc("ROOM_ELITE"), odds.EliteOdds),
            (RoomType.Treasure, Loc("ROOM_TREASURE"), odds.TreasureOdds),
            (RoomType.Shop, Loc("ROOM_SHOP"), odds.ShopOdds),
        };
        IReadOnlySet<RoomType> allowed = Hook.ModifyUnknownMapPointRoomTypes(
            runState, nonEvent.Select(o => o.Type).Append(RoomType.Event).ToHashSet());

        HashSet<MapPoint> between = NodesStrictlyBetween(runState, target);
        // These odds drift each time a "?" room resolves, so if any route here clears another "?"
        // first the numbers shown can still change — flag them with an asterisk.
        bool drifts = between.Any(node => node.PointType == MapPointType.Unknown);
        string mark = drifts ? "*" : "";

        // The game blacklists Shop from a "?" roll in two cases (RunManager.BuildRoomTypeBlacklist),
        // folding its mass into Event. The two halves are asymmetric:
        //   "after" — every child of this "?" is a guaranteed shop (nextMapPoints.All(== Shop)). This
        //     is a static property of the node, evaluated over ALL children rather than the one you'll
        //     pick, so it's all-or-nothing: drop Shop outright, never an asterisk.
        //   "before" — your immediate predecessor was a shop (previousMapPointEntry.HasRoomOfType
        //     (Shop)). Which predecessor that is depends on your route, so: drop Shop only if EVERY
        //     reachable route in comes from a shop (guaranteed); asterisk it if a shop predecessor is
        //     possible but not forced (some-but-not-all routes). The game tests the predecessor by its
        //     resolved room, so a "?" that resolved into a shop counts too — but the only resolved
        //     predecessor we can read is the node you're standing on (CurrentMapPointHistoryEntry); an
        //     upcoming "?" predecessor that might resolve to a shop is already covered by the drift mark.
        MapPoint? current = runState.CurrentMapPoint ?? runState.Map?.StartingMapPoint;
        bool currentIsShop = runState.CurrentMapPointHistoryEntry?.HasRoomOfType(RoomType.Shop) == true;
        bool ParentIsShop(MapPoint p) => p == current ? currentIsShop : p.PointType == MapPointType.Shop;
        // The parents you could actually arrive through: the node you're on, or any strictly between it
        // and this "?". (Parents off your reachable graph can't be the predecessor, so they don't count.)
        List<MapPoint> reachableParents = target.parents.Where(p => p == current || between.Contains(p)).ToList();
        // Drop Shop when it can never roll: every child is a shop ("after"), or every reachable route in
        // comes from a shop ("before", guaranteed).
        bool shopBlacklisted = (target.Children.Count > 0 && target.Children.All(c => c.PointType == MapPointType.Shop))
            || (reachableParents.Count > 0 && reachableParents.All(ParentIsShop));
        // Asterisk Shop when a shop predecessor is possible but not forced (some, not all, routes in).
        bool shopRouteDependent = !shopBlacklisted && reachableParents.Any(ParentIsShop);

        List<string> oddsLines = new();
        float nonEventSum = 0f;
        foreach ((RoomType type, string label, float value) in nonEvent)
        {
            if (value <= 0f || !allowed.Contains(type))
            {
                continue;
            }
            // Case B: never a shop here, so omit the line; its probability falls through to Event below.
            if (type == RoomType.Shop && shopBlacklisted)
            {
                continue;
            }
            nonEventSum += value;
            // Case A: the Shop line is route-dependent even when nothing else drifts.
            string lineMark = type == RoomType.Shop && shopRouteDependent ? "*" : mark;
            oddsLines.Add(LabelValue(label, Pct(value)) + lineMark);
        }
        // Event soaks up the leftover probability, including the mass of any type a hook removed.
        if (allowed.Contains(RoomType.Event))
        {
            oddsLines.Add(LabelValue(Loc("ROOM_EVENT"), Pct(Math.Max(0f, 1f - nonEventSum))) + mark);
        }
        // A "?" resolves to one of these rather than handing out rewards, so it's "Possible
        // outcomes" rather than "Expected rewards".
        List<string> lines = Section(Loc("POSSIBLE_OUTCOMES"), oddsLines);
        AppendExpandableSection(lines, Loc("NOUN_EVENTS"), runState, rs => Section(Loc("POSSIBLE_EVENTS"), GetPossibleEventNames(rs)));
        return string.Join("\n", lines);
    }

    // On the player's first-ever run the game pins the first two resolved "?" rooms to Event and the
    // third to Monster (UnknownMapPointOdds.Roll). Returns the guaranteed outcome label(s) for `target`
    // over its possible "?"-indices across every route — a single label when the index is fixed, or
    // both ("Event", "Monster") when the route straddles the Event/Monster boundary. Returns null when
    // some route reaches the target past the forced first three (normal odds apply) or it isn't reachable.
    private static List<string>? ForcedFirstRunOutcomes(IRunState runState, MapPoint target)
    {
        HashSet<MapPoint> forward = ForwardReachable(runState, out MapPoint? current);
        if (current == null || !forward.Contains(target))
        {
            return null;
        }
        int resolved = runState.MapPointHistory
            .SelectMany(act => act)
            .Count(entry => entry.MapPointType == MapPointType.Unknown);
        int UnknownAt(MapPoint node) => node.PointType == MapPointType.Unknown ? 1 : 0;
        // The "?"'s 0-based index among the run's "?" rooms = those already resolved (history) plus
        // those passed through strictly before it on the route (RouteExtremum includes the target).
        int minIndex = resolved + RouteExtremum(current, target, forward, UnknownAt, wantMax: false, 0) - UnknownAt(target);
        int maxIndex = resolved + RouteExtremum(current, target, forward, UnknownAt, wantMax: true, 0) - UnknownAt(target);
        if (maxIndex > 2)
        {
            return null; // some route reaches it past the forced window — its outcome isn't pinned
        }
        // Every route lands within the forced window; collect the guaranteed outcome for each index.
        List<string> outcomes = new();
        for (int index = minIndex; index <= maxIndex; index++)
        {
            string outcome = index <= 1 ? "Event" : "Monster";
            if (!outcomes.Contains(outcome))
            {
                outcomes.Add(outcome);
            }
        }
        return outcomes;
    }

    // The events that could still spawn this run, minus ones already encountered (run-wide, as
    // events don't repeat). Uses the run's generated event pool (_rooms.events) when reachable,
    // which is already filtered to the epochs revealed for this run — so it reflects what's
    // actually visible in the current act rather than every event that theoretically exists.
    private static List<string> GetPossibleEventNames(IRunState runState)
    {
        HashSet<string> seen = CollectFoughtIds(runState, RoomType.Event, allActs: true);
        IEnumerable<EventModel> pool = GetRooms(runState)?.events
            ?? (runState.Act?.AllEvents ?? Enumerable.Empty<EventModel>()).Concat(ModelDb.AllSharedEvents);
        return pool
            .Where(e => e != null)
            .Where(e => !seen.Contains(e.Id.Entry))
            .Where(e => IsEventAllowed(e, runState))
            .Select(e => e.Title.GetFormattedText())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Whether an event passes its own spawn requirements, the same gate the game applies before
    // offering one (RoomSet.EnsureNextEventIsValid → EventModel.IsAllowed). This drops events that
    // can never roll normally (War Historian Repy, only reached via the Lantern Key) as well as ones
    // the player doesn't currently qualify for (act / gold / HP / deck requirements). The latter are
    // evaluated against the live run state, so a gold/HP-gated event reflects your state right now,
    // not what it'll be when you reach the node. Fails open (keeps the event) if a predicate throws,
    // so one misbehaving event can't blank out the whole list.
    private static bool IsEventAllowed(EventModel e, IRunState runState)
    {
        try
        {
            return e.IsAllowed(runState);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Event {e.Id.Entry} IsAllowed check failed: {ex}");
            return true;
        }
    }

    // "Hold Cmd/Ctrl to list X" hint, expanding to the full body (built by getBody, whose headers
    // each open their own section gap) while the modifier is held. The hint opens a section gap too.
    private static void AppendExpandableSection(List<string> lines, string noun, IRunState runState, Func<IRunState, List<string>> getBody)
    {
        if (IsModifierHeld())
        {
            lines.AddRange(getBody(runState));
        }
        else
        {
            lines.Add($"{SectionGap}[color=#888888]{Loc("HOLD_TO_LIST", ("Modifier", ModifierName()), ("Noun", noun))}[/color]");
        }
    }

    // Prefixed to the first line of each section to leave the small extra gap the vanilla history
    // tooltip has above its "Rewards:" / "Skipped:" headers (there each section is its own node in a
    // container; here everything is one label). A blank line is far too tall — the label won't make
    // a line shorter than its default font, so even a tiny-font blank line costs a whole line — so
    // instead an invisible zero-width space at a larger font size makes the section's first line a
    // few pixels taller, mostly above its text (a taller font grows its ascent more than descent).
    private const int SectionGapFontSize = 26;
    private static readonly string SectionGap = $"[font_size={SectionGapFontSize}]\u200B[/font_size]";

    // Section/list headers reuse the history tooltip's "Rewards" label styling: gold (StsColors.gold
    // #EFC851), bold, and size 22 (the description label's default is smaller), so they read as
    // native headers above the cream body text. Each opens a section gap.
    private static string Header(string text)
    {
        return $"{SectionGap}[font_size=22][color=#{GoldColorHex}][b]{text}[/b][/color][/font_size]";
    }

    // A gold header with each entry indented two spaces beneath it, mirroring the history tooltip's
    // reward block (bullet-free, like vanilla). Empty when there are no entries. Used both for reward
    // blocks ("Expected rewards") and possible-X lists ("Possible events", "Options", ...).
    private static List<string> Section(string title, IEnumerable<string> entries)
    {
        List<string> materialized = entries.ToList();
        List<string> result = new();
        if (materialized.Count > 0)
        {
            result.Add(Header(title));
            result.AddRange(materialized.Select(e => $"  {e}"));
        }
        return result;
    }

    // The cumulative floor number of a node: its row within the current act plus the visited-node
    // counts of all previous acts — the same numbering the history tooltip uses.
    private static int FloorNumberFor(IRunState runState, MapPoint point)
    {
        int floor = point.coord.row + 1;
        for (int i = 0; i < runState.MapPointHistory.Count - 1; i++)
        {
            floor += runState.MapPointHistory[i].Count;
        }
        return floor;
    }

    // Elite node: which elites this node can be, the gold range, and the (elite-boosted) potion
    // chance, plus any reward-count relic bonuses.
    private static string BuildElite(MapPoint mapPoint, IRunState runState, Player player, bool dependsOnUnresolved)
    {
        List<string> lines = Section(Loc("EXPECTED_REWARDS"), EliteRewardLines(mapPoint, runState, player, dependsOnUnresolved));
        // Behind Cmd/Ctrl, like the enemy list, for consistency.
        AppendExpandableSection(lines, Loc("NOUN_ELITES"), runState, rs => Section(Loc("POSSIBLE_ELITES"), GetPossibleEliteNames(rs, mapPoint)));
        return string.Join("\n", lines);
    }

    // The plain elite reward lines (no "Expected rewards" header). Order matches the vanilla
    // run-history tooltip we insert into: gold, relic, card, then potion last.
    private static List<string> EliteRewardLines(MapPoint mapPoint, IRunState runState, Player player, bool dependsOnUnresolved)
    {
        if (BranchCompat.IsBlitz(runState))
        {
            return BlitzEliteRewardLines(mapPoint, runState, player);
        }
        List<string> rewards = new() { GoldText(runState, player, RoomType.Elite, CombatGoldBonus(runState, player)) };
        rewards.Add(CombatRelicLine(runState, player, mapPoint, isElite: true)!);
        rewards.Add(CardRewardLine(runState, player, mapPoint, HasBigGameHunter(runState) ? CardRarity.Rare : null));
        if (player.GetRelic<WhiteStar>() != null)
        {
            rewards.Add(WhiteStarRewardLine());
        }
        rewards.Add(PotionRewardLine(runState, player, RoomType.Elite, dependsOnUnresolved));
        return rewards;
    }

    // Treasure node: the relic pick, gold range (Poverty + gold relics), and any Spoils Map bonus.
    // Some run states (e.g. the Silver Crucible relic / Neow choice) leave the first chest empty.
    private static string BuildTreasure(MapPoint mapPoint, IRunState runState, Player player)
    {
        List<string> rewards = new();
        if (BranchCompat.IsBlitz(runState))
        {
            rewards.Add(RelicLine(BlitzTreasureRelics(runState, player)));
        }
        else if (!Hook.ShouldGenerateTreasure(runState, player))
        {
            rewards.Add($"[color=#{MissingRewardColorHex}]{Loc("EMPTY_CHEST")}[/color]");
        }
        else
        {
            rewards.Add(GoldText(runState, player, TreasureGoldMin, TreasureGoldMax));
            rewards.Add(RelicLine(1));
            // A Spoils Map quest on this node pays out 600 per Spoils Map still in your deck.
            if (mapPoint.Quests.Any(q => q is SpoilsMap))
            {
                List<SpoilsMap> spoilsCards = player.Deck.Cards.OfType<SpoilsMap>().ToList();
                if (spoilsCards.Count > 0)
                {
                    rewards.Add(Loc("SPOILS_MAP_GOLD",
                        ("Amount", Gold($"{600 * spoilsCards.Count}")),
                        ("Source", spoilsCards[0].TitleLocString.GetFormattedText())));
                }
            }
        }
        return string.Join("\n", Section(Loc("EXPECTED_REWARDS"), rewards));
    }

    // Enemy node: gold range, potion chance, and any reward-count relic bonus.
    private static string BuildMonster(MapPoint mapPoint, IRunState runState, Player player, bool dependsOnUnresolved)
    {
        List<string> lines = Section(Loc("EXPECTED_REWARDS"), MonsterRewardLines(mapPoint, runState, player, dependsOnUnresolved));
        AppendExpandableSection(lines, Loc("NOUN_ENEMIES"), runState, rs => GetEnemyBody(rs, mapPoint));
        return string.Join("\n", lines);
    }

    // The plain enemy reward lines (no "Expected rewards" header). Order matches the vanilla
    // run-history tooltip we insert into: gold, relic, card, then potion last.
    private static List<string> MonsterRewardLines(MapPoint mapPoint, IRunState runState, Player player, bool dependsOnUnresolved)
    {
        if (BranchCompat.IsBlitz(runState))
        {
            return BlitzMonsterRewardLines(mapPoint, runState, player);
        }
        List<string> rewards = new() { GoldText(runState, player, RoomType.Monster, CombatGoldBonus(runState, player)) };
        // Monsters give no base relic, but Wongo's Mystery Ticket can drop one here.
        if (CombatRelicLine(runState, player, mapPoint, isElite: false) is { } relicLine)
        {
            rewards.Add(relicLine);
        }
        rewards.Add(CardRewardLine(runState, player, mapPoint));
        if (player.GetRelic<PrayerWheel>() != null)
        {
            rewards.Add(Loc("EXTRA_CARD_REWARD"));
        }
        rewards.Add(PotionRewardLine(runState, player, RoomType.Monster, dependsOnUnresolved));
        return rewards;
    }

    // Boss node: (for non-final-act bosses, which still hand out a reward) the gold, potion chance
    // and card reward. The final act's boss ends the run, so its tooltip is just the "Boss: <name>"
    // header line (the name is folded into the room-type line by the caller). Dual-boss acts have
    // two boss nodes; BossEncounterFor maps each to the right encounter.
    private static string BuildBoss(MapPoint mapPoint, IRunState runState, Player player, bool dependsOnUnresolved)
    {
        return string.Join("\n", Section(Loc("EXPECTED_REWARDS"), BossRewardLines(mapPoint, runState, player, dependsOnUnresolved)));
    }

    // The plain boss reward lines (no "Expected rewards" header). Empty for the final act's boss,
    // which ends the run and hands out no reward. Order matches the vanilla run-history tooltip:
    // gold, relic, card, then potion last.
    private static List<string> BossRewardLines(MapPoint mapPoint, IRunState runState, Player player, bool dependsOnUnresolved)
    {
        if (runState.CurrentActIndex >= runState.Acts.Count - 1)
        {
            return new List<string>();
        }
        if (BranchCompat.IsBlitz(runState) && runState.CurrentActIndex < BlitzRewardActs)
        {
            return BlitzBossRewardLines(mapPoint, runState, player);
        }
        List<string> rewards = new() { GoldText(runState, player, RoomType.Boss, CombatGoldBonus(runState, player)) };
        // Bosses give no base relic, but Wongo's Mystery Ticket can drop one here.
        if (CombatRelicLine(runState, player, mapPoint, isElite: false) is { } relicLine)
        {
            rewards.Add(relicLine);
        }
        // Boss card rewards are always Rare: CardRarityOddsType.BossEncounter weights Rare at 100%
        // and the roll ignores the rarity pity (CardRarityOdds.Roll). The reward-option hooks that
        // touch it (Dingy Rug, Prismatic Gem, the Character Cards modifier) only add card pools.
        rewards.Add(CardRewardLine(runState, player, mapPoint, CardRarity.Rare));
        rewards.Add(PotionRewardLine(runState, player, RoomType.Boss, dependsOnUnresolved));
        return rewards;
    }

    // The encounter at a boss node — the act's second boss for the second boss map point (dual-boss
    // acts), otherwise the primary boss.
    private static EncounterModel? BossEncounterFor(IRunState runState, MapPoint mapPoint)
    {
        ActModel act = runState.Act;
        if (runState.Map.SecondBossMapPoint is { } second && mapPoint.coord == second.coord)
        {
            return act.SecondBossEncounter ?? act.BossEncounter;
        }
        return act.BossEncounter;
    }

    // ---- Blitz (v0.113.0 beta) ----
    // Blitz replaces the default room rewards wholesale (BlitzRunModel.TryReplaceDefaultRoomRewards):
    // no gold anywhere, a fixed-rarity card reward per room type, and potions fixed by room rather
    // than rolled from the pity. Relic hooks still run on top (RewardsSet.GenerateWithoutOffering →
    // Hook.ModifyRewards), so White Star / Wongo's Mystery Ticket still add their rewards; most other
    // reward relics are banned from Blitz (RelicLists.notAllowedInBlitz). Every Blitz type is
    // beta-only, so nothing here references one at compile time.

    // Blitz only replaces the rewards of the first two acts' bosses (CurrentActIndex < 2); a later
    // boss falls through to the default rewards.
    private const int BlitzRewardActs = 2;

    // Monster: a Common card reward, plus a potion unless the fight is weak (each act's first normal
    // combat is its only weak one in Blitz — ActModel.GenerateRooms).
    private static List<string> BlitzMonsterRewardLines(MapPoint mapPoint, IRunState runState, Player player)
    {
        List<string> rewards = new();
        // Wongo's Mystery Ticket can still drop its relics here.
        if (CombatRelicLine(runState, player, mapPoint, isElite: false) is { } relicLine)
        {
            rewards.Add(relicLine);
        }
        rewards.Add(BlitzCardRewardLine(runState, CardRarity.Common, upgradesApply: true));
        switch (BlitzMonsterIsWeak(runState, mapPoint))
        {
            case false:
                rewards.Add(Loc("POTION"));
                break;
            case null:
                rewards.Add(Loc("POTION_POSSIBLY")); // defensive: the weak slot couldn't be placed
                break;
        }
        return rewards;
    }

    // Elite: two relics, an Uncommon card reward, and no potion.
    private static List<string> BlitzEliteRewardLines(MapPoint mapPoint, IRunState runState, Player player)
    {
        int relics = 2 + (player.GetRelic<BlackStar>() != null ? 1 : 0);
        (int wongos, bool uncertain) = WongosRelics(runState, player, mapPoint);
        List<string> rewards = new()
        {
            RelicLine(relics + wongos, uncertain),
            BlitzCardRewardLine(runState, CardRarity.Uncommon, upgradesApply: true),
        };
        if (player.GetRelic<WhiteStar>() != null)
        {
            rewards.Add(WhiteStarRewardLine());
        }
        return rewards;
    }

    // Boss (acts 1-2; the final boss ends the run): a Rare card reward and a potion. Boss card
    // rewards skip the Blitz upgrade (BlitzRunModel.TryModifyCardRewardOptionsLate).
    private static List<string> BlitzBossRewardLines(MapPoint mapPoint, IRunState runState, Player player)
    {
        List<string> rewards = new();
        if (CombatRelicLine(runState, player, mapPoint, isElite: false) is { } relicLine)
        {
            rewards.Add(relicLine);
        }
        rewards.Add(BlitzCardRewardLine(runState, CardRarity.Rare, upgradesApply: false));
        rewards.Add(Loc("POTION"));
        return rewards;
    }

    // "Card reward (Uncommon)" / "Card reward (Uncommon, 1 upgraded)". Blitz card rewards are a fixed
    // rarity per room type — the options are drawn from a pool filtered to it, with no rarity roll
    // (BlitzRunModel.TryReplaceDefaultRoomRewards). From act 2 on, Blitz also upgrades some of a
    // non-boss combat card reward's options: one in act 2, two in act 3
    // (BlitzRunModel.TryModifyCardRewardOptionsLate; an option that can't be upgraded stays as is).
    private static string BlitzCardRewardLine(IRunState runState, CardRarity rarity, bool upgradesApply)
    {
        string rarityText = RarityText(rarity);
        int upgraded = upgradesApply ? Math.Clamp(runState.CurrentActIndex, 0, 2) : 0;
        return upgraded > 0
            ? Loc("CARD_REWARD_RARITY_UPGRADED", ("Rarity", rarityText), ("Count", upgraded))
            : Loc("CARD_REWARD_RARITY", ("Rarity", rarityText));
    }

    // Whether a Blitz Monster node's fight is the act's weak one (no potion): true/false, or null if
    // it can't be placed. The fight in progress reads its own encounter; an upcoming node is weak
    // iff it's the act's first normal combat (Blitz's single weak slot). The line map has exactly
    // one route, so the depth is always exact.
    private static bool? BlitzMonsterIsWeak(IRunState runState, MapPoint target)
    {
        if (target.coord == runState.MapLocation.coord && runState.CurrentRoom is CombatRoom combat)
        {
            return combat.Encounter.IsWeak;
        }
        if (MonsterDepthBounds(runState, target) is not { } bounds || GetWeakEncounterCount(runState) is not { } weakCount)
        {
            return null;
        }
        int done = GetNormalsFought(runState);
        if (done + bounds.max <= weakCount)
        {
            return true;
        }
        return done + bounds.min > weakCount ? false : null;
    }

    // Blitz treasure relics (TreasureRoomRelicSynchronizer): singleplayer adds one extra relic to the
    // chest and lets you take both; multiplayer adds two extras to the shared pick, but each player
    // still takes one. Silver Crucible's empty chest only drops your own relic, not the extras.
    private static int BlitzTreasureRelics(IRunState runState, Player player)
    {
        if (runState.Players.Count > 1)
        {
            return 1;
        }
        return (Hook.ShouldGenerateTreasure(runState, player) ? 1 : 0) + 1;
    }

    // Merchant node: approximate price ranges by rarity (prices vary ~±5-15%) laid out as an aligned
    // table so the Common/Uncommon/Rare columns line up, plus the live next card-removal cost (which
    // shares the Common column). Prices reflect price relics (Membership Card, The Courier) and
    // ascension, and are greyed when unaffordable.
    private static string BuildMerchant(MapPoint mapPoint, IRunState runState, Player player)
    {
        // Project the gold you'll have on arrival as a range; the worst case (min) drives the
        // price affordability colouring.
        int goldMin = player.Gold + GoldGainTo(runState, player, mapPoint, max: false);
        int goldMax = player.Gold + GoldGainTo(runState, player, mapPoint, max: true);
        float discount = MerchantDiscount(player);
        int removalBase = AscensionHelper.GetValueIfAscension(AscensionLevel.Inflation, 100, 75);
        int removalStep = AscensionHelper.GetValueIfAscension(AscensionLevel.Inflation, 50, 25);
        int removalCost = Mathf.RoundToInt((removalBase + removalStep * player.ExtraFields.CardShopRemovalsUsed) * discount);
        string goldRange = goldMin == goldMax ? goldMin.ToString() : $"{goldMin}-{goldMax}";
        return MerchantPriceTable(discount, goldMin, removalCost) + $"\n{SectionGap}" + Loc("EXPECTED_GOLD", ("Amount", Gold(goldRange)));
    }

    // A 4-column BBCode table (row label + Common/Uncommon/Rare) — the description label renders
    // BBCode, and a table keeps the price columns aligned for skimming where a "/"-joined line
    // can't. Card removal sits in the Common column.
    private static string MerchantPriceTable(float discount, int gold, int removalCost)
    {
        // Trailing spaces pad the gaps between columns (table cells otherwise butt together).
        static string Row(string label, string common, string uncommon, string rare) =>
            $"[cell]{label}   [/cell][cell]{common}   [/cell][cell]{uncommon}   [/cell][cell]{rare}[/cell]";
        return "[table=4]"
            + Row(string.Empty, Loc("MERCHANT_COMMON"), Loc("MERCHANT_UNCOMMON"), Loc("MERCHANT_RARE"))
            + Row(Loc("MERCHANT_CARDS"), PriceCell(50, 0.05f, discount, gold), PriceCell(75, 0.05f, discount, gold), PriceCell(150, 0.05f, discount, gold))
            + Row(Loc("MERCHANT_RELICS"), PriceCell(175, 0.15f, discount, gold), PriceCell(225, 0.15f, discount, gold), PriceCell(275, 0.15f, discount, gold))
            + Row(Loc("MERCHANT_POTIONS"), PriceCell(50, 0.05f, discount, gold), PriceCell(75, 0.05f, discount, gold), PriceCell(100, 0.05f, discount, gold))
            + Row(Loc("MERCHANT_CARD_REMOVAL"), AffordableValue(removalCost, gold), string.Empty, string.Empty)
            + "[/table]";
    }

    // Combined merchant price multiplier from price-modifying relics (the only two that do this).
    private static float MerchantDiscount(Player player)
    {
        float discount = 1f;
        if (player.GetRelic<MembershipCard>() != null)
        {
            discount *= 0.5f;
        }
        if (player.GetRelic<TheCourier>() != null)
        {
            discount *= 0.8f;
        }
        return discount;
    }

    // Every node forward-reachable from the current node (following Children), including the current
    // node itself; empty (with current set to null) when there's no current node. `current` is the
    // live node, or the map's starting node before the first move.
    private static HashSet<MapPoint> ForwardReachable(IRunState runState, out MapPoint? current)
    {
        current = runState.CurrentMapPoint ?? runState.Map?.StartingMapPoint;
        HashSet<MapPoint> reachable = new();
        if (current == null)
        {
            return reachable;
        }
        reachable.Add(current);
        Queue<MapPoint> queue = new();
        queue.Enqueue(current);
        while (queue.Count > 0)
        {
            foreach (MapPoint child in queue.Dequeue().Children)
            {
                if (reachable.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }
        return reachable;
    }

    // The min (wantMax=false) or max (wantMax=true), over every forward route from `current` to
    // `target`, of the summed `valueAt` over the route's nodes. `current` contributes `currentValue`
    // instead of valueAt(current). `reachable` is the forward set (must contain both endpoints).
    // Memoized over a single call; the in-progress sentinel guards against unexpected cycles.
    private static int RouteExtremum(MapPoint current, MapPoint target, HashSet<MapPoint> reachable,
        Func<MapPoint, int> valueAt, bool wantMax, int currentValue)
    {
        Dictionary<MapPoint, int> memo = new();
        int Best(MapPoint node)
        {
            if (node == current)
            {
                return currentValue;
            }
            if (memo.TryGetValue(node, out int cached))
            {
                return cached;
            }
            memo[node] = wantMax ? int.MinValue : int.MaxValue; // cycle guard
            int best = wantMax ? int.MinValue : int.MaxValue;
            bool any = false;
            foreach (MapPoint parent in node.parents)
            {
                if (reachable.Contains(parent))
                {
                    any = true;
                    int parentValue = Best(parent);
                    best = wantMax ? Math.Max(best, parentValue) : Math.Min(best, parentValue);
                }
            }
            return memo[node] = (any ? best : 0) + valueAt(node);
        }
        return Best(target);
    }

    // The gold the player gains before reaching this shop, as one end of a min/max range over every
    // route from the current node. Counts Monster/Elite combat gold and chest gold (all run through
    // the gold relics); chests are assumed to pay out unless Silver Crucible can leave one empty (min
    // case only). "?" and event gold isn't counted (it varies), keeping the range a safe envelope.
    // The current node is excluded (its reward is already in player.Gold) unless its combat is still
    // in progress, in which case its pending reward is counted. `max` picks the best route + high
    // rolls; otherwise the guaranteed worst route + low rolls.
    private static int GoldGainTo(IRunState runState, Player player, MapPoint target, bool max)
    {
        HashSet<MapPoint> forward = ForwardReachable(runState, out MapPoint? current);
        if (current == null || !forward.Contains(target))
        {
            return 0;
        }
        (int monsterMin, int monsterMax) = CombatGoldRange(RoomType.Monster);
        (int eliteMin, int eliteMax) = CombatGoldRange(RoomType.Elite);
        (int treasureMin, int treasureMax) = GoldRange(TreasureGoldMin, TreasureGoldMax);
        int combatBonus = CombatGoldBonus(runState, player);
        int monsterGold = (int)Hook.ModifyGoldGained(runState, null, max ? monsterMax : monsterMin, player, out _) + combatBonus;
        int eliteGold = (int)Hook.ModifyGoldGained(runState, null, max ? eliteMax : eliteMin, player, out _) + combatBonus;
        // Chests reliably pay out unless Silver Crucible can leave one empty (worst case only).
        int treasureGold = !max && player.GetRelic<SilverCrucible>() != null
            ? 0
            : (int)Hook.ModifyGoldGained(runState, null, max ? treasureMax : treasureMin, player, out _);
        // Maw Bank pays gold on entering every room until you make a purchase, so it adds to every
        // node on the way (one-time gold relics like Old Coin are already in player.Gold).
        MawBank? mawBank = player.GetRelic<MawBank>();
        int mawBankGold = mawBank != null && !mawBank.HasItemBeenBought ? 12 : 0;
        int GoldAt(MapPoint node) => mawBankGold + node.PointType switch
        {
            MapPointType.Monster => monsterGold,
            MapPointType.Elite => eliteGold,
            MapPointType.Treasure => treasureGold,
            _ => 0,
        };
        // The current node's reward is normally already in player.Gold, so it contributes nothing.
        // But while its combat is still in progress that gold hasn't been paid out yet, so count the
        // pending combat reward (Maw Bank already paid on entering, so only the combat gold).
        int currentPendingGold = InProgressCombatType(runState) switch
        {
            MapPointType.Monster => monsterGold,
            MapPointType.Elite => eliteGold,
            _ => 0,
        };
        // Gold accumulated from the current node to `target` (each node's own gold included, the
        // current node's only its pending in-combat reward), over the best/worst route.
        return RouteExtremum(current, target, forward, GoldAt, max, currentPendingGold);
    }

    // Rest site: the full list of options available here, which depends on the player's relics,
    // quests and party. Built from the game's own RestSiteOption.Generate (Heal + Smith always,
    // Mend in multiplayer, and Dig/Lift/Cook/Kindle/Clone/Hatch — plus v0.113.0's Evolve (Byrdpip)
    // and Restore (Wuppy) — added by their relics, cards, or enchantments via the
    // ModifyRestSiteOptions hook; v0.115.0 moved Clone from Pael's Growth to the Clone enchantment,
    // which this picks up unchanged), so any option the game would offer here appears, each with a
    // concise value. Generate is side-effect free — the option constructors and every hook listener
    // only build/filter the list. Options that exist but can't be taken right now (Smith with
    // nothing upgradable, Cook with fewer than two removable cards) are greyed, like the rest screen.
    private static string BuildRest(Player player)
    {
        List<string> items = new();
        foreach (RestSiteOption option in RestSiteOption.Generate(player))
        {
            string name = option.Title.GetFormattedText();
            string detail = RestOptionDetail(option, player);
            string item = detail.Length > 0 ? LabelValue(name, detail) : name;
            if (!option.IsEnabled)
            {
                item = $"[color=#888888]{Loc("OPTION_UNAVAILABLE", ("Item", item))}[/color]";
            }
            items.Add(item);
        }
        return string.Join("\n", Section(Loc("OPTIONS"), items));
    }

    // A short, accurate value for each rest-site option. Unknown (e.g. future) options fall back to
    // just their name, so the list stays complete even if the game adds new ones.
    private static string RestOptionDetail(RestSiteOption option, Player player)
    {
        switch (option.OptionId)
        {
            case "HEAL":
                // The heal number already folds in heal-amount relics/modifiers (Regal Pillow,
                // Night Terrors) through ModifyRestSiteHealAmount, so we surface only what each rest
                // EXTRA adds on top — potions, a card, max HP. We still ask the game's own
                // ModifyExtraRestSiteHealText hook which contributors are active (so future/modded
                // ones aren't lost), but render each as a short label via ConciseHealExtra instead of
                // the game's full sentence (which repeats the relic name and ends in a period).
                string heal = Loc("REST_HEAL_DETAIL", ("Hp", (int)HealRestSiteOption.GetHealAmount(player)));
                List<string> healExtras = Hook
                    .ModifyExtraRestSiteHealText(player.RunState, player, Array.Empty<LocString>())
                    .Select(ConciseHealExtra)
                    .Where(s => s.Length > 0)
                    .ToList();
                return healExtras.Count > 0 ? $"{heal}, {string.Join(", ", healExtras)}" : heal;
            case "MEND":
                return Loc("REST_MEND");
            case "SMITH":
                // Always one card: v0.111.0's settable SmithCount was never raised by anything, and
                // v0.113.0 removed it.
                return Loc("REST_SMITH_ONE");
            case "COOK":
                return Loc("REST_COOK", ("MaxHp", CookMaxHpGain));
            case "DIG":
            case "HATCH":
                return Loc("REST_GAIN_RELIC");
            case "LIFT":
                int liftsLeft = player.GetRelic<Girya>() is { } girya ? Girya.maxLifts - girya.TimesLifted : 0;
                return Loc("REST_LIFT", ("Left", liftsLeft));
            case "CLONE":
                return Loc("REST_CLONE");
            case "KINDLE":
                return Loc("REST_KINDLE");
            case "EVOLVE":
                return EvolveDetail(player);
            case "RESTORE":
                return RestoreDetail(player);
            default:
                return string.Empty;
        }
    }

    // v0.113.0 rest options from beta-only relics (Byrdine, Wuppy), so those types are resolved by
    // name; the options themselves only ever appear on that branch. Both details are built from the
    // game's own localized relic titles plus existing keys, so they need no new translations.
    private static readonly Type? ByrdineType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Models.Relics.Byrdine");
    private static readonly Type? WuppyType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Models.Relics.Wuppy");
    private static readonly PropertyInfo? WuppyCurrentHp = WuppyType == null ? null : AccessTools.Property(WuppyType, "CurrentHp");
    private static readonly PropertyInfo? WuppyMaxHp = WuppyType == null ? null : AccessTools.Property(WuppyType, "MaxHp");

    // Evolve replaces the 6-Swoop Byrdpip with Byrdine: "Byrdpip → Byrdine".
    private static string EvolveDetail(Player player)
    {
        if (player.GetRelic<Byrdpip>() is not { } byrdpip || ByrdineType == null
            || ModelDb.GetByIdOrNull<RelicModel>(ModelDb.GetId(ByrdineType)) is not { } byrdine)
        {
            return string.Empty;
        }
        return $"{byrdpip.Title.GetFormattedText()} → {byrdine.Title.GetFormattedText()}";
    }

    // Restore heals Wuppy (the pet relic) to full: "Wuppy +23 HP". Unavailable at full HP, where
    // there's nothing to add.
    private static string RestoreDetail(Player player)
    {
        if (WuppyType == null || WuppyCurrentHp == null || WuppyMaxHp == null
            || player.Relics.FirstOrDefault(r => WuppyType.IsInstanceOfType(r)) is not { } wuppy)
        {
            return string.Empty;
        }
        int missing = (int)WuppyMaxHp.GetValue(wuppy)! - (int)WuppyCurrentHp.GetValue(wuppy)!;
        return missing > 0 ? $"{wuppy.Title.GetFormattedText()} {Loc("REST_HEAL_DETAIL", ("Hp", missing))}" : string.Empty;
    }

    // Cook's max-HP gain differs across game branches (v0.109.0 nerfed it from 9 to 5). The value
    // only exists as a private const the game inlines, so it is keyed off the game version.
    // Rebalances need a new threshold here — the per-update decompile sweep is what catches those.
    private static readonly int CookMaxHpGain = GameVersionHelper.CompareTo(0, 109, 0) < 0 ? 9 : 5;

    // A concise label for one heal extra reported by ModifyExtraRestSiteHealText, keyed off the
    // contributing relic/modifier (LocEntryKey is "<ID>.additionalRestSiteHealText"). The game's own
    // text is a full sentence that names the relic and ends in a period; we swap in a short noun
    // phrase matching the other rest-option details. Returns "" to drop an extra already reflected in
    // the heal number: Regal Pillow's bonus heal, and Night Terrors (which heals to full — only its
    // max-HP cost is worth a line). An unrecognized contributor (a future or modded relic) falls back
    // to the game's text so it still shows rather than silently vanishing.
    private static string ConciseHealExtra(LocString extra)
    {
        // LocEntryKey is "<ID>.additionalRestSiteHealText".
        switch (extra.LocEntryKey.Split('.')[0])
        {
            case "REGAL_PILLOW":
                return string.Empty; // bonus heal already in the heal number
            case "TINY_MAILBOX":
                return Loc("REST_HEAL_POTIONS");
            case "DREAM_CATCHER":
                return Loc("REST_HEAL_CARD");
            case "STONE_HUMIDIFIER":
                return Loc("REST_HEAL_MAX_HP");
            case "NIGHT_TERRORS":
                return Loc("REST_HEAL_NIGHT_TERRORS");
            default:
                return extra.GetFormattedText(); // unknown contributor — keep the game's text
        }
    }

    // The potion chance that was in effect at a past combat node, reconstructed for the history
    // tooltip. The potion pity is a single per-player value that starts at 0.4 and moves ±0.1 each
    // rolled combat (down on a potion, up otherwise; PotionRewardOdds), so replaying every recorded
    // combat in order recovers the value before any node's roll. The pity isn't stored per node,
    // but whether a combat's roll dropped a potion is — a PotionChoices entry on that node beyond
    // any the event guaranteed regardless of the roll (Punch Off's fight adds one such potion) —
    // which is exactly the ±0.1 signal. Combats that generate no reward set at all (the encounter's
    // ShouldGiveRewards is false, e.g. Battleworn Dummy's practice fights) never roll and are not
    // combat nodes here. White Beast Statue is modeled explicitly: it forces its owner's combat
    // potion rewards, and from v0.109.0 a forced roll leaves the pity untouched (see
    // ForcedPotionSkipsPity), so the replay skips those combats on that branch and reports the
    // node as `forced` so the renderer can label the drop guaranteed instead of quoting a chance.
    // Statue gains, losses, and even a wax (Toybox-granted) statue's scheduled melt are all read
    // or reproduced from the history walk (see StatuePityModel). To guard against anything the
    // model still doesn't capture (first-run tutorial rewards that skip the roll, a future relic
    // that overrides the pity, ...), we replay the whole run and only trust the result if its end
    // state reproduces the live pity value; otherwise we show nothing rather than a wrong number.
    // Returns null when `target` isn't a recorded rolling combat node or the checksum fails.
    public static (float chance, bool rollHit, bool hasGuaranteedPotion, bool forced)? HistoricalPotionInfo(IRunState runState, MapPointHistoryEntry target, ulong playerId)
    {
        // Blitz potions are fixed per room (no pity roll), so there's no chance to report — the
        // vanilla history rows already list the potion when the room gave one.
        if (!ColinsPatchKitConfig.ShowPotionChances || BranchCompat.IsBlitz(runState))
        {
            return null;
        }
        Player? player = runState.Players.FirstOrDefault(p => p.NetId == playerId);
        if (player == null)
        {
            return null;
        }
        // The current, still-pending combat hasn't rolled yet, so it must not advance the pity.
        MapPointHistoryEntry? pending = IsCurrentRoomPotionPending(runState)
            ? runState.GetHistoryEntryFor(runState.MapLocation)
            : null;
        // That same pending combat has no outcome to report yet, so don't render a (necessarily
        // "No potion") historical line for it — its expected potion chance is shown by the inserted
        // expected-rewards block instead (RenderExpectedRewardsIntoHistory). The lone exception is
        // the final act's boss, which rolls no potion and gets no block, so its node simply shows no
        // potion info — correct, since there's nothing to report.
        if (pending != null && ReferenceEquals(target, pending))
        {
            return null;
        }

        const float step = 0.1f;
        const float eliteBonus = PotionRewardOdds.eliteBonus * 0.5f;
        float pity = 0.4f; // PotionRewardOdds base
        float? targetChance = null;
        bool targetForced = false;
        // Statue state walks with the replay: melts tick before a node's roll, while the node's
        // own relic picks (which happen after its reward roll) fold in afterwards.
        StatuePityModel statue = new();
        foreach (IReadOnlyList<MapPointHistoryEntry> act in runState.MapPointHistory)
        {
            foreach (MapPointHistoryEntry entry in act)
            {
                statue.OnNodeCombats(entry);
                RoomType? combat = RollingCombatRoomType(entry);
                if (combat != null)
                {
                    if (entry == target)
                    {
                        targetChance = pity + (combat == RoomType.Elite ? eliteBonus : 0f);
                        targetForced = statue.Held;
                    }
                    if (entry != pending && !(statue.Held && ForcedPotionSkipsPity))
                    {
                        pity += PotionRollHit(entry, playerId) ? -step : step;
                    }
                }
                statue.OnNodeEnd(entry, playerId);
            }
        }
        if (targetChance == null)
        {
            return null;
        }
        if (Mathf.Abs(pity - player.PlayerOdds.PotionReward.CurrentValue) > 0.001f)
        {
            return null; // our replay disagrees with the live pity — don't show a guess
        }
        return (targetChance.Value, PotionRollHit(target, playerId), GuaranteedEventPotionCount(target) > 0, targetForced);
    }

    // The Punch Off event's fight encounter, whose reward set carries one potion the event
    // guarantees on top of the normal roll.
    private static readonly ModelId PunchOffEncounterId = ModelDb.GetId(typeof(PunchOffEventEncounter));

    // White Beast Statue forces its owner's combat potion rewards (the only
    // ShouldForcePotionReward implementer as of v0.113.0). From v0.109.0 a forced reward
    // returns before the pity bookkeeping (PotionRewardOdds.Roll), so forced combats must not
    // step the replayed pity on that branch; on v0.107 the forced roll still steps it as usual.
    private static readonly ModelId WhiteBeastStatueId = ModelDb.GetId(typeof(WhiteBeastStatue));
    private static readonly bool ForcedPotionSkipsPity = GameVersionHelper.CompareTo(0, 109, 0) >= 0;

    // Tracks whether the player's potion rolls are forced by White Beast Statue at each point of
    // the history walk. Every acquisition and loss path the game has is in the recorded history:
    // RelicCmd.Obtain logs every relic gain — chest, shop, reward or event — into its node's
    // RelicChoices, RelicCmd.Remove logs into RelicsRemoved (the relic trader routes through
    // both; Replace too), and the one remaining path, RelicCmd.Melt (Toybox reclaiming a wax
    // relic it granted), follows a schedule this model reproduces: Toybox melts the first
    // surviving wax relic — relic-list order, i.e. the order they were picked, recorded in
    // RelicChoices right after the TOY_BOX entry on its pickup node — after every
    // DynamicVars["Combats"] combat ends since pickup. AfterCombatEnd fires per combat room
    // (reward-less fights included) and precedes the room's reward roll, so a melt takes effect
    // for its own combat's roll.
    private sealed class StatuePityModel
    {
        private static readonly ModelId ToyBoxId = ModelDb.GetId(typeof(ToyBox));
        private static readonly int CombatsPerMelt =
            ModelDb.GetByIdOrNull<RelicModel>(ToyBoxId)?.DynamicVars["Combats"].IntValue ?? 3;

        private bool _permanentStatue;
        private bool _toyBoxActive;
        private int _combatsSinceToyBox;
        // The Toybox's surviving wax relics in melt order; the statue forces rolls while it is
        // either held permanently or still waiting in this queue.
        private readonly List<ModelId> _waxQueue = new();

        public bool Held => _permanentStatue || _waxQueue.Contains(WhiteBeastStatueId);

        // Ticks the Toybox melt schedule for this node's combats; call before replaying the
        // node's potion roll, since melts land before their own combat's roll.
        public void OnNodeCombats(MapPointHistoryEntry entry)
        {
            if (!_toyBoxActive)
            {
                return;
            }
            foreach (MapPointRoomHistoryEntry room in entry.Rooms)
            {
                if (room.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss))
                {
                    continue;
                }
                _combatsSinceToyBox++;
                if (_combatsSinceToyBox % CombatsPerMelt == 0 && _waxQueue.Count > 0)
                {
                    _waxQueue.RemoveAt(0);
                }
            }
        }

        // Folds in the gains and losses recorded on this node; call after replaying its roll (a
        // node's relic picks happen after its reward roll). A statue picked among the Toybox's
        // offer is wax and joins the melt queue; picked anywhere else it is permanent. Removals
        // shift the melt schedule for whatever wax relics survive.
        public void OnNodeEnd(MapPointHistoryEntry entry, ulong playerId)
        {
            PlayerMapPointHistoryEntry? stats = entry.PlayerStats.FirstOrDefault(s => s.PlayerId == playerId);
            if (stats == null)
            {
                return;
            }
            bool afterToyBox = false;
            foreach (ModelChoiceHistoryEntry choice in stats.RelicChoices)
            {
                if (!choice.wasPicked)
                {
                    continue;
                }
                if (choice.choice == ToyBoxId)
                {
                    _toyBoxActive = true;
                    _combatsSinceToyBox = 0;
                    afterToyBox = true;
                }
                else if (afterToyBox)
                {
                    _waxQueue.Add(choice.choice);
                }
                else if (choice.choice == WhiteBeastStatueId)
                {
                    _permanentStatue = true;
                }
            }
            foreach (ModelId removed in stats.RelicsRemoved)
            {
                if (removed == WhiteBeastStatueId)
                {
                    _permanentStatue = false;
                }
                _waxQueue.Remove(removed);
            }
        }
    }

    // The type of the (first) combat room at a node whose reward set rolls the potion pity, or null
    // if the node has no such room. Monster, Elite and Boss rooms all roll
    // (RewardsSet.RollForPotionAndAddTo) — except combats whose encounter opts out of rewards
    // entirely (ShouldGiveRewards is false, e.g. Battleworn Dummy's practice fights): those build no
    // reward set, so no roll happens and the pity doesn't move.
    private static RoomType? RollingCombatRoomType(MapPointHistoryEntry entry)
    {
        foreach (MapPointRoomHistoryEntry room in entry.Rooms)
        {
            if (room.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss))
            {
                continue;
            }
            // Combat rooms record their encounter's model id. An id that no longer resolves (an
            // encounter removed by a game update) is assumed to roll, as before this check existed;
            // the checksum in HistoricalPotionInfo catches that guess when it's wrong.
            if (room.ModelId is { } id && ModelDb.GetByIdOrNull<EncounterModel>(id) is { ShouldGiveRewards: false })
            {
                continue;
            }
            return room.RoomType;
        }
        return null;
    }

    // How many potions an event guaranteed into this node's combat reward set regardless of the
    // pity roll. Punch Off's "Fight" adds exactly one (the only event combat with a potion in its
    // extra rewards as of v0.110.1); everything else adds none.
    private static int GuaranteedEventPotionCount(MapPointHistoryEntry entry)
    {
        return entry.Rooms.Any(room => room.ModelId == PunchOffEncounterId) ? 1 : 0;
    }

    // Whether the combat's potion pity roll succeeded at this node: a potion choice was recorded
    // (whether taken or skipped) beyond any the event guaranteed regardless of the roll.
    private static bool PotionRollHit(MapPointHistoryEntry entry, ulong playerId)
    {
        PlayerMapPointHistoryEntry? stats = entry.PlayerStats.FirstOrDefault(s => s.PlayerId == playerId);
        return (stats?.PotionChoices.Count ?? 0) > GuaranteedEventPotionCount(entry);
    }

    // Renders the historical potion outcome into a combat node's history tooltip. Normally: if the
    // roll dropped a potion, tag its reward row with the chance ("... (40% chance)"); otherwise add
    // a red "No potion (40% chance)" line in the rewards area. When the node's event also
    // guaranteed a potion (Punch Off's fight), a hit leaves two potion rows that can't truly be
    // told apart — the rows render in the order the player took them, not the order they were
    // granted — so the first is arbitrarily labeled as the guaranteed one and the second carries
    // the chance tag; a miss leaves only the guaranteed potion, which gets tagged as such next to
    // the usual red missed-roll line. When the roll itself was forced (White Beast Statue), a
    // chance percentage would be meaningless, so every potion row is tagged guaranteed instead.
    public static void RenderHistoricalPotion(NMapPointHistoryHoverTip tip, float chance, bool rollHit, bool hasGuaranteedPotion, bool forced)
    {
        string chancePct = Pct(chance);
        if (forced)
        {
            string guaranteed = " " + Loc("POTION_GUARANTEED_SUFFIX");
            if (TagPotionRows(tip, hasGuaranteedPotion ? new[] { guaranteed, guaranteed } : new[] { guaranteed }) < 1)
            {
                // Defensive: no potion row was found — at least state the drop as a plain line.
                AppendPotionLineToHistoryTip(tip, Loc("POTION"));
            }
            return;
        }
        if (hasGuaranteedPotion)
        {
            if (rollHit)
            {
                if (TagPotionRows(tip, " " + Loc("POTION_GUARANTEED_SUFFIX"), " " + Loc("POTION_CHANCE_SUFFIX", ("Chance", chancePct))) < 2)
                {
                    // Defensive: both rows weren't found — at least state the chance as a plain line.
                    AppendPotionLineToHistoryTip(tip, Loc("POTION_CHANCE", ("Chance", chancePct)));
                }
            }
            else
            {
                TagPotionRows(tip, " " + Loc("POTION_GUARANTEED_SUFFIX"));
                AppendRewardRow(tip, $"[img=top]{PotionIconPath}[/img][color=#{MissingRewardColorHex}]{Loc("NO_POTION", ("Chance", chancePct))}[/color]");
            }
        }
        else if (rollHit)
        {
            if (TagPotionRows(tip, " " + Loc("POTION_CHANCE_SUFFIX", ("Chance", chancePct))) < 1)
            {
                // Defensive: the potion row wasn't found — show a plain line instead.
                AppendPotionLineToHistoryTip(tip, Loc("POTION_CHANCE", ("Chance", chancePct)));
            }
        }
        else
        {
            AppendRewardRow(tip, $"[img=top]{PotionIconPath}[/img][color=#{MissingRewardColorHex}]{Loc("NO_POTION", ("Chance", chancePct))}[/color]");
        }
    }

    // Appends the i-th suffix to the i-th potion line (the rows carrying the potion icon), walking
    // the obtained then the skipped reward rows in display order. Extra potion lines beyond the
    // given suffixes stay untagged. Returns how many suffixes were applied.
    private static int TagPotionRows(NMapPointHistoryHoverTip tip, params string[] suffixes)
    {
        int applied = 0;
        foreach (string container in new[] { "%RewardRows", "%SkippedRows" })
        {
            Control? rows = tip.GetNodeOrNull<Control>(container);
            if (rows == null)
            {
                continue;
            }
            foreach (RichTextLabel label in rows.GetChildren().OfType<RichTextLabel>())
            {
                if (!label.Text.Contains(PotionIconMarker))
                {
                    continue;
                }
                string[] lines = label.Text.Split('\n');
                bool changed = false;
                for (int i = 0; i < lines.Length && applied < suffixes.Length; i++)
                {
                    if (lines[i].Contains(PotionIconMarker))
                    {
                        lines[i] += suffixes[applied++];
                        changed = true;
                    }
                }
                if (changed)
                {
                    label.Text = string.Join("\n", lines);
                }
                if (applied >= suffixes.Length)
                {
                    return applied;
                }
            }
        }
        return applied;
    }

    // Adds a line into the obtained-rewards rows (revealing the section if needed); falls back to the
    // combat-stats label.
    private static void AppendRewardRow(NMapPointHistoryHoverTip tip, string text)
    {
        RichTextLabel? row = tip.GetNodeOrNull<Control>("%RewardRows")?.GetChildren().OfType<RichTextLabel>().FirstOrDefault();
        if (row == null)
        {
            AppendPotionLineToHistoryTip(tip, text);
            return;
        }
        if (tip.GetNodeOrNull<Control>("%RewardStats") is { } container)
        {
            container.Visible = true;
        }
        row.Text = string.IsNullOrEmpty(row.Text) ? $"\t{text}" : $"{row.Text}\n\t{text}";
    }

    // Appends a plain line to the history tooltip's combat-stats label (falling back to the player-
    // stats label), making it visible. Used as a defensive fallback by the potion renderer.
    public static void AppendPotionLineToHistoryTip(NMapPointHistoryHoverTip tip, string potionLine)
    {
        RichTextLabel? label = tip.GetNodeOrNull<RichTextLabel>("%CardStats")
            ?? tip.GetNodeOrNull<RichTextLabel>("%PlayerStats");
        if (label == null)
        {
            return;
        }
        label.Text = string.IsNullOrEmpty(label.Text) ? potionLine : label.Text + "\n" + potionLine;
        label.Visible = true;
    }

    // Reachable iff there's a forward path (via Children) from the current node to the target.
    // At the start of an act (no current node) or with a free-travel relic, everything's reachable.
    private static bool IsReachable(IRunState runState, MapPoint target)
    {
        // At the start of an act (no current node) or with a free-travel relic, everything's reachable.
        if (runState.CurrentMapPoint == null || Hook.ShouldAllowFreeTravel(runState))
        {
            return true;
        }
        return ForwardReachable(runState, out _).Contains(target);
    }

    // The elites this node can be, deduced from player-knowable information only. The game deals
    // elites from a grab bag: the act's generated elite sequence is built by shuffling the full
    // pool, dealing it out, and refilling once empty (ActModel.GenerateRooms), and elite fights
    // consume it in order (RoomSet.NextEliteEncounter). Every draw also avoids the elite drawn just
    // before it and anything sharing an EncounterTag with it, falling back to any bag entry only
    // when none qualifies (ActModel.AddWithoutRepeatingTags). Two rules a player can apply to their
    // own fight history follow:
    //   - Each cycle of poolSize consecutive elite fights contains each elite at most once, so an
    //     elite fought this cycle can't reappear until the cycle completes.
    //   - The first fight of a new cycle (a full bag) can't repeat the elite that ended the last
    //     one, so with a 3-elite pool the 4th elite is never the 3rd.
    // The node's fight may land at several sequence positions depending on route, so the shown set
    // is the union of what's possible at each. As with normal encounters (see GetEnemyBody), we
    // never read the generated sequence's *composition* — that would leak hidden per-run RNG state.
    private static List<string> GetPossibleEliteNames(IRunState runState, MapPoint target)
    {
        return EncounterNames(
            runState.Act?.AllEliteEncounters ?? Enumerable.Empty<EncounterModel>(),
            EliteExclusions(runState, target));
    }

    // The elite ids `target`'s fight provably can't be — empty when nothing can be ruled out.
    private static HashSet<string> EliteExclusions(IRunState runState, MapPoint target)
    {
        HashSet<string> none = new();
        Dictionary<string, EncounterModel> pool = new();
        foreach (EncounterModel e in runState.Act?.AllEliteEncounters ?? Enumerable.Empty<EncounterModel>())
        {
            if (e != null)
            {
                pool.TryAdd(e.Id.Entry, e);
            }
        }
        (int min, int max)? bounds = EliteDepthBounds(runState, target);
        if (pool.Count == 0 || bounds == null)
        {
            return none;
        }
        List<string> fought = FoughtEliteIdsInOrder(runState);
        // Only the sequence's *length* is read here (a fixed 15 in ActModel.GenerateRooms, used as
        // the fallback when the room set is unreadable), never its contents.
        int sequenceLength = GetRooms(runState)?.eliteEncounters.Count ?? 15;
        HashSet<string> possible = new();
        for (int depth = Math.Max(1, bounds.Value.min); depth <= bounds.Value.max; depth++)
        {
            possible.UnionWith(PossibleElitesAt(fought.Count + depth - 1, fought, pool, sequenceLength));
            if (possible.Count >= pool.Count)
            {
                return none;
            }
        }
        return pool.Keys.Where(id => !possible.Contains(id)).ToHashSet();
    }

    // The elite ids that can sit at 0-based `index` of the act's generated elite sequence, given
    // the elites fought so far (`fought[i]` is entry i). A sound over-approximation: it never drops
    // an elite the game could deal there.
    private static HashSet<string> PossibleElitesAt(
        int index, List<string> fought, Dictionary<string, EncounterModel> pool, int sequenceLength)
    {
        if (index < fought.Count)
        {
            return new HashSet<string> { fought[index] };
        }
        if (index >= sequenceLength)
        {
            return pool.Keys.ToHashSet(); // fights past the end wrap to the start: no adjacency rules
        }
        int cycleStart = index - index % pool.Count;
        // Elites already fought this cycle were removed from the bag.
        HashSet<string> candidates = pool.Keys.ToHashSet();
        candidates.ExceptWith(fought.Skip(cycleStart));
        // The no-repeat/no-shared-tag rule against the previous entry is only safe to apply when we
        // know the bag's exact contents at this draw (a fresh cycle, or every earlier draw this
        // cycle fought): otherwise its fallback could deal an excluded elite from a bag we can't see.
        bool bagKnown = index == cycleStart || index == fought.Count;
        if (index == 0 || !bagKnown)
        {
            return candidates;
        }
        HashSet<string> result = new();
        foreach (string prevId in PossibleElitesAt(index - 1, fought, pool, sequenceLength))
        {
            pool.TryGetValue(prevId, out EncounterModel? prev);
            List<string> allowed = candidates
                .Where(id => id != prevId && (prev == null || !pool[id].SharesTagsWith(prev)))
                .ToList();
            result.UnionWith(allowed.Count > 0 ? allowed : candidates);
        }
        return result;
    }

    // The elite encounter ids fought this act, oldest first — duplicates kept, because the cycle
    // math needs the sequence, not the set.
    private static List<string> FoughtEliteIdsInOrder(IRunState runState)
    {
        List<string> fought = new();
        int act = runState.CurrentActIndex;
        if (act < 0 || act >= runState.MapPointHistory.Count)
        {
            return fought;
        }
        foreach (MapPointHistoryEntry node in runState.MapPointHistory[act])
        {
            foreach (MapPointRoomHistoryEntry room in node.Rooms)
            {
                if (room.RoomType == RoomType.Elite && room.ModelId != null)
                {
                    fought.Add(room.ModelId.Entry);
                }
            }
        }
        return fought;
    }

    // How many elite fights deep this node could be, as a min/max over every forward route from
    // the current node (target inclusive, current exclusive — 1 means guaranteed the very next
    // elite fought). Null when the target isn't forward-reachable. Definite Elite nodes count on
    // both bounds; an unresolved "?" can only resolve to an elite when the run's unknown-node
    // odds allow it at all (base odds are "never" — only the Deadly Events modifier raises them),
    // in which case it counts as a maybe-elite on the max.
    private static (int min, int max)? EliteDepthBounds(IRunState runState, MapPoint target)
    {
        HashSet<MapPoint> reachable = ForwardReachable(runState, out MapPoint? current);
        if (current == null || !reachable.Contains(target))
        {
            return null;
        }
        bool unknownMayBeElite = runState.Odds.UnknownMapPoint.EliteOdds >= 0f;
        static int ElitesMin(MapPoint node) => node.PointType == MapPointType.Elite ? 1 : 0;
        int ElitesMax(MapPoint node) =>
            node.PointType == MapPointType.Elite
                || (unknownMayBeElite && node.PointType == MapPointType.Unknown) ? 1 : 0;
        return (RouteExtremum(current, target, reachable, ElitesMin, wantMax: false, 0),
            RouteExtremum(current, target, reachable, ElitesMax, wantMax: true, 0));
    }

    // The enemies this node could be, deduced from player-knowable information only: the act's
    // easy/hard pools (fixed public data), which encounters were already fought this act (the
    // player was there), and the game's no-adjacent-shared-EncounterTag rule for the generated
    // encounter order (as of v0.108.0 that includes "never two Slime- or Snapping-Jaxfruit-
    // containing encounters in a row"). We deliberately do NOT read the act's generated order
    // (RoomSet.normalEncounters): the game picks fights by walking that pre-shuffled list, so
    // naming the exact upcoming entry would leak hidden per-run RNG state no vanilla player can
    // know — surfacing the game's *rules* is fair, reading its *shuffle* is an oracle (see the
    // README's "does not impact gameplay" promise). The tag rule is therefore applied only where
    // a player could apply it themselves: when this node is guaranteed to be the very next
    // normal combat on every route, it can't share a tag with the normal fight just fought
    // (consecutive normal fights are adjacent generated entries — elites and events in between
    // don't consume normal-list slots). Once the pool has cycled, neighbors are no longer
    // generation-adjacent and the deduction lapses — which is exactly when the unfought set is
    // empty and EncounterNames falls back to the full pool, skipping the exclusion.
    //
    // The first NumberOfWeakEncounters normal combats of an act use the easy pool, the rest the
    // hard pool — so which pool THIS node uses depends on how many normal combats precede it,
    // which varies by route ("?" nodes count as a maybe-combat, widening the uncertainty). Only
    // show one pool when every route guarantees it; otherwise show both.
    private static List<string> GetEnemyBody(IRunState runState, MapPoint target)
    {
        HashSet<string> fought = CollectFoughtIds(runState, RoomType.Monster, allActs: false);
        (int min, int max)? bounds = MonsterDepthBounds(runState, target);

        // Guaranteed-next node: candidates sharing a tag with the just-fought normal encounter
        // are impossible (deduction a player can make from the fight they just had).
        EncounterModel? justFought = bounds is (1, 1) ? LastFoughtNormalEncounter(runState) : null;
        Func<EncounterModel, bool>? impossibleNext =
            justFought == null ? null : e => e.SharesTagsWith(justFought);

        List<string> easy = EncounterNames(
            runState.Act?.AllWeakEncounters ?? Enumerable.Empty<EncounterModel>(), fought, impossibleNext);
        List<string> hard = EncounterNames(
            runState.Act?.AllRegularEncounters ?? Enumerable.Empty<EncounterModel>(), fought, impossibleNext);

        bool showEasy = true;
        bool showHard = true;
        int? weakCount = GetWeakEncounterCount(runState);
        if (weakCount.HasValue && bounds.HasValue)
        {
            int done = GetNormalsFought(runState);
            int indexMin = done + bounds.Value.min; // earliest this node could be the Nth normal combat
            int indexMax = done + bounds.Value.max; // latest
            if (indexMax <= weakCount.Value)
            {
                showHard = false; // every route keeps it within the easy pool
            }
            else if (indexMin > weakCount.Value)
            {
                showEasy = false; // every route pushes it past the easy pool
            }
        }

        List<string> body = new();
        if (showEasy)
        {
            body.AddRange(Section(Loc("EASY_POOL"), easy));
        }
        if (showHard)
        {
            body.AddRange(Section(Loc("HARD_POOL"), hard));
        }
        return body;
    }

    // The most recent normal encounter fought this act (elites track separately), resolved
    // against the act's pools; null when none has been fought or the id isn't a pool encounter.
    private static EncounterModel? LastFoughtNormalEncounter(IRunState runState)
    {
        int act = runState.CurrentActIndex;
        if (act < 0 || act >= runState.MapPointHistory.Count)
        {
            return null;
        }
        string? lastId = null;
        foreach (MapPointHistoryEntry node in runState.MapPointHistory[act])
        {
            foreach (MapPointRoomHistoryEntry room in node.Rooms)
            {
                if (room.RoomType == RoomType.Monster && room.ModelId != null)
                {
                    lastId = room.ModelId.Entry;
                }
            }
        }
        if (lastId == null)
        {
            return null;
        }
        return (runState.Act?.AllWeakEncounters ?? Enumerable.Empty<EncounterModel>())
            .Concat(runState.Act?.AllRegularEncounters ?? Enumerable.Empty<EncounterModel>())
            .FirstOrDefault(e => e != null && e.Id.Entry == lastId);
    }

    // How many normal combats have already been fought this act (the easy/hard cutoff counts from
    // the act's first normal combat).
    private static int GetNormalsFought(IRunState runState)
    {
        RoomSet? rooms = GetRooms(runState);
        if (rooms != null)
        {
            return rooms.normalEncountersVisited;
        }
        int count = 0;
        int act = runState.CurrentActIndex;
        if (act >= 0 && act < runState.MapPointHistory.Count)
        {
            foreach (MapPointHistoryEntry node in runState.MapPointHistory[act])
            {
                count += node.Rooms.Count(r => r.RoomType == RoomType.Monster);
            }
        }
        return count;
    }

    // The min and max number of normal combats on any route from the current node to the target
    // (target inclusive, current exclusive). Definite Monster nodes count 1 on both bounds; "?"
    // nodes count 0 toward the min and 1 toward the max (they might resolve to a combat). Null if
    // the target isn't forward-reachable.
    private static (int min, int max)? MonsterDepthBounds(IRunState runState, MapPoint target)
    {
        HashSet<MapPoint> reachable = ForwardReachable(runState, out MapPoint? current);
        if (current == null || !reachable.Contains(target))
        {
            return null;
        }
        // Definite Monster nodes count on both bounds; an unresolved "?" might become one (max only).
        static int MonstersMin(MapPoint node) => node.PointType == MapPointType.Monster ? 1 : 0;
        static int MonstersMax(MapPoint node) =>
            node.PointType is MapPointType.Monster or MapPointType.Unknown ? 1 : 0;
        // Target inclusive, current exclusive (RouteExtremum gives current the value 0).
        return (RouteExtremum(current, target, reachable, MonstersMin, wantMax: false, 0),
            RouteExtremum(current, target, reachable, MonstersMax, wantMax: true, 0));
    }

    // Lasting Candy's every-other-combat counter, resolved for both game branches the shipped
    // dll supports: the v0.108 beta renamed CombatsSeen to CombatRewardsSeen (it now ticks per
    // combat *card reward* offered rather than per combat end, but options are generated before
    // the tick, so the parity math below is identical on both). Reflection, not a compile-time
    // reference — a direct property access would fail to JIT on the branch that lacks it.
    private static readonly PropertyInfo? LastingCandyCounter =
        AccessTools.Property(typeof(LastingCandy), "CombatRewardsSeen")
        ?? AccessTools.Property(typeof(LastingCandy), "CombatsSeen");

    // The combat card-reward line. Lasting Candy appends an extra Power-card option to the reward
    // every other combat — exactly when the combat's 1-based index (its counter after that combat)
    // is even; monster/elite/boss fights all carry a card reward, so counting combat nodes
    // predicts it on both branches. When it will fire for this node's combat we show "+ Power".
    // If the parity isn't fixed — the number of combats you clear before this node varies by
    // route or includes an unresolved "?" — the Power gets an asterisk (it may or may not fire).
    // `rarity` is the reward's guaranteed rarity when the room fixes one (bosses), shown as
    // "Card reward (Rare)"; null for a rolled rarity. Lasting Candy's extra Power option is separate
    // from that guarantee, so it reads "Card reward (Rare) + Power".
    private static string CardRewardLine(IRunState runState, Player player, MapPoint target, CardRarity? rarity = null)
    {
        string plain = rarity is { } r ? Loc("CARD_REWARD_RARITY", ("Rarity", RarityText(r))) : Loc("CARD_REWARD");
        string power = rarity is { } r2 ? Loc("CARD_REWARD_RARITY_POWER", ("Rarity", RarityText(r2))) : Loc("CARD_REWARD_POWER");
        LastingCandy? candy = player.GetRelic<LastingCandy>();
        if (candy == null)
        {
            return plain;
        }
        if (LastingCandyCounter == null // future rename: can't predict, mark uncertain
            || CombatsBeforeBounds(runState, target) is not { } before || before.min != before.max)
        {
            return power + "*";
        }
        int counter = (int)LastingCandyCounter.GetValue(candy)! + PendingCurrentCombatTick(runState, target);
        bool fires = (counter + before.min + 1) % 2 == 0;
        return fires ? power : plain;
    }

    // The game's own localized rarity name ("Common", "Rare", ...).
    private static string RarityText(CardRarity rarity) => rarity.ToLocString().GetFormattedText();

    // The Big Game Hunter run modifier (custom/daily runs) restricts elite card rewards to Rare: it
    // switches their odds to Uniform and filters the pool to Rare cards
    // (BigGameHunter.ModifyCardRewardCreationOptions; identical on both game branches). Blitz builds
    // its elite card reward without the elite-encounter odds the modifier keys on, so it's untouched.
    private static bool HasBigGameHunter(IRunState runState) => runState.Modifiers.OfType<BigGameHunter>().Any();

    // White Star's extra elite card reward is generated as a boss reward
    // (CardCreationOptions.ForRoom(Owner, RoomType.Boss)), so it is always Rare — Blitz included,
    // since the relic adds it on top of whatever the room grants.
    private static string WhiteStarRewardLine() =>
        Loc("EXTRA_CARD_REWARD_RARITY", ("Rarity", RarityText(CardRarity.Rare)));

    // The candy's counter ticks when a combat's rewards are offered — after the fight ends — so
    // while the map is open mid-combat the current fight's tick is still pending: it will land
    // before any FUTURE node's reward, but is in neither the counter nor CombatsBeforeBounds
    // (which only counts nodes between current and target). Without this correction the parity
    // is off by one for every future node hovered during a fight, on both game branches (v0.107
    // ticks at AfterCombatEnd, v0.108+ at BeforeCombatRewardOffered — both after IsInProgress
    // drops). The current node itself never gets the correction: its own reward IS the pending
    // tick, and reads the counter as-is.
    private static int PendingCurrentCombatTick(IRunState runState, MapPoint target)
    {
        if (!CombatManager.Instance.IsInProgress)
        {
            return 0;
        }
        MapPoint? current = runState.CurrentMapPoint ?? runState.Map?.StartingMapPoint;
        if (current == null || target == current)
        {
            return 0;
        }
        // Reward-less encounters never tick the counter.
        if (CombatManager.Instance.DebugOnlyGetState()?.Encounter is { } encounter
            && !encounter.ShouldGiveRewards)
        {
            return 0;
        }
        // Only combat-room fights (monster/elite/boss, including a "?" that resolved into one —
        // the history entry records the actual room type) offer the room-end rewards the candy
        // counts; a fight inside an event room doesn't route through them.
        int act = runState.CurrentActIndex;
        if (act < 0 || act >= runState.MapPointHistory.Count || runState.MapPointHistory[act].Count == 0)
        {
            return 0;
        }
        MapPointHistoryEntry entry = runState.MapPointHistory[act][runState.MapPointHistory[act].Count - 1];
        return entry.Rooms.Any(r =>
            r.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss) ? 1 : 0;
    }

    // (min, max) number of combats (Monster / Elite / Boss; "?" counts 0..1) strictly before
    // `target` on any forward route. (0, 0) when standing on it; null if it isn't forward-reachable.
    private static (int min, int max)? CombatsBeforeBounds(IRunState runState, MapPoint target)
    {
        HashSet<MapPoint> reachable = ForwardReachable(runState, out MapPoint? current);
        if (current == null)
        {
            return null;
        }
        if (target == current)
        {
            return (0, 0); // standing on this combat — nothing precedes it
        }
        if (!reachable.Contains(target))
        {
            return null;
        }
        // Monster/Elite/Boss are always a combat; an unresolved "?" might become one (max case only).
        static int CombatsMin(MapPoint node) =>
            node.PointType is MapPointType.Monster or MapPointType.Elite or MapPointType.Boss ? 1 : 0;
        static int CombatsMax(MapPoint node) =>
            CombatsMin(node) == 1 || node.PointType == MapPointType.Unknown ? 1 : 0;
        // Route bound includes the target's own combat, so subtract it to count only what precedes it.
        return (RouteExtremum(current, target, reachable, CombatsMin, wantMax: false, 0) - CombatsMin(target),
            RouteExtremum(current, target, reachable, CombatsMax, wantMax: true, 0) - CombatsMax(target));
    }

    // Names in `pool` minus those already fought (`exclude`). The act's encounter lists cycle once
    // every entry has been used, so when excluding the fought ones empties the pool we fall back to
    // the full pool — the next combat starts repeating the rotation from the top. `impossibleNext`
    // additionally drops candidates ruled out by the no-shared-tags deduction (see GetEnemyBody);
    // it applies only to the unfought set — the cycled-pool fallback is past the generation
    // adjacency guarantee — and is skipped rather than allowed to empty the list (the true next
    // encounter never shares tags, so an emptied list means our fought-tracking drifted; showing
    // the over-approximation is the safe honest fallback).
    private static List<string> EncounterNames(
        IEnumerable<EncounterModel> pool, HashSet<string> exclude,
        Func<EncounterModel, bool>? impossibleNext = null)
    {
        List<EncounterModel> all = pool.Where(e => e != null).ToList();
        List<EncounterModel> remaining = all.Where(e => !exclude.Contains(e.Id.Entry)).ToList();
        if (remaining.Count > 0 && impossibleNext != null)
        {
            List<EncounterModel> narrowed = remaining.Where(e => !impossibleNext(e)).ToList();
            if (narrowed.Count > 0)
            {
                remaining = narrowed;
            }
        }
        return (remaining.Count > 0 ? remaining : all)
            .Select(e => e.Title.GetFormattedText())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Encounter/event ModelIds already fought, from MapPointHistory — the current act only, or
    // run-wide when allActs is set.
    private static HashSet<string> CollectFoughtIds(IRunState runState, RoomType roomType, bool allActs)
    {
        HashSet<string> seen = new();
        for (int i = 0; i < runState.MapPointHistory.Count; i++)
        {
            if (!allActs && i != runState.CurrentActIndex)
            {
                continue;
            }
            foreach (MapPointHistoryEntry node in runState.MapPointHistory[i])
            {
                foreach (MapPointRoomHistoryEntry room in node.Rooms)
                {
                    if (room.RoomType == roomType && room.ModelId != null)
                    {
                        seen.Add(room.ModelId.Entry);
                    }
                }
            }
        }
        return seen;
    }

    // The current act's generated room pools (events / encounters), via reflection on the
    // protected ActModel._rooms field. Null if unavailable (callers fall back to the public pools).
    private static RoomSet? GetRooms(IRunState runState)
    {
        ActModel? act = runState.Act;
        if (act == null)
        {
            return null;
        }
        try
        {
            _roomsField ??= typeof(ActModel).GetField("_rooms", BindingFlags.NonPublic | BindingFlags.Instance);
            return _roomsField?.GetValue(act) as RoomSet;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to read act room pools: {e}");
            return null;
        }
    }

    // How many opening normal combats of the current act draw from the easy pool (varies per act:
    // 2 or 3). Read by reflection from the protected ActModel.NumberOfWeakEncounters; null if
    // unreadable (callers then show both pools). Blitz overrides it to a single weak combat per act
    // at generation time (ActModel.GenerateRooms' isBlitz), leaving the property untouched.
    private static int? GetWeakEncounterCount(IRunState runState)
    {
        ActModel? act = runState.Act;
        if (act == null)
        {
            return null;
        }
        if (BranchCompat.IsBlitz(runState))
        {
            return 1;
        }
        try
        {
            _weakCountProp ??= typeof(ActModel).GetProperty("NumberOfWeakEncounters", BindingFlags.NonPublic | BindingFlags.Instance);
            return _weakCountProp?.GetValue(act) as int?;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to read weak-encounter count: {e}");
            return null;
        }
    }

    // The displayed potion chance is the live pity value, exact only if no combat rolls a potion
    // before you reach this node. It drifts if a combat is currently mid-fight (reward pending),
    // or if any route from your current node passes through a possible combat (Monster / Elite /
    // "?") strictly before the target. Non-combat rooms (shop, rest, treasure, event) don't roll
    // potions, so they never trigger the asterisk.
    private static bool PotionChanceDrifts(IRunState runState, MapPoint target)
    {
        if (IsCurrentRoomPotionPending(runState))
        {
            return true;
        }
        return NodesStrictlyBetween(runState, target)
            .Any(node => node.PointType is MapPointType.Monster or MapPointType.Elite or MapPointType.Unknown);
    }

    // Nodes that lie strictly between the current node and `target` on some forward route (both the
    // current node and the target excluded). Empty when the target isn't forward-reachable.
    private static HashSet<MapPoint> NodesStrictlyBetween(IRunState runState, MapPoint target)
    {
        HashSet<MapPoint> between = new();
        HashSet<MapPoint> forward = ForwardReachable(runState, out MapPoint? current);
        if (current == null)
        {
            return between;
        }
        // Walk back from the target through parents reachable from the current node; every node
        // reached (other than current itself) lies strictly between them on some route.
        Queue<MapPoint> back = new();
        back.Enqueue(target);
        while (back.Count > 0)
        {
            foreach (MapPoint parent in back.Dequeue().parents)
            {
                if (forward.Contains(parent) && parent != current && between.Add(parent))
                {
                    back.Enqueue(parent);
                }
            }
        }
        return between;
    }

    private static bool IsCurrentRoomPotionPending(IRunState runState)
    {
        if (runState.CurrentRoom is not CombatRoom combat)
        {
            return false;
        }
        if (CombatManager.Instance?.IsInProgress != true)
        {
            return false;
        }
        // A combat that builds no reward set (ShouldGiveRewards is false) never rolls, so nothing
        // is pending; RollingCombatRoomType skips its node in the replay for the same reason.
        if (combat.Encounter is { ShouldGiveRewards: false })
        {
            return false;
        }
        // Boss combats roll the pity too (RollingCombatRoomType counts them), and the roll hasn't
        // happened yet mid-fight, so the in-progress boss node must be treated as pending —
        // otherwise the historical-pity replay advances past a boss the live pity hasn't moved
        // through, the checksum mismatches, and every node's potion line silently blanks out during
        // a boss fight.
        return combat.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss;
    }

    // The true displayed potion chance: 100% if a relic forces it (White Beast Statue), otherwise
    // the live pity value plus half the elite bonus on elites.
    private static float PotionChance(IRunState runState, Player player, RoomType roomType, out bool forced)
    {
        forced = Hook.ShouldForcePotionReward(runState, player, roomType);
        if (forced)
        {
            return 1f;
        }
        float bonus = roomType == RoomType.Elite ? PotionRewardOdds.eliteBonus * 0.5f : 0f;
        return player.PlayerOdds.PotionReward.CurrentValue + bonus;
    }

    private static string PotionLine(float chance, bool showAsterisk)
    {
        return Loc("POTION_CHANCE", ("Chance", Pct(chance))) + (showAsterisk ? "*" : "");
    }

    // The potion reward line for a combat node. With the potion-chances toggle off we still note the
    // potion as a possible reward, just without a number — "Potion" when a relic guarantees it
    // (White Beast Statue), "Potion (possibly)" otherwise.
    private static string PotionRewardLine(IRunState runState, Player player, RoomType roomType, bool dependsOnUnresolved)
    {
        if (!ColinsPatchKitConfig.ShowPotionChances)
        {
            return Hook.ShouldForcePotionReward(runState, player, roomType) ? Loc("POTION") : Loc("POTION_POSSIBLY");
        }
        float chance = PotionChance(runState, player, roomType, out bool forced);
        return PotionLine(chance, dependsOnUnresolved && !forced);
    }

    // "Relic" for a single relic, "N Relics" when more than one can drop (Black Star at elites,
    // Wongo's Mystery Ticket on any combat). An asterisk marks an uncertain count.
    private static string RelicLine(int count, bool uncertain = false)
    {
        string text = count == 1 ? Loc("RELIC_ONE") : Loc("RELIC_MANY", ("Count", count));
        return uncertain ? text + "*" : text;
    }

    // The relic-reward line for a combat node, or null when it grants none. Base is 1 at elites (0
    // at monster/boss); Black Star adds 1 at elites; Wongo's Mystery Ticket adds its relics once, on
    // the first combat after five fights.
    private static string? CombatRelicLine(IRunState runState, Player player, MapPoint target, bool isElite)
    {
        int relics = isElite ? 1 : 0;
        if (isElite && player.GetRelic<BlackStar>() != null)
        {
            relics++;
        }
        (int wongos, bool uncertain) = WongosRelics(runState, player, target);
        relics += wongos;
        return relics > 0 ? RelicLine(relics, uncertain) : null;
    }

    // Relics Wongo's Mystery Ticket would add at `target` (and whether that's uncertain). It fires
    // once, on the combat that reaches its five-fight threshold — i.e. the combat with
    // max(1, 5 - CombatsFinished) - 1 combats before it. Uncertain when the route's combat count
    // straddles that point (so this node may or may not be the one).
    private static (int relics, bool uncertain) WongosRelics(IRunState runState, Player player, MapPoint target)
    {
        WongosMysteryTicket? wongos = player.GetRelic<WongosMysteryTicket>();
        if (wongos == null || wongos.GaveRelic)
        {
            return (0, false);
        }
        if (CombatsBeforeBounds(runState, target) is not { } before)
        {
            return (0, false);
        }
        int trigger = Math.Max(1, WongosMysteryTicket.combatsToActivate - wongos.CombatsFinished) - 1;
        if (before.min == before.max)
        {
            return before.min == trigger ? (WongosMysteryTicket.relicCount, false) : (0, false);
        }
        return before.min <= trigger && trigger <= before.max
            ? (WongosMysteryTicket.relicCount, true)
            : (0, false);
    }

    // Treasure chest gold (rolled from PlayerRng.Rewards, not an EncounterModel reward).
    private const int TreasureGoldMin = 42;
    private const int TreasureGoldMax = 52;

    // Base combat-reward gold range (pre-Poverty, pre-relic) per RoomType, mirroring
    // EncounterModel.MinGoldReward/MaxGoldReward's per-RoomType defaults — the single source for the
    // numbers GoldText/GoldRange then run through Poverty and the gold relics. (An encounter that
    // overrides its gold reward would diverge, but the stock monster/elite/boss encounters use these.)
    private static (int min, int max) CombatGoldBase(RoomType roomType) => roomType switch
    {
        RoomType.Monster => (10, 20),
        RoomType.Elite => (35, 45),
        RoomType.Boss => (100, 100),
        _ => (0, 0),
    };

    // CombatGoldBase with the Poverty multiplier applied (the form GoldGainTo needs before the relics).
    private static (int min, int max) CombatGoldRange(RoomType roomType)
    {
        (int min, int max) = CombatGoldBase(roomType);
        return GoldRange(min, max);
    }

    // Gold reward line for a combat node, from its RoomType's base range.
    private static string GoldText(IRunState runState, Player player, RoomType roomType, int flatBonus = 0)
    {
        (int min, int max) = CombatGoldBase(roomType);
        return GoldText(runState, player, min, max, flatBonus);
    }

    // Gold range with Poverty applied, run through the gold relics (Bowler Hat, Ectoplasm, ...),
    // plus a flat combat-reward bonus (Amethyst Aubergine) passed in for combat nodes.
    private static string GoldText(IRunState runState, Player player, int baseMin, int baseMax, int flatBonus = 0)
    {
        (int min, int max) = GoldRange(baseMin, baseMax);
        min = (int)Hook.ModifyGoldGained(runState, null, min, player, out _) + flatBonus;
        max = (int)Hook.ModifyGoldGained(runState, null, max, player, out _) + flatBonus;
        return Loc("GOLD_REWARD", ("Amount", Gold(min == max ? min.ToString() : $"{min}-{max}")));
    }

    // Extra flat gold added to every combat reward by reward-adding relics (Amethyst Aubergine
    // adds +15 to monster/elite fights), itself run through the gold modifiers.
    private static int CombatGoldBonus(IRunState runState, Player player)
    {
        if (player.GetRelic<AmethystAubergine>() == null)
        {
            return 0;
        }
        return (int)Hook.ModifyGoldGained(runState, null, 15, player, out _);
    }

    private static string Gold(string amount)
    {
        return $"[color=#{GoldColorHex}]{amount}[/color]";
    }

    // A merchant price range (base * NextFloat(1-variance, 1+variance) * relic discount, rounded),
    // gold-colored when the player can afford the top of the range, else greyed as unaffordable.
    private static string PriceCell(int baseCost, float variance, float discount, int gold)
    {
        int lo = Mathf.RoundToInt(baseCost * (1f - variance) * discount);
        int hi = Mathf.RoundToInt(baseCost * (1f + variance) * discount);
        return Colored($"{lo}-{hi}", gold >= hi ? GoldColorHex : DisabledColorHex);
    }

    // A single merchant cost, gold-colored when affordable, else greyed.
    private static string AffordableValue(int cost, int gold)
    {
        return Colored(cost.ToString(), gold >= cost ? GoldColorHex : DisabledColorHex);
    }

    private static string Colored(string text, string hex)
    {
        return $"[color=#{hex}]{text}[/color]";
    }

    // Rebuild the hovered Unknown/Monster/Elite node's tooltip when the Cmd/Ctrl state changes
    // (called each frame from MapNodeInfoModifierPatch), expanding/collapsing the possible-list.
    public static void RefreshHoveredExpandableIfModifierChanged()
    {
        if (_hoveredExpandable == null || _hoveredMapPoint == null || _hoveredRunState == null
            || _hoveredPlayer == null || _hoveredPlace == null)
        {
            return;
        }
        // The anchor can be freed or hidden without an unfocus (a run ending, the top bar rebuilt per
        // act, the map screen closing under the cursor); never resurrect its tooltip then.
        if (!GodotObject.IsInstanceValid(_hoveredExpandable) || !_hoveredExpandable.IsVisibleInTree())
        {
            ClearHoverIf(_hoveredExpandable);
            return;
        }
        bool held = IsModifierHeld();
        if (held == _expandedShown)
        {
            return;
        }
        _expandedShown = held;
        ShowExpectedRewardsTooltip(_hoveredExpandable, _hoveredMapPoint, _hoveredRunState, _hoveredPlayer, _hoveredPlace);
    }

    public static void ClearHoverIf(Control anchor)
    {
        if (_hoveredExpandable == anchor)
        {
            _hoveredExpandable = null;
            _hoveredMapPoint = null;
            _hoveredRunState = null;
            _hoveredPlayer = null;
            _hoveredPlace = null;
        }
    }

    private static bool IsModifierHeld()
    {
        return IsMac() ? Input.IsKeyPressed(Key.Meta) : Input.IsKeyPressed(Key.Ctrl);
    }

    private static string ModifierName()
    {
        return IsMac() ? "Cmd" : "Ctrl";
    }

    private static bool IsMac()
    {
        return OS.GetName().Contains("macOS");
    }

    // Poverty's gold cut. The game inlines this literal at each use site (EncounterModel gold
    // rewards, treasure gold) — its AscensionHelper constant, a double property on v0.111.0 and a
    // decimal const on v0.113.0, isn't what the math reads — so mirror the literal; the per-update
    // decompile sweep catches a rebalance.
    private const decimal PovertyGoldMultiplier = 0.75m;

    private static (int min, int max) GoldRange(int baseMin, int baseMax)
    {
        if (AscensionHelper.HasAscension(AscensionLevel.Poverty))
        {
            return ((int)(baseMin * PovertyGoldMultiplier), (int)(baseMax * PovertyGoldMultiplier));
        }
        return (baseMin, baseMax);
    }

    private static string Pct(float value)
    {
        return $"{Mathf.Clamp(value, 0f, 1f) * 100f:0}%";
    }

    // This patch's own display strings live in the game's `map` loc table under a COLINSPATCHKIT-
    // MAPINFO- prefix. The mod's localization/<lang>/map.json files are merged into that table by
    // the game's mod loader (ModManager.GetModdedLocTables), so these read like native map strings
    // and translate alongside the game. The English source is localization/eng/map.json; every
    // shipped language file must carry the full key set (a missing key has no eng fallback once a
    // non-eng locale is active). Reusing LocTable ("map") keeps these next to the legend keys the
    // tooltip already pulls from the same table.
    private const string CpkLocPrefix = "COLINSPATCHKIT-MAPINFO-";

    private static string Loc(string key)
    {
        return new LocString(LocTable, CpkLocPrefix + key).GetFormattedText();
    }

    // SmartFormat lookup with {Name} placeholders filled from the passed (name, value) pairs.
    private static string Loc(string key, params (string name, object value)[] vars)
    {
        LocString locString = new(LocTable, CpkLocPrefix + key);
        foreach ((string name, object value) in vars)
        {
            locString.AddObj(name, value);
        }
        return locString.GetFormattedText();
    }

    // "Label: Value" line (e.g. "Monster: 30%", "Boss: Waterfall Giant"), routed through a loc key
    // so locales that punctuate differently (French's space-before-colon, etc.) can adjust it.
    private static string LabelValue(string label, string value)
    {
        return Loc("LABEL_VALUE", ("Label", label), ("Value", value));
    }

    // Localized label for a first-run forced-outcome token ("Event"/"Monster" — kept as stable
    // strings for the logic in ForcedFirstRunOutcomes, mapped to display text only here).
    private static string ForcedOutcomeLabel(string token)
    {
        return Loc(token == "Event" ? "ROOM_EVENT" : "ROOM_MONSTER");
    }
}

// Clears the hovered-Unknown tracking when the node loses focus, so the modifier poll stops
// rebuilding a tooltip that's no longer shown.
[HarmonyPatch(typeof(NMapPoint), "OnUnfocus")]
public static class MapNodeInfoUnfocusPatch
{
    public static void Postfix(NMapPoint __instance)
    {
        try
        {
            MapNodeInfoTooltipPatch.ClearHoverIf(__instance);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to clear map-node-info hover: {e}");
        }
    }
}

// Polls the Cmd/Ctrl modifier each frame during a run, so holding it expands the hovered node's
// tooltip to the full possible-events / enemies / elites list (and releasing collapses it). Hooks
// NRun rather than NMapScreen because Blitz's top-bar map (BlitzTopBarMapPointTooltipPatch) is
// hovered while the map screen is closed.
[HarmonyPatch(typeof(NRun), "_Process")]
public static class MapNodeInfoModifierPatch
{
    public static void Postfix()
    {
        try
        {
            MapNodeInfoTooltipPatch.RefreshHoveredExpandableIfModifierChanged();
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"map-node-info modifier poll failed: {e}");
        }
    }
}
