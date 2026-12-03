namespace Touchline.Social.Core.Calls;

/// <summary>One choice a Call needs, with every allowed value.</summary>
public sealed record CallParameter(string Name, string Label, IReadOnlyList<string> Allowed);

/// <summary>A kind of prediction that can be checked automatically from the final score.</summary>
public sealed record CallTemplate(string Id, string Title, string Description, IReadOnlyList<CallParameter> Parameters);

/// <summary>
/// The v1 templates. All four are judged on the final score after 90 minutes (plus stoppage time), which is
/// what football.fixtures holds for a match that ended at full time. Player-based Calls (scorer, assists)
/// come later: they need lineup and event data, which is harder to resolve without disputes.
/// </summary>
public static class CallTemplates
{
    public const string MatchResult = "match_result";
    public const string BothTeamsScore = "btts";
    public const string TotalGoals = "total_goals";
    public const string CleanSheet = "clean_sheet";

    /// <summary>Half-goal lines only, so total goals can never land exactly on the line.</summary>
    public static readonly IReadOnlyList<string> GoalLines = ["0.5", "1.5", "2.5", "3.5", "4.5", "5.5"];

    public static readonly IReadOnlyList<CallTemplate> All =
    [
        new(MatchResult, "Match result", "Who wins after 90 minutes, or a draw.",
            [new("pick", "Result", ["home", "draw", "away"])]),
        new(BothTeamsScore, "Both teams score", "Whether both teams score at least once.",
            [new("pick", "Both score?", ["yes", "no"])]),
        new(TotalGoals, "Total goals", "Whether the total number of goals goes over or under a line.",
            [new("line", "Line", GoalLines), new("pick", "Over or under", ["over", "under"])]),
        new(CleanSheet, "Clean sheet", "Whether a team concedes no goals.",
            [new("team", "Team", ["home", "away"]), new("pick", "Clean sheet?", ["yes", "no"])]),
    ];

    public static CallTemplate? Find(string? id) => All.FirstOrDefault(t => t.Id == id);

    /// <summary>
    /// Checks a template id and its parameters. On success returns the parameters normalised (lowercase,
    /// trimmed, only the template's own keys); otherwise the problems, one per line.
    /// </summary>
    public static (IReadOnlyDictionary<string, string>? Normalized, IReadOnlyList<string> Errors) Validate(
        string? templateId, IReadOnlyDictionary<string, string>? parameters)
    {
        var template = Find(templateId?.Trim().ToLowerInvariant());
        if (template is null)
        {
            return (null, [$"Unknown Call template '{templateId}'. Use one of: {string.Join(", ", All.Select(t => t.Id))}."]);
        }

        var errors = new List<string>();
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters ?? new Dictionary<string, string>())
        {
            var k = key.Trim().ToLowerInvariant();
            // "pick" and "PICK" are the same parameter: giving both is ambiguous, not a server error.
            if (!given.TryAdd(k, (value ?? "").Trim().ToLowerInvariant())) errors.Add($"'{k}' was given more than once.");
        }
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in template.Parameters)
        {
            if (!given.TryGetValue(p.Name, out var value) || value.Length == 0)
            {
                errors.Add($"'{p.Name}' is required: one of {string.Join(", ", p.Allowed)}.");
            }
            else if (!p.Allowed.Contains(value))
            {
                errors.Add($"'{p.Name}' must be one of {string.Join(", ", p.Allowed)}.");
            }
            else
            {
                normalized[p.Name] = value;
            }
        }
        foreach (var extra in given.Keys.Where(k => template.Parameters.All(p => p.Name != k)))
        {
            errors.Add($"'{extra}' isn't a parameter of the {template.Id} template.");
        }
        return errors.Count == 0 ? (normalized, []) : (null, errors);
    }

    /// <summary>A plain-English line for the Call, e.g. "Chiefs to win" or "Over 2.5 goals".</summary>
    public static string Describe(string templateId, IReadOnlyDictionary<string, string> p, string homeTeam, string awayTeam)
    {
        string Team(string side) => side == "home" ? homeTeam : awayTeam;
        return templateId switch
        {
            MatchResult => p["pick"] == "draw" ? $"{homeTeam} and {awayTeam} to draw" : $"{Team(p["pick"])} to win",
            BothTeamsScore => p["pick"] == "yes" ? "Both teams to score" : "Not both teams to score",
            TotalGoals => $"{(p["pick"] == "over" ? "Over" : "Under")} {p["line"]} goals",
            CleanSheet => p["pick"] == "yes" ? $"{Team(p["team"])} to keep a clean sheet" : $"{Team(p["team"])} to concede",
            _ => templateId,
        };
    }
}
