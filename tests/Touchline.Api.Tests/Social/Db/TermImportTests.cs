using System.IO.Compression;
using System.Security;
using System.Text;
using Touchline.Social.Core.Moderation;
using Touchline.Social.TermImport;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>
/// scripts/import-language-terms.sh's loader. The sheet is built inside each test from placeholder words and deleted
/// afterwards: no real term ever appears in the repo or in test data.
/// </summary>
[Collection(DbCollection.Name)]
public sealed class TermImportTests(PostgresFixture db) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("term-import-test-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly string[][] TermRows =
    [
        TermSheet.TermHeader,
        ["zzslurtest", "hate", "", "slur", "en", "team", "Approved", "a", ""],
        ["ZZSLURTEST", "hate", "", "slur", "en", "team", "Approved", "a", "duplicate after normalising"],
        ["zzsweartest", "swear", "", "profanity", "en", "team", "approved", "a", ""],
        ["zzheck", "soften", "zzgosh", "mild", "en", "team", "Approved", "a", ""],
        ["zznorepl", "soften", "", "mild", "en", "team", "Approved", "a", "no replacement"],
        ["isizzstem", "hate", "", "slur", "isiZulu", "team", "Approved", "a", ""],
        ["zzdropped", "drop", "", "", "en", "team", "Approved", "a", ""],
        ["zzreview", "hate", "", "", "en", "team", "Needs review", "a", ""],
        ["zzproposed", "swear", "", "", "en", "team", "Proposed", "a", ""],
        ["zzunused", "swear", "", "", "en", "team", "Not used", "a", ""],
        ["", "", "", "", "", "", "", "", ""],
        ["🦩", "swear", "", "", "", "team", "Approved", "a", "emoji: normalising must not empty it"],
    ];

    private static readonly string[][] LinkRows =
    [
        TermSheet.LinkHeader,
        ["example.co.za", "allow", "domain + subdomains", "news", "Approved", "a", ""],
        ["https://www.FootballSite.com/path", "allow", "domain + subdomains", "football", "Approved", "a", ""],
        ["bad.footballsite.com", "block", "domain + subdomains", "scam", "Approved", "a", ""],
        [".zzblocked", "block", "top-level domain", "adult", "Approved", "a", ""],
        ["(IP addresses)", "block", "ip", "built-in", "Approved", "a", ""],
        ["(placeholder)", "allow", "domain + subdomains", "", "Approved", "a", ""],
        ["pending.example", "allow", "domain + subdomains", "", "Proposed", "a", ""],
        ["example.co.za", "allow", "domain + subdomains", "news", "Approved", "a", "duplicate"],
    ];

    private static Dictionary<string, string> Rows(SortedDictionary<string, List<int>> skipped) =>
        skipped.ToDictionary(kv => kv.Key, kv => ImportPlan.Ranges(kv.Value));

    [Fact]
    public void Only_approved_rows_on_the_three_lists_are_planned_normalised_and_deduplicated()
    {
        var plan = TermSheet.Plan(TermRows, LinkRows);
        Assert.Equal(new Dictionary<string, int> { ["hate"] = 2, ["swear"] = 2, ["soften"] = 1 }, plan.TermsLoadedPerList);
        // Skip reasons carry the sheet's row numbers (row 1 is the header).
        Assert.Equal(new Dictionary<string, string>
        {
            ["blank row"] = "12", ["duplicate"] = "3", ["list drop"] = "8", ["soften without a replacement"] = "6",
            ["status Needs review"] = "9", ["status Not used"] = "11", ["status Proposed"] = "10",
        }, Rows(plan.TermsSkipped));
        Assert.Contains(plan.Terms, t => t.Term == "🦩" && t.List == "swear");   // kept as written, not emptied
        Assert.All(plan.Terms, t => Assert.Equal(WordFilter.Normalise(t.Term), t.Term));
        Assert.Equal("zzgosh", plan.Terms.Single(t => t.List == "soften").Replacement);
        Assert.Null(plan.Terms.Single(t => t.Term == "zzsweartest").Replacement);

        Assert.Equal(new Dictionary<string, int> { ["allow"] = 2, ["block"] = 2 }, plan.RulesLoadedPerRule);
        Assert.Equal(new Dictionary<string, string> { ["duplicate"] = "9", ["placeholder or built-in rule"] = "6-7", ["status Proposed"] = "8" }, Rows(plan.RulesSkipped));
        Assert.Contains(plan.Rules, r => r.Domain == "footballsite.com" && r.Match == "domain");
        Assert.Contains(plan.Rules, r => r.Domain == "zzblocked" && r.Match == "tld" && r.Rule == "block");
    }

    [Fact]
    public void Xlsx_and_csv_give_the_same_plan()
    {
        var xlsx = WriteXlsx(Path.Combine(_dir, "Touchline Social Language Terms.xlsx"));
        var sheets = TermSheet.ReadXlsx(xlsx);
        var fromXlsx = TermSheet.Plan(sheets["Terms"], sheets["Links"]);

        var termsCsv = WriteCsv(Path.Combine(_dir, "language_terms_terms.csv"), TermRows);
        var linksCsv = WriteCsv(Path.Combine(_dir, "language_terms_links.csv"), LinkRows);
        var fromCsv = TermSheet.Plan(TermSheet.ReadCsv(termsCsv), TermSheet.ReadCsv(linksCsv));

        Assert.Equal(fromCsv.Terms, fromXlsx.Terms);
        Assert.Equal(fromCsv.Rules, fromXlsx.Rules);
        Assert.Equal(Rows(fromCsv.TermsSkipped), Rows(fromXlsx.TermsSkipped));
        Assert.Equal(Rows(fromCsv.RulesSkipped), Rows(fromXlsx.RulesSkipped));
        Assert.Equal(5, fromXlsx.Terms.Count);
    }

    [Fact]
    public void A_sheet_without_the_expected_columns_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() => TermSheet.Plan([["term", "list"], ["zzx", "hate"]], []));
        Assert.Contains("replacement", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("zzx", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Host=localhost;Port=55432;Database=touchline;Username=postgres;Password=x", true)]
    [InlineData("Host=127.0.0.1;Port=55432;Database=touchline;Username=postgres;Password=x", true)]
    [InlineData("Host=::1;Database=touchline;Username=postgres;Password=x", true)]
    [InlineData("Host=db.abcdefgh.supabase.co;Database=postgres;Username=postgres;Password=x", false)]
    [InlineData("Host=aws-0-eu-west-1.pooler.supabase.com;Port=6543;Database=postgres;Username=x;Password=x", false)]
    [InlineData("Host=localhost,db.example.com;Database=x;Username=x;Password=x", false)]
    public void Only_a_database_on_this_machine_counts_as_local(string connection, bool local) => Assert.Equal(local, TermLoader.IsLocal(connection));

    [SkippableFact]
    public async Task Applying_replaces_both_tables_in_one_transaction()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (server, _) = await TestDatabase.ServerAsync();
        var target = await TestDatabase.CreateAsync(server!, "term_import");
        await target.ExecAsync("INSERT INTO social.language_terms (term, list) VALUES ('zzold', 'swear')");
        await target.ExecAsync("INSERT INTO social.link_rules (domain, rule, match) VALUES ('old.example', 'allow', 'domain')");

        var plan = TermSheet.Plan(TermRows, LinkRows);
        var (terms, rules) = await TermLoader.ApplyAsync(target.AdminConnectionString, plan);
        Assert.Equal((5, 4), (terms, rules));
        Assert.Equal(5L, await target.ScalarAsync<long>("SELECT count(*) FROM social.language_terms"));
        Assert.Equal(0L, await target.ScalarAsync<long>("SELECT count(*) FROM social.language_terms WHERE term = 'zzold'"));
        Assert.Equal(0L, await target.ScalarAsync<long>("SELECT count(*) FROM social.link_rules WHERE domain = 'old.example'"));

        // A plan the database refuses (a duplicate slips past) leaves the previous contents untouched.
        var bad = TermSheet.Plan(TermRows, LinkRows);
        bad.Terms.Add(bad.Terms[0]);
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => TermLoader.ApplyAsync(target.AdminConnectionString, bad));
        Assert.Equal(5L, await target.ScalarAsync<long>("SELECT count(*) FROM social.language_terms"));
        Assert.Equal(4L, await target.ScalarAsync<long>("SELECT count(*) FROM social.link_rules"));

        // The API's role can't do this.
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => TermLoader.ApplyAsync(target.ApiConnectionString, plan));
    }

    // ---- building test sheets ------------------------------------------------------------------------------------

    private static string WriteCsv(string path, string[][] rows)
    {
        static string Field(string v) => v.Contains(',') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        File.WriteAllText(path, string.Join("\r\n", rows.Select(r => string.Join(",", r.Select(Field)))) + "\r\n", new UTF8Encoding(true));
        return path;
    }

    /// <summary>A minimal .xlsx: the Terms tab uses shared strings, the Links tab inline strings (both appear in real files).</summary>
    private static string WriteXlsx(string path)
    {
        var shared = new List<string>();
        int Shared(string v)
        {
            var i = shared.IndexOf(v);
            if (i >= 0) return i;
            shared.Add(v);
            return shared.Count - 1;
        }
        static string Col(int i) => ((char)('A' + i)).ToString();
        string Sheet(string[][] rows, bool sharedStrings) => "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
            + "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"
            + string.Concat(rows.Select((row, r) => $"<row r=\"{r + 1}\">" + string.Concat(row.Select((v, c) => v.Length == 0 ? "" : sharedStrings
                ? $"<c r=\"{Col(c)}{r + 1}\" t=\"s\"><v>{Shared(v)}</v></c>"
                : $"<c r=\"{Col(c)}{r + 1}\" t=\"inlineStr\"><is><t>{SecurityElement.Escape(v)}</t></is></c>")) + "</row>"))
            + "</sheetData></worksheet>";

        var terms = Sheet(TermRows, sharedStrings: true);
        var links = Sheet(LinkRows, sharedStrings: false);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string content)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            w.Write(content);
        }
        Add("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
            + "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
        Add("xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" "
            + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>"
            + "<sheet name=\"How to use\" sheetId=\"1\" r:id=\"rId1\"/><sheet name=\"Terms\" sheetId=\"2\" r:id=\"rId2\"/><sheet name=\"Links\" sheetId=\"3\" r:id=\"rId3\"/></sheets></workbook>");
        Add("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
            + "<Relationship Id=\"rId1\" Type=\"worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"worksheet\" Target=\"worksheets/sheet2.xml\"/>"
            + "<Relationship Id=\"rId3\" Type=\"worksheet\" Target=\"/xl/worksheets/sheet3.xml\"/></Relationships>");
        Add("xl/worksheets/sheet1.xml", Sheet([["Read me first"]], sharedStrings: false));
        Add("xl/worksheets/sheet2.xml", terms);
        Add("xl/worksheets/sheet3.xml", links);
        Add("xl/sharedStrings.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
            + string.Concat(shared.Select(v => $"<si><t>{SecurityElement.Escape(v)}</t></si>")) + "</sst>");
        return path;
    }
}
