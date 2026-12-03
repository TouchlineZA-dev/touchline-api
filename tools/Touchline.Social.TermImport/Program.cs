using Touchline.Social.TermImport;

// Loads the team's term sheet into social.language_terms and social.link_rules (scripts/social/import-language-terms.sh).
// Usage:
//   Touchline.Social.TermImport --xlsx <file.xlsx> [--dry-run] [--i-am-phatu]
//   Touchline.Social.TermImport --terms-csv <terms.csv> --links-csv <links.csv> [--dry-run] [--i-am-phatu]
// The connection string comes only from LANGUAGE_IMPORT_CONNECTION. A non-local host is refused unless --i-am-phatu.
// Output is counts only: terms are never printed.

string? xlsx = null, termsCsv = null, linksCsv = null;
bool dryRun = false, phatu = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--xlsx": xlsx = Next(ref i); break;
        case "--terms-csv": termsCsv = Next(ref i); break;
        case "--links-csv": linksCsv = Next(ref i); break;
        case "--dry-run": dryRun = true; break;
        case "--i-am-phatu": phatu = true; break;
        default: return Fail($"Unknown argument {args[i]}.");
    }
}

ImportPlan plan;
try
{
    if (xlsx is not null)
    {
        var sheets = TermSheet.ReadXlsx(xlsx);
        if (!sheets.TryGetValue("Terms", out var terms)) return Fail("The workbook has no Terms tab.");
        if (!sheets.TryGetValue("Links", out var links)) return Fail("The workbook has no Links tab.");
        plan = TermSheet.Plan(terms, links);
    }
    else if (termsCsv is not null && linksCsv is not null)
    {
        plan = TermSheet.Plan(TermSheet.ReadCsv(termsCsv), TermSheet.ReadCsv(linksCsv));
    }
    else
    {
        return Fail("Give --xlsx <file> or both --terms-csv and --links-csv.");
    }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
{
    return Fail($"Couldn't read the sheet: {ex.Message}");
}

Console.WriteLine("Terms loaded:  " + string.Join(", ", plan.TermsLoadedPerList.Select(kv => $"{kv.Key} {kv.Value}")) + $" (total {plan.Terms.Count})");
Console.WriteLine("Terms skipped: " + Describe(plan.TermsSkipped));
Console.WriteLine("Links loaded:  " + string.Join(", ", plan.RulesLoadedPerRule.Select(kv => $"{kv.Key} {kv.Value}")) + $" (total {plan.Rules.Count})");
Console.WriteLine("Links skipped: " + Describe(plan.RulesSkipped));

if (dryRun)
{
    Console.WriteLine("Dry run: nothing written.");
    return 0;
}

var connection = Environment.GetEnvironmentVariable(TermLoader.ConnectionVariable);
if (string.IsNullOrWhiteSpace(connection)) return Fail($"Set {TermLoader.ConnectionVariable} to the owner-role connection string (it's never taken from arguments).");
bool local;
try
{
    local = TermLoader.IsLocal(connection);
}
catch (ArgumentException)
{
    return Fail($"{TermLoader.ConnectionVariable} isn't a valid connection string.");
}
if (!local && !phatu)
{
    return Fail("That database isn't on this machine. Only the sync team loads a real database (with --i-am-phatu); everyone else uses scripts/social/local-db.sh.");
}

try
{
    var (t, r) = await TermLoader.ApplyAsync(connection, plan);
    Console.WriteLine($"Replaced social.language_terms ({t} rows) and social.link_rules ({r} rows) in one transaction.");
    return 0;
}
catch (Npgsql.NpgsqlException ex)
{
    // The message names tables or constraints, never values.
    return Fail($"Nothing was changed: {(ex is Npgsql.PostgresException pg ? $"{pg.SqlState} {pg.MessageText}" : ex.Message)}");
}

string Next(ref int i) => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");

// One line per reason: "status Proposed: 174 (rows 5-9, 12)". Reasons are fixed labels and row numbers, never cell text.
static string Describe(IReadOnlyDictionary<string, List<int>> skipped) =>
    skipped.Count == 0 ? "none" : string.Concat(skipped.Select(kv => $"{Environment.NewLine}  {kv.Key}: {kv.Value.Count} (rows {ImportPlan.Ranges(kv.Value)})"));

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
