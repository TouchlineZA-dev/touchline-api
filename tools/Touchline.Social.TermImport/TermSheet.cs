using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Touchline.Social.Core.Moderation;

namespace Touchline.Social.TermImport;

public sealed record ImportTerm(string Term, string List, string? Replacement, string? Category, string? Language);

public sealed record ImportRule(string Domain, string Rule, string Match, string? Category);

/// <summary>What will be loaded, and what was skipped, why and on which sheet rows (counts and row numbers only: no terms).</summary>
public sealed class ImportPlan
{
    public List<ImportTerm> Terms { get; } = [];
    public List<ImportRule> Rules { get; } = [];
    /// <summary>Skip reason → the sheet row numbers skipped for it (row 1 is the header).</summary>
    public SortedDictionary<string, List<int>> TermsSkipped { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, List<int>> RulesSkipped { get; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, int> TermsLoadedPerList =>
        new[] { "hate", "swear", "soften" }.ToDictionary(l => l, l => Terms.Count(t => t.List == l));

    public IReadOnlyDictionary<string, int> RulesLoadedPerRule =>
        new[] { "allow", "block" }.ToDictionary(r => r, r => Rules.Count(x => x.Rule == r));

    internal static void Skip(SortedDictionary<string, List<int>> into, string reason, int row)
    {
        if (!into.TryGetValue(reason, out var rows)) into[reason] = rows = [];
        rows.Add(row);
    }

    /// <summary>Row numbers as ranges: "5-9, 12".</summary>
    public static string Ranges(IReadOnlyList<int> rows)
    {
        var parts = new List<string>();
        var sorted = rows.Order().ToList();
        for (var i = 0; i < sorted.Count;)
        {
            var j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
            parts.Add(i == j ? $"{sorted[i]}" : $"{sorted[i]}-{sorted[j]}");
            i = j + 1;
        }
        return string.Join(", ", parts);
    }
}

/// <summary>
/// Reads the term sheet. Terms tab: term,list,replacement,category,language,source,status,added_by,notes. Only rows with
/// status Approved and list hate, swear or soften are loaded; terms are normalised exactly like the API's WordFilter and
/// de-duplicated. Links tab: domain,rule,match,category,status,added_by,notes; Approved rows only, placeholders and
/// built-in rules (a domain starting with "(") skipped; "domain + subdomains" is match domain, "top-level domain" is tld.
/// </summary>
public static class TermSheet
{
    public static readonly string[] TermHeader = ["term", "list", "replacement", "category", "language", "source", "status", "added_by", "notes"];
    public static readonly string[] LinkHeader = ["domain", "rule", "match", "category", "status", "added_by", "notes"];

    public static ImportPlan Plan(IReadOnlyList<string[]> termRows, IReadOnlyList<string[]> linkRows)
    {
        var plan = new ImportPlan();
        PlanTerms(plan, termRows);
        PlanLinks(plan, linkRows);
        return plan;
    }

    private static void PlanTerms(ImportPlan plan, IReadOnlyList<string[]> rows)
    {
        if (rows.Count == 0) return;
        var col = Columns(rows[0], TermHeader, "Terms");
        var seen = new HashSet<(string, string)>();
        for (var index = 1; index < rows.Count; index++)
        {
            var row = rows[index];
            var rowNumber = index + 1;
            string Get(string name) => Cell(row, col[name]);
            if (row.All(string.IsNullOrWhiteSpace)) { ImportPlan.Skip(plan.TermsSkipped, "blank row", rowNumber); continue; }
            var status = Get("status");
            if (!status.Equals("Approved", StringComparison.OrdinalIgnoreCase))
            {
                ImportPlan.Skip(plan.TermsSkipped, $"status {Label(status, KnownStatuses)}", rowNumber);
                continue;
            }
            var list = Get("list").ToLowerInvariant();
            if (list is not ("hate" or "swear" or "soften"))
            {
                ImportPlan.Skip(plan.TermsSkipped, $"list {Label(list, KnownLists)}", rowNumber);
                continue;
            }
            var term = WordFilter.Normalise(Get("term"));
            if (term.Length == 0) { ImportPlan.Skip(plan.TermsSkipped, "no term", rowNumber); continue; }
            var replacement = Get("replacement");
            if (list == "soften" && replacement.Length == 0) { ImportPlan.Skip(plan.TermsSkipped, "soften without a replacement", rowNumber); continue; }
            if (!seen.Add((term, list))) { ImportPlan.Skip(plan.TermsSkipped, "duplicate", rowNumber); continue; }
            plan.Terms.Add(new ImportTerm(term, list, list == "soften" ? replacement : null, Null(Get("category")), Null(Get("language"))));
        }
    }

    private static void PlanLinks(ImportPlan plan, IReadOnlyList<string[]> rows)
    {
        if (rows.Count == 0) return;
        var col = Columns(rows[0], LinkHeader, "Links");
        var seen = new HashSet<(string, string)>();
        for (var index = 1; index < rows.Count; index++)
        {
            var row = rows[index];
            var rowNumber = index + 1;
            string Get(string name) => Cell(row, col[name]);
            if (row.All(string.IsNullOrWhiteSpace)) { ImportPlan.Skip(plan.RulesSkipped, "blank row", rowNumber); continue; }
            var status = Get("status");
            if (!status.Equals("Approved", StringComparison.OrdinalIgnoreCase))
            {
                ImportPlan.Skip(plan.RulesSkipped, $"status {Label(status, KnownStatuses)}", rowNumber);
                continue;
            }
            var rawDomain = Get("domain");
            if (rawDomain.StartsWith('(')) { ImportPlan.Skip(plan.RulesSkipped, "placeholder or built-in rule", rowNumber); continue; }
            var rule = Get("rule").ToLowerInvariant();
            if (rule is not ("allow" or "block")) { ImportPlan.Skip(plan.RulesSkipped, $"rule {Label(rule, [])}", rowNumber); continue; }
            var match = MatchOf(Get("match"));
            if (match is null) { ImportPlan.Skip(plan.RulesSkipped, "unknown match", rowNumber); continue; }
            var domain = Domain(rawDomain);
            if (domain.Length == 0) { ImportPlan.Skip(plan.RulesSkipped, "no domain", rowNumber); continue; }
            if (!seen.Add((domain, match))) { ImportPlan.Skip(plan.RulesSkipped, "duplicate", rowNumber); continue; }
            plan.Rules.Add(new ImportRule(domain, rule, match, Null(Get("category"))));
        }
    }

    private static readonly string[] KnownStatuses = ["Approved", "Needs review", "Proposed", "Not used", "Drop", "Rejected"];
    private static readonly string[] KnownLists = ["hate", "swear", "soften", "drop"];

    /// <summary>
    /// A skip reason's label: a known value as written in the sheet's instructions, "(blank)", or "(other)". Never the cell's
    /// own text, so a term typed into the wrong column can't be printed.
    /// </summary>
    private static string Label(string value, string[] known) =>
        value.Length == 0 ? "(blank)" : known.FirstOrDefault(k => k.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? "(other)";

    private static string? MatchOf(string match)
    {
        var m = match.Trim().ToLowerInvariant();
        if (m.Contains("subdomain", StringComparison.Ordinal) || m == "domain") return "domain";
        if (m.Contains("top-level", StringComparison.Ordinal) || m.Contains("top level", StringComparison.Ordinal) || m == "tld") return "tld";
        if (m is "ip" or "ip address" or "ip-address") return "ip";
        return null;
    }

    /// <summary>Lower case, no scheme, no "www.", no path, no leading or trailing dot.</summary>
    public static string Domain(string raw)
    {
        var d = raw.Trim().ToLowerInvariant();
        var scheme = d.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) d = d[(scheme + 3)..];
        var slash = d.IndexOfAny(['/', '?', '#']);
        if (slash >= 0) d = d[..slash];
        if (d.StartsWith("www.", StringComparison.Ordinal)) d = d[4..];
        if (d.StartsWith("*.", StringComparison.Ordinal)) d = d[2..];
        return d.Trim('.').Trim();
    }

    private static Dictionary<string, int> Columns(string[] header, string[] expected, string tab)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Length; i++)
        {
            var name = header[i].Trim().ToLowerInvariant().Replace(' ', '_');
            if (name.Length > 0 && !map.ContainsKey(name)) map[name] = i;
        }
        var missing = expected.Where(e => !map.ContainsKey(e)).ToList();
        if (missing.Count > 0) throw new InvalidDataException($"The {tab} tab is missing column(s): {string.Join(", ", missing)}.");
        return map;
    }

    private static string Cell(string[] row, int index) => index < row.Length ? (row[index] ?? "").Trim() : "";

    private static string? Null(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---- Reading files -------------------------------------------------------------------------------------------

    /// <summary>The rows of each sheet in an .xlsx, by sheet name (cell text only; shared and inline strings, numbers).</summary>
    public static Dictionary<string, List<string[]>> ReadXlsx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace pkg = "http://schemas.openxmlformats.org/package/2006/relationships";

        XDocument Load(string name) => XDocument.Load(zip.GetEntry(name)?.Open() ?? throw new InvalidDataException($"Not an .xlsx file ({name} missing)."));

        var shared = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is not null)
        {
            shared.AddRange(Load("xl/sharedStrings.xml").Root!.Elements(main + "si").Select(si => string.Concat(si.Descendants(main + "t").Select(t => t.Value))));
        }
        var rels = Load("xl/_rels/workbook.xml.rels").Root!.Elements(pkg + "Relationship")
            .ToDictionary(r => (string)r.Attribute("Id")!, r => (string)r.Attribute("Target")!);
        var sheets = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in Load("xl/workbook.xml").Root!.Element(main + "sheets")!.Elements(main + "sheet"))
        {
            var target = rels[(string)sheet.Attribute(rel + "id")!].TrimStart('/');
            var entry = target.StartsWith("xl/", StringComparison.Ordinal) ? target : "xl/" + target;
            var rows = new List<string[]>();
            foreach (var row in Load(entry).Descendants(main + "row"))
            {
                // Keep list index + 1 equal to the sheet row number (rows with no cells may be missing from the file).
                if ((string?)row.Attribute("r") is { } rowRef && int.TryParse(rowRef, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rowNo))
                {
                    while (rows.Count < rowNo - 1) rows.Add([]);
                }
                var cells = new SortedDictionary<int, string>();
                var next = 0;
                foreach (var c in row.Elements(main + "c"))
                {
                    var index = (string?)c.Attribute("r") is { } r ? ColumnIndex(r) : next;
                    next = index + 1;
                    var type = (string?)c.Attribute("t");
                    var value = type switch
                    {
                        "s" => shared[int.Parse(c.Element(main + "v")!.Value, System.Globalization.CultureInfo.InvariantCulture)],
                        "inlineStr" => string.Concat(c.Descendants(main + "t").Select(t => t.Value)),
                        _ => c.Element(main + "v")?.Value ?? "",
                    };
                    cells[index] = value;
                }
                var width = cells.Count == 0 ? 0 : cells.Keys.Max() + 1;
                rows.Add(Enumerable.Range(0, width).Select(i => cells.GetValueOrDefault(i, "")).ToArray());
            }
            sheets[(string)sheet.Attribute("name")!] = rows;
        }
        return sheets;
    }

    private static int ColumnIndex(string cellRef)
    {
        var n = 0;
        foreach (var ch in cellRef.TakeWhile(char.IsLetter)) n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        return n - 1;
    }

    /// <summary>RFC 4180 CSV (quoted fields, doubled quotes, line breaks inside quotes).</summary>
    public static List<string[]> ReadCsv(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8).TrimStart('﻿');
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else field.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"': quoted = true; break;
                case ',': row.Add(field.ToString()); field.Clear(); break;
                case '\r': break;
                case '\n': row.Add(field.ToString()); field.Clear(); rows.Add([.. row]); row.Clear(); break;
                default: field.Append(ch); break;
            }
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add([.. row]); }
        return rows;
    }
}
