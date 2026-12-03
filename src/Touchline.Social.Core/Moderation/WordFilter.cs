using System.Globalization;
using System.Text;

namespace Touchline.Social.Core.Moderation;

/// <summary>The three term lists from the team's term sheet (social.language_terms.list).</summary>
public enum TermList
{
    Hate,
    Swear,
    Soften,
}

/// <summary>One imported term. <see cref="Term"/> is already normalised (<see cref="WordFilter.Normalise"/>).</summary>
public sealed record LanguageTerm(long Id, string Term, TermList List, string? Replacement = null, string? Category = null, string? Language = null)
{
    public static TermList ParseList(string list) => list.Trim().ToLowerInvariant() switch
    {
        "hate" => TermList.Hate,
        "swear" => TermList.Swear,
        "soften" => TermList.Soften,
        _ => throw new ArgumentException("A term list is hate, swear or soften.", nameof(list)),
    };

    /// <summary>A term in one of the sheet's sex categories (their names start with "sex"): a strike when it's inside a link.</summary>
    public bool IsSexual => Category is { } c && c.StartsWith("sex", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Where a term matched: the span in the text that was checked (whole words only).</summary>
public sealed record TermMatch(LanguageTerm Term, int Start, int Length);

/// <summary>
/// Finds the team's terms in what people type. Matching works on whole words and multi-word phrases (word boundaries,
/// so no hits inside longer normal words) after normalising both the term and the text the same way:
/// lower case; accents removed; apostrophes and zero-width characters ignored; common substitutions
/// (0→o, 1→i or l, 3→e, 4→a, 5→s, 7→t, @→a, $→s); letters repeated 3 or more times squeezed to one
/// ("fuuuun" → "fun", and a stretched word is also compared with every repeat squeezed). Terms tagged isiZulu or
/// isiXhosa (or another Nguni or Sotho-Tswana language) also match after a common noun prefix (um, umu, isi, izi, ama, i,
/// u, si, li, le, se, di) in front of their stem. Terms with no letters or digits at all (emoji) are matched as written.
/// The list itself lives in the database (social.language_terms), never in the repo.
/// </summary>
public sealed class WordFilter
{
    /// <summary>Noun prefixes put in front of a stem in isiZulu, isiXhosa and related languages, longest first.</summary>
    public static readonly IReadOnlyList<string> NguniPrefixes = ["umu", "isi", "izi", "ama", "um", "si", "li", "le", "se", "di", "i", "u"];

    private const int MinStemLength = 3;

    private readonly Dictionary<string, List<LanguageTerm>> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LanguageTerm>> _flat = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LanguageTerm>> _stems = new(StringComparer.Ordinal);
    private readonly List<(string[] Words, LanguageTerm Term)> _phrases = [];
    private readonly List<LanguageTerm> _raw = [];

    public WordFilter(IEnumerable<LanguageTerm> terms)
    {
        foreach (var term in terms)
        {
            var words = Words(term.Term);
            if (words.Length == 0)
            {
                // Emoji and other terms without letters or digits: matched exactly as written (see Normalise).
                if (term.Term.Trim().Length == 0) continue;
                _raw.Add(term with { Term = term.Term.Trim() });
                Count++;
                continue;
            }
            Count++;
            if (words.Length > 1)
            {
                _phrases.Add((words, term));
                continue;
            }
            Add(_exact, words[0], term);
            Add(_flat, SqueezeAll(words[0]), term);
            if (IsNguni(term.Language))
            {
                var stem = StemOf(words[0]);
                Add(_stems, stem, term);
                if (stem != words[0]) Add(_stems, words[0], term);
            }
        }
        // Longest phrases first, so "a b c" wins over "a b".
        _phrases.Sort((a, b) => b.Words.Length.CompareTo(a.Words.Length));
    }

    /// <summary>How many terms (single words and phrases) the filter holds.</summary>
    public int Count { get; }

    public bool IsEmpty => Count == 0;

    /// <summary>
    /// Every match of a term on <paramref name="list"/> in <paramref name="text"/>, left to right, without overlaps.
    /// Spans inside <paramref name="skip"/> (for example links, which have their own rules) are ignored.
    /// </summary>
    public IReadOnlyList<TermMatch> Find(string text, TermList list, IReadOnlyList<(int Start, int Length)>? skip = null) =>
        Find(text, t => t.List == list, skip);

    public IReadOnlyList<TermMatch> Find(string text, Func<LanguageTerm, bool> which, IReadOnlyList<(int Start, int Length)>? skip = null)
    {
        var matches = new List<TermMatch>();
        if (IsEmpty || string.IsNullOrEmpty(text)) return matches;
        var tokens = Tokenize(text).Where(t => skip is null || !skip.Any(s => t.Start < s.Start + s.Length && s.Start < t.Start + t.Length)).ToList();
        for (var i = 0; i < tokens.Count; i++)
        {
            var hit = PhraseAt(tokens, i, which, out var used) ?? WordAt(tokens[i], which);
            if (hit is null) continue;
            if (used == 0) used = 1;
            var last = tokens[i + used - 1];
            matches.Add(new TermMatch(hit, tokens[i].Start, last.Start + last.Length - tokens[i].Start));
            i += used - 1;
        }
        if (_raw.Count > 0) AddRaw(text, which, skip, matches);
        return matches;
    }

    /// <summary>Exact occurrences of emoji terms, merged into <paramref name="matches"/> in text order without overlaps.</summary>
    private void AddRaw(string text, Func<LanguageTerm, bool> which, IReadOnlyList<(int Start, int Length)>? skip, List<TermMatch> matches)
    {
        bool Overlaps(int start, int length, int s, int l) => start < s + l && s < start + length;
        foreach (var term in _raw.Where(which).OrderByDescending(t => t.Term.Length))
        {
            for (var at = text.IndexOf(term.Term, StringComparison.Ordinal); at >= 0; at = text.IndexOf(term.Term, at + term.Term.Length, StringComparison.Ordinal))
            {
                var length = term.Term.Length;
                if (skip is not null && skip.Any(s => Overlaps(at, length, s.Start, s.Length))) continue;
                if (matches.Any(m => Overlaps(at, length, m.Start, m.Length))) continue;
                matches.Add(new TermMatch(term, at, length));
            }
        }
        matches.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    /// <summary>
    /// Replaces each soften match with its term's replacement, keeping the case of the first letter ("Heck" → "Gosh").
    /// Returns the text unchanged when nothing matched.
    /// </summary>
    public static string Soften(string text, IReadOnlyList<TermMatch> matches)
    {
        if (matches.Count == 0) return text;
        var sb = new StringBuilder(text);
        foreach (var m in matches.OrderByDescending(m => m.Start))
        {
            var replacement = m.Term.Replacement ?? "";
            if (replacement.Length > 0 && char.IsUpper(text[m.Start]))
            {
                replacement = char.ToUpperInvariant(replacement[0]) + replacement[1..];
            }
            sb.Remove(m.Start, m.Length).Insert(m.Start, replacement);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The form a term is stored in (social.language_terms.term): its words normalised and joined by one space.
    /// The importer uses this, so stored terms and checked text are normalised by exactly the same code.
    /// Normalisation never turns a term into nothing: a term without letters or digits (emoji) is kept as written, trimmed.
    /// </summary>
    public static string Normalise(string term)
    {
        var words = Words(term);
        return words.Length > 0 ? string.Join(' ', words) : (term ?? "").Trim().Normalize(NormalizationForm.FormC);
    }

    /// <summary>The normalised words of a text (primary form: 1 read as i).</summary>
    public static string[] Words(string text) => Tokenize(text).Select(t => t.Forms[0]).ToArray();

    /// <summary>A word in the checked text: where it is, and its normalised forms (more than one when a 1 could be i or l).</summary>
    public sealed record Token(int Start, int Length, string[] Forms, bool Stretched);

    /// <summary>Splits text into words (letters, digits, @ and $), ignoring apostrophes and zero-width characters inside them.</summary>
    public static IReadOnlyList<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            if (!IsWordChar(text[i]) || IsJoiner(text[i]))
            {
                i++;
                continue;
            }
            var start = i;
            while (i < text.Length && (IsWordChar(text[i]) || (IsJoiner(text[i]) && i + 1 < text.Length && IsWordChar(text[i + 1]))))
            {
                i++;
            }
            var raw = text[start..i];
            var (forms, stretched) = FormsOf(raw);
            if (forms.Length > 0 && forms[0].Length > 0) tokens.Add(new Token(start, i - start, forms, stretched));
        }
        return tokens;
    }

    // ---- matching ---------------------------------------------------------------------------------------------

    private LanguageTerm? WordAt(Token token, Func<LanguageTerm, bool> which)
    {
        foreach (var form in token.Forms)
        {
            if (First(_exact, form, which) is { } exact) return exact;
            // A stretched word ("fuuuun") is also compared with every repeat squeezed.
            if (token.Stretched && First(_flat, SqueezeAll(form), which) is { } flat) return flat;
            // Nguni terms: a noun prefix in front of the stem. The bare stem alone never matches (it could be a normal
            // word in another language); the exact term is already covered above.
            foreach (var prefix in NguniPrefixes)
            {
                if (form.Length - prefix.Length < MinStemLength || !form.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (First(_stems, form[prefix.Length..], which) is { } nguni) return nguni;
            }
        }
        return null;
    }

    private LanguageTerm? PhraseAt(IReadOnlyList<Token> tokens, int i, Func<LanguageTerm, bool> which, out int used)
    {
        used = 0;
        foreach (var (words, term) in _phrases)
        {
            if (i + words.Length > tokens.Count || !which(term)) continue;
            var ok = true;
            for (var j = 0; j < words.Length && ok; j++)
            {
                var t = tokens[i + j];
                ok = t.Forms.Contains(words[j]) || (t.Stretched && t.Forms.Any(f => SqueezeAll(f) == SqueezeAll(words[j])));
            }
            if (!ok) continue;
            used = words.Length;
            return term;
        }
        return null;
    }

    private static LanguageTerm? First(Dictionary<string, List<LanguageTerm>> index, string key, Func<LanguageTerm, bool> which) =>
        index.TryGetValue(key, out var list) ? list.FirstOrDefault(which) : null;

    private static void Add(Dictionary<string, List<LanguageTerm>> index, string key, LanguageTerm term)
    {
        if (!index.TryGetValue(key, out var list)) index[key] = list = [];
        list.Add(term);
    }

    // ---- normalisation ----------------------------------------------------------------------------------------

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch is '@' or '$' || IsJoiner(ch)
        || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark;

    /// <summary>Characters ignored inside a word: apostrophes and zero-width/format characters ("can't" is one word).</summary>
    private static bool IsJoiner(char ch) => ch is '\'' or '’' or '‘' or 'ʼ' or '`'
        || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format;

    private static (string[] Forms, bool Stretched) FormsOf(string raw)
    {
        var decomposed = raw.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (IsJoiner(ch) || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(ch switch
            {
                '0' => 'o', '3' => 'e', '4' => 'a', '5' => 's', '7' => 't', '@' => 'a', '$' => 's',
                _ => ch,
            });
        }
        var mapped = sb.ToString();
        var stretched = HasRun(mapped, 3);
        var squeezed = Squeeze3(mapped);
        // 1 can stand for i or l: try both (capped, so a long number can't blow up the work).
        var ones = squeezed.Count(c => c == '1');
        if (ones == 0) return ([squeezed], stretched);
        if (ones > 3) return ([squeezed.Replace('1', 'i')], stretched);
        var forms = new List<string> { "" };
        foreach (var ch in squeezed)
        {
            forms = ch == '1' ? forms.SelectMany(f => new[] { f + 'i', f + 'l' }).ToList() : forms.Select(f => f + ch).ToList();
        }
        return (forms.Select(Squeeze3).Distinct().ToArray(), stretched);
    }

    private static bool HasRun(string s, int length)
    {
        var run = 1;
        for (var i = 1; i < s.Length; i++)
        {
            run = s[i] == s[i - 1] ? run + 1 : 1;
            if (run >= length && char.IsLetter(s[i])) return true;
        }
        return false;
    }

    /// <summary>Letters repeated 3 or more times become one ("gooool" → "gol"); doubles stay ("good").</summary>
    private static string Squeeze3(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var j = i;
            while (j < s.Length && s[j] == s[i]) j++;
            var run = j - i;
            sb.Append(s[i], run >= 3 && char.IsLetter(s[i]) ? 1 : run);
            i = j;
        }
        return sb.ToString();
    }

    private static string SqueezeAll(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (sb.Length == 0 || sb[^1] != ch) sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool IsNguni(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        var l = language.Trim().ToLowerInvariant();
        // Nguni (isiZulu, isiXhosa, siSwati, isiNdebele) and Sotho-Tswana (Sesotho, Sepedi, Setswana), whose nouns take
        // the prefixes in NguniPrefixes (le/se/di are Sotho-Tswana class prefixes).
        return l is "zu" or "xh" or "ss" or "nr" or "nd" or "st" or "nso" or "tn" or "nguni" || l.Contains("zulu") || l.Contains("xhosa")
            || l.Contains("swati") || l.Contains("ndebele") || l.Contains("nguni") || l.Contains("sotho") || l.Contains("sepedi")
            || l.Contains("tswana");
    }

    /// <summary>A term's stem: the term without a leading noun prefix, when what's left is long enough to be a stem.</summary>
    private static string StemOf(string word)
    {
        foreach (var prefix in NguniPrefixes)
        {
            if (word.StartsWith(prefix, StringComparison.Ordinal) && word.Length - prefix.Length >= MinStemLength) return word[prefix.Length..];
        }
        return word;
    }
}
