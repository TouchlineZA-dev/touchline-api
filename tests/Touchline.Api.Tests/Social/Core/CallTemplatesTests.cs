using Touchline.Social.Core.Calls;

namespace Touchline.Api.Tests.Social.Core;

public sealed class CallTemplatesTests
{
    private static Dictionary<string, string> P(params (string K, string V)[] pairs) => pairs.ToDictionary(p => p.K, p => p.V);

    [Fact]
    public void There_are_four_templates()
    {
        Assert.Equal(["match_result", "btts", "total_goals", "clean_sheet"], CallTemplates.All.Select(t => t.Id));
        Assert.Equal(["0.5", "1.5", "2.5", "3.5", "4.5", "5.5"], CallTemplates.GoalLines);
    }

    [Theory]
    [InlineData("match_result", "pick", "home")]
    [InlineData("match_result", "pick", "draw")]
    [InlineData("btts", "pick", "no")]
    public void Valid_single_choice_templates(string template, string key, string value)
    {
        var (normalized, errors) = CallTemplates.Validate(template, P((key, value)));
        Assert.Empty(errors);
        Assert.Equal(value, normalized![key]);
    }

    [Fact]
    public void Parameters_are_normalised()
    {
        var (normalized, errors) = CallTemplates.Validate(" Total_Goals ", P((" LINE ", " 2.5 "), ("Pick", "OVER")));
        Assert.Empty(errors);
        Assert.Equal(new Dictionary<string, string> { ["line"] = "2.5", ["pick"] = "over" }, normalized);
        Assert.Empty(CallTemplates.Validate("clean_sheet", P(("team", "away"), ("pick", "yes"))).Errors);
    }

    [Theory]
    [InlineData("nope", null, "Unknown Call template 'nope'. Use one of: match_result, btts, total_goals, clean_sheet.")]
    [InlineData(null, null, "Unknown Call template ''. Use one of: match_result, btts, total_goals, clean_sheet.")]
    [InlineData("match_result", null, "'pick' is required: one of home, draw, away.")]
    [InlineData("match_result", "pick=", "'pick' is required: one of home, draw, away.")]
    [InlineData("match_result", "pick=win", "'pick' must be one of home, draw, away.")]
    [InlineData("btts", "pick=maybe", "'pick' must be one of yes, no.")]
    [InlineData("total_goals", "pick=over", "'line' is required: one of 0.5, 1.5, 2.5, 3.5, 4.5, 5.5.")]
    [InlineData("total_goals", "line=2,pick=over", "'line' must be one of 0.5, 1.5, 2.5, 3.5, 4.5, 5.5.")]
    [InlineData("total_goals", "line=6.5,pick=over", "'line' must be one of 0.5, 1.5, 2.5, 3.5, 4.5, 5.5.")]
    [InlineData("clean_sheet", "pick=yes", "'team' is required: one of home, away.")]
    [InlineData("clean_sheet", "team=draw,pick=yes", "'team' must be one of home, away.")]
    [InlineData("match_result", "pick=home,confidence=90", "'confidence' isn't a parameter of the match_result template.")]
    public void Every_bad_input_gives_a_clear_message(string? template, string? raw, string expected)
    {
        var parameters = raw?.Split(',').Select(kv => kv.Split('=')).ToDictionary(kv => kv[0], kv => kv[1]);
        var (normalized, errors) = CallTemplates.Validate(template, parameters);
        Assert.Null(normalized);
        Assert.Contains(expected, errors);
    }

    [Fact]
    public void All_problems_are_reported_together()
    {
        var (_, errors) = CallTemplates.Validate("total_goals", P(("line", "9"), ("pick", "sideways"), ("extra", "x")));
        Assert.Equal(3, errors.Count);
    }

    [Theory]
    [InlineData("match_result", "pick=home", "Chiefs to win")]
    [InlineData("match_result", "pick=away", "Pirates to win")]
    [InlineData("match_result", "pick=draw", "Chiefs and Pirates to draw")]
    [InlineData("btts", "pick=yes", "Both teams to score")]
    [InlineData("btts", "pick=no", "Not both teams to score")]
    [InlineData("total_goals", "line=2.5,pick=over", "Over 2.5 goals")]
    [InlineData("total_goals", "line=0.5,pick=under", "Under 0.5 goals")]
    [InlineData("clean_sheet", "team=home,pick=yes", "Chiefs to keep a clean sheet")]
    [InlineData("clean_sheet", "team=away,pick=no", "Pirates to concede")]
    public void Describe_wording(string template, string raw, string expected)
    {
        var parameters = raw.Split(',').Select(kv => kv.Split('=')).ToDictionary(kv => kv[0], kv => kv[1]);
        Assert.Equal(expected, CallTemplates.Describe(template, parameters, "Chiefs", "Pirates"));
    }
}
