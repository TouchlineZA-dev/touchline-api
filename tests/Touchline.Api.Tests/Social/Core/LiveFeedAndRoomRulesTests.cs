using Touchline.Social.Core;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Rooms;

namespace Touchline.Api.Tests.Social.Core;

public sealed class LiveFeedTests
{
    private static MatchEventFacts Event(short type, string? player = "Ashley Du Preez", string? related = null, short? minute = 23, short? extra = null,
        string? addition = null, bool rescinded = false, string? team = "Kaizer Chiefs") =>
        new(77, 5, type, 9, team, player, related, minute, extra, addition, rescinded);

    [Theory]
    [InlineData(EventTypes.Goal, "goal", "GOAL! Ashley Du Preez scores for Kaizer Chiefs (23')")]
    [InlineData(EventTypes.OwnGoal, "own_goal", "Own goal by Ashley Du Preez (Kaizer Chiefs) (23')")]
    [InlineData(EventTypes.PenaltyScored, "penalty_goal", "Penalty scored by Ashley Du Preez for Kaizer Chiefs (23')")]
    [InlineData(EventTypes.PenaltyMissed, "penalty_missed", "Penalty missed by Ashley Du Preez (Kaizer Chiefs) (23')")]
    [InlineData(EventTypes.YellowCard, "yellow_card", "Yellow card: Ashley Du Preez (Kaizer Chiefs) (23')")]
    [InlineData(EventTypes.RedCard, "red_card", "RED CARD: Ashley Du Preez (Kaizer Chiefs) is sent off (23')")]
    [InlineData(EventTypes.SecondYellowRed, "second_yellow", "Second yellow: Ashley Du Preez (Kaizer Chiefs) is sent off (23')")]
    public void Every_event_type_has_its_line(short type, string kind, string text)
    {
        var item = LiveFeed.FromEvent(Event(type))!;
        Assert.Equal(kind, item.Kind);
        Assert.Equal(text, item.Text);
        Assert.Equal("event:77", item.SourceKey);
        Assert.Equal(9, item.TeamId);
    }

    [Fact]
    public void Substitution_and_VAR_lines()
    {
        Assert.Equal("Substitution (Kaizer Chiefs): Ashley Du Preez and Pule Mmodi (60')",
            LiveFeed.FromEvent(Event(EventTypes.Substitution, related: "Pule Mmodi", minute: 60))!.Text);
        Assert.Equal("VAR check: Goal cancelled (70')", LiveFeed.FromEvent(Event(EventTypes.Var, addition: " Goal cancelled ", minute: 70))!.Text);
        Assert.Equal("VAR check (70')", LiveFeed.FromEvent(Event(EventTypes.Var, minute: 70))!.Text);
    }

    [Fact]
    public void Missing_names_and_unknown_types()
    {
        Assert.Equal("GOAL! a Kaizer Chiefs player scores for Kaizer Chiefs (23')", LiveFeed.FromEvent(Event(EventTypes.Goal, player: " "))!.Text);
        Assert.Equal("GOAL! a team player scores for their team (23')", LiveFeed.FromEvent(Event(EventTypes.Goal, player: null, team: null))!.Text);
        Assert.Null(LiveFeed.FromEvent(Event(999)));
    }

    [Theory]
    [InlineData((short)45, (short)2, " (45+2')")]
    [InlineData((short)90, (short)5, " (90+5')")]
    [InlineData((short)12, null, " (12')")]
    [InlineData((short)12, (short)0, " (12')")]
    [InlineData(null, null, "")]
    public void Minute_text(short? minute, short? extra, string expected) => Assert.Equal(expected, LiveFeed.MinuteText(minute, extra));

    [Fact]
    public void Rescinded_events_become_overturned_lines()
    {
        var item = LiveFeed.Rescinded(Event(EventTypes.Goal, minute: 45, extra: 2, rescinded: true))!;
        Assert.Equal("rescinded", item.Kind);
        Assert.Equal("event:77:rescinded", item.SourceKey);
        Assert.Equal("Overturned: GOAL! Ashley Du Preez scores for Kaizer Chiefs (45+2')", item.Text);
        Assert.Null(LiveFeed.Rescinded(Event(EventTypes.Goal)));
        Assert.Null(LiveFeed.Rescinded(Event(999, rescinded: true)));
    }

    [Theory]
    [InlineData((short)2, "kickoff", "Kick-off: Chiefs v Pirates")]
    [InlineData((short)3, "half_time", "Half-time: Chiefs 1-0 Pirates")]
    [InlineData((short)22, "second_half", "Second half under way: Chiefs 1-0 Pirates")]
    [InlineData((short)6, "extra_time", "Extra time: Chiefs 1-0 Pirates")]
    [InlineData((short)9, "penalties", "Penalties: Chiefs 1-0 Pirates")]
    [InlineData((short)5, "full_time", "Full time: Chiefs 1-0 Pirates")]
    [InlineData((short)7, "full_time", "Full time: Chiefs 1-0 Pirates")]
    [InlineData((short)8, "full_time", "Full time: Chiefs 1-0 Pirates")]
    [InlineData((short)10, "postponed", "Postponed: Chiefs v Pirates")]
    [InlineData((short)11, "suspended", "Suspended: Chiefs 1-0 Pirates")]
    [InlineData((short)12, "cancelled", "Cancelled: Chiefs v Pirates")]
    [InlineData((short)15, "abandoned", "Abandoned: Chiefs 1-0 Pirates")]
    [InlineData((short)18, "interrupted", "Play interrupted: Chiefs 1-0 Pirates")]
    public void State_lines(short state, string phase, string text)
    {
        var item = LiveFeed.FromState(5, state, "Chiefs", "Pirates", 1, 0)!;
        Assert.Equal(phase, item.Kind);
        Assert.Equal(text, item.Text);
        Assert.Equal($"state:5:{phase}", item.SourceKey);
    }

    [Fact]
    public void Quiet_states_have_no_line_and_missing_scores_read_v()
    {
        Assert.Null(LiveFeed.FromState(5, 1, "Chiefs", "Pirates", null, null));
        Assert.Null(LiveFeed.FromState(5, null, "Chiefs", "Pirates", null, null));
        Assert.Equal("Half-time: Chiefs v Pirates", LiveFeed.FromState(5, 3, "Chiefs", "Pirates", null, null)!.Text);
    }
}

public sealed class RoomRulesTests
{
    private static readonly SocialRules Rules = new();
    private static readonly DateTimeOffset Kickoff = new(2026, 11, 28, 17, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Chat_opens_three_hours_before_and_closes_five_hours_after_kickoff()
    {
        Assert.Equal(RoomPhase.NotOpen, RoomRules.PhaseAt(Kickoff, Kickoff.AddHours(-3).AddSeconds(-1), Rules));
        Assert.Equal(RoomPhase.Open, RoomRules.PhaseAt(Kickoff, Kickoff.AddHours(-3), Rules));
        Assert.Equal(RoomPhase.Open, RoomRules.PhaseAt(Kickoff, Kickoff, Rules));
        Assert.Equal(RoomPhase.Open, RoomRules.PhaseAt(Kickoff, Kickoff.AddHours(5), Rules));
        Assert.Equal(RoomPhase.Closed, RoomRules.PhaseAt(Kickoff, Kickoff.AddHours(5).AddSeconds(1), Rules));
    }

    [Fact]
    public void No_kickoff_time_is_never_open() => Assert.Equal(RoomPhase.NotOpen, RoomRules.PhaseAt(null, Kickoff, Rules));

    [Fact]
    public void Invite_codes_are_8_characters_without_look_alikes()
    {
        var codes = Enumerable.Range(0, 500).Select(_ => RoomRules.NewInviteCode()).ToList();
        Assert.All(codes, c => Assert.Matches("^[A-HJ-NP-Z2-9]{8}$", c));
        Assert.All(codes, c => Assert.True(RoomRules.IsInviteCode(c)));
        Assert.True(codes.Distinct().Count() > 490);
        Assert.False(RoomRules.IsInviteCode("ABCDEFG1"));
        Assert.False(RoomRules.IsInviteCode("ABCDEFGO"));
        Assert.False(RoomRules.IsInviteCode("abcdefgh"));
        Assert.False(RoomRules.IsInviteCode("ABCDEFG"));
        Assert.False(RoomRules.IsInviteCode(null));
    }

    [Fact]
    public void Reactions_are_a_fixed_set_of_keys()
    {
        Assert.Contains("fire", RoomRules.Reactions);
        Assert.DoesNotContain("FIRE", RoomRules.Reactions);
        Assert.DoesNotContain("<script>", RoomRules.Reactions);
    }
}
