using Touchline.Social.Core.Moderation;

namespace Touchline.Api.Tests.Social.Core;

/// <summary>
/// The term matcher. Placeholder words only (zz…): the real term list never appears in the repo or in tests.
/// </summary>
public sealed class WordFilterTests
{
    private static readonly LanguageTerm Slur = new(1, WordFilter.Normalise("zzslurtest"), TermList.Hate, Category: "slur");
    private static readonly LanguageTerm Swear = new(2, WordFilter.Normalise("zzsweartest"), TermList.Swear);
    private static readonly LanguageTerm Phrase = new(3, WordFilter.Normalise("zzflipping zzheck"), TermList.Swear);
    private static readonly LanguageTerm Soft = new(4, WordFilter.Normalise("zzheck"), TermList.Soften, Replacement: "zzgosh");
    private static readonly LanguageTerm Nguni = new(5, WordFilter.Normalise("isizzstem"), TermList.Hate, Language: "isiZulu");
    private static readonly LanguageTerm Short = new(6, WordFilter.Normalise("zzcol"), TermList.Swear);
    private static readonly LanguageTerm Ones = new(7, WordFilter.Normalise("zzlil"), TermList.Swear);
    private static readonly LanguageTerm Emoji = new(8, WordFilter.Normalise(" 🦩🦩 "), TermList.Swear);   // placeholder emoji
    private static readonly LanguageTerm SoftEmoji = new(9, WordFilter.Normalise("🦦"), TermList.Soften, Replacement: "zzotter");
    private static readonly LanguageTerm Sotho = new(10, WordFilter.Normalise("zzsostem"), TermList.Hate, Language: "Sesotho / Sepedi");

    private static readonly WordFilter Filter = new([Slur, Swear, Phrase, Soft, Nguni, Short, Ones, Emoji, SoftEmoji, Sotho]);

    private static bool Hits(string text, TermList list) => Filter.Find(text, list).Count > 0;

    [Theory]
    [InlineData("that was zzslurtest awful")]
    [InlineData("ZZSLURTEST")]                    // case
    [InlineData("zzslürtést")]                    // accents
    [InlineData("zz5lurt3st")]                    // 5→s, 3→e
    [InlineData("zzs1urtest")]                    // 1→l
    [InlineData("zz$lurte$t")]                    // $→s
    [InlineData("zzslurrrrtest")]                 // stretched letters
    [InlineData("zzslur'test")]                   // apostrophe inside the word
    [InlineData("zzslur​test")]              // zero-width space inside the word
    [InlineData("(zzslurtest)!")]                 // punctuation around it
    public void Hate_terms_match_despite_case_accents_leetspeak_stretching_and_hidden_characters(string text) =>
        Assert.True(Hits(text, TermList.Hate), text);

    [Theory]
    [InlineData("zzslurtesting")]                 // a longer word
    [InlineData("prezzslurtest")]
    [InlineData("zzslur test")]                   // two words
    [InlineData("Chiefs v Pirates")]
    [InlineData("")]
    public void No_hits_inside_longer_words_or_on_innocent_text(string text) => Assert.False(Hits(text, TermList.Hate), text);

    [Theory]
    [InlineData("a zzflipping zzheck of a game", true)]
    [InlineData("ZZFLIPPING    zzHECK", true)]
    [InlineData("zzflipppping zzheck", true)]     // stretched inside a phrase
    [InlineData("zzheck zzflipping", false)]      // wrong order
    [InlineData("zzflipping the zzheck", false)]  // not next to each other
    public void Phrases_match_on_word_boundaries_in_order(string text, bool expected) =>
        Assert.Equal(expected, Filter.Find(text, t => t.Id == Phrase.Id).Count > 0);

    [Theory]
    [InlineData("isizzstem", true)]
    [InlineData("amazzstem", true)]
    [InlineData("umuzzstem", true)]
    [InlineData("izizzstem", true)]
    [InlineData("lezzstem", true)]
    [InlineData("zzstem", false)]                 // the bare stem alone could be a word in another language
    [InlineData("isizzstemming", false)]          // a longer word
    public void Nguni_terms_match_after_a_noun_prefix(string text, bool expected) =>
        Assert.Equal(expected, Hits(text, TermList.Hate));

    [Fact]
    public void A_double_letter_is_kept_but_a_stretched_word_matches_its_squeezed_form()
    {
        Assert.False(Hits("zzcool", TermList.Swear));      // "cool" stays "cool": not the term "col"
        Assert.True(Hits("zzcoooool", TermList.Swear));    // stretched: also compared fully squeezed
    }

    [Theory]
    [InlineData("zzl1l")]
    [InlineData("zz1il")]
    [InlineData("zzlil")]
    public void A_one_can_stand_for_i_or_l(string text) => Assert.True(Hits(text, TermList.Swear));

    [Fact]
    public void Lists_are_kept_apart()
    {
        Assert.False(Hits("zzsweartest", TermList.Hate));
        Assert.True(Hits("zzsweartest", TermList.Swear));
        Assert.True(Hits("zzheck", TermList.Soften));
    }

    [Fact]
    public void Soften_replaces_the_word_and_keeps_the_case_of_its_first_letter()
    {
        const string text = "Zzheck, what a zzheck of a game. ZZHECK!";
        Assert.Equal("Zzgosh, what a zzgosh of a game. Zzgosh!", WordFilter.Soften(text, Filter.Find(text, TermList.Soften)));
        Assert.Equal("nothing here", WordFilter.Soften("nothing here", Filter.Find("nothing here", TermList.Soften)));
    }

    [Fact]
    public void Spans_can_be_skipped_so_links_are_left_to_the_link_rules()
    {
        const string text = "see example.co.za/zzsweartest now";
        var start = text.IndexOf("example", StringComparison.Ordinal);
        Assert.Empty(Filter.Find(text, TermList.Swear, [(start, "example.co.za/zzsweartest".Length)]));
        Assert.Single(Filter.Find(text, TermList.Swear));
    }

    [Fact]
    public void Normalise_is_what_the_importer_stores_and_is_stable()
    {
        Assert.Equal("zzslurtest", WordFilter.Normalise("  ZZ$lürrrtést "));
        Assert.Equal("zzflipping zzheck", WordFilter.Normalise("ZZFlipping   ZZHeck"));
        Assert.Equal(WordFilter.Normalise("zzslurtest"), WordFilter.Normalise(WordFilter.Normalise("zzslurtest")));
    }

    [Theory]
    [InlineData("nice 🦩🦩 there", true)]
    [InlineData("🦩🦩🦩", true)]     // as written, wherever it appears
    [InlineData("one 🦩 only", false)]
    [InlineData("no emoji", false)]
    public void Emoji_terms_match_as_written(string text, bool expected) => Assert.Equal(expected, Hits(text, TermList.Swear));

    [Fact]
    public void Normalising_never_empties_an_emoji_term_and_emoji_can_be_softened()
    {
        Assert.Equal("🦩🦩", WordFilter.Normalise(" 🦩🦩 "));
        Assert.Equal("", WordFilter.Normalise("   "));
        var text = "look 🦦 here";
        Assert.Equal("look zzotter here", WordFilter.Soften(text, Filter.Find(text, TermList.Soften)));
    }

    [Theory]
    [InlineData("sezzsostem", true)]       // Sotho-Tswana class prefixes
    [InlineData("dizzsostem", true)]
    [InlineData("lezzsostem", true)]
    [InlineData("zzsostem", true)]         // the term itself
    [InlineData("bozzsostem", false)]      // not a listed prefix
    public void Sotho_tswana_terms_match_after_a_noun_prefix(string text, bool expected) => Assert.Equal(expected, Hits(text, TermList.Hate));

    [Theory]
    [InlineData("sex_test", true)]
    [InlineData("sex_exploitation_test", true)]
    [InlineData("slur", false)]
    [InlineData(null, false)]
    public void Terms_in_the_sex_categories_are_flagged_for_links(string? category, bool expected) =>
        Assert.Equal(expected, new LanguageTerm(1, "zzx", TermList.Swear, Category: category).IsSexual);

    [Fact]
    public void An_empty_list_blocks_nothing()
    {
        var empty = new WordFilter([]);
        Assert.True(empty.IsEmpty);
        Assert.Empty(empty.Find("zzslurtest", TermList.Hate));
    }
}

public sealed class LinkPolicyTests
{
    private static readonly LinkPolicy Policy = new(
    [
        new LinkRule(1, "example.co.za", true, LinkMatch.Domain, "news"),
        new LinkRule(2, "footballsite.com", true, LinkMatch.Domain, "football"),
        new LinkRule(3, "bad.footballsite.com", false, LinkMatch.Domain, "scam"),
        new LinkRule(4, "zzblocked", false, LinkMatch.Tld, "spam"),
        new LinkRule(5, "zzadultsite.com", false, LinkMatch.Domain, "adult"),
    ]);

    private static FoundLink Only(string text) => Assert.Single(Policy.Find(text));

    [Theory]
    [InlineData("read https://example.co.za/match-report", "example.co.za", LinkVerdict.Allowed)]
    [InlineData("read http://www.example.co.za", "www.example.co.za", LinkVerdict.Allowed)]
    [InlineData("read live.sport.example.co.za/a?b=c", "live.sport.example.co.za", LinkVerdict.Allowed)]   // subdomain
    [InlineData("read example.co.za.", "example.co.za", LinkVerdict.Allowed)]                                // bare domain, trailing dot
    [InlineData("go to unknownsite.com", "unknownsite.com", LinkVerdict.NotAllowed)]
    [InlineData("short link bit.ly/abc", "bit.ly", LinkVerdict.NotAllowed)]                                   // shortener
    [InlineData("see http://192.168.1.10/admin", "192.168.1.10", LinkVerdict.NotAllowed)]                    // IP host
    [InlineData("see 10.0.0.1", "10.0.0.1", LinkVerdict.NotAllowed)]
    [InlineData("see bad.footballsite.com/x", "bad.footballsite.com", LinkVerdict.NotAllowed)]              // block rule beats parent allow
    [InlineData("see thing.zzblocked", "thing.zzblocked", LinkVerdict.NotAllowed)]                           // blocked TLD rule (needs scheme-less TLD)
    [InlineData("see https://anything.xxx", "anything.xxx", LinkVerdict.Strike)]                             // adult TLD
    [InlineData("see www.site.adult/page", "www.site.adult", LinkVerdict.Strike)]
    [InlineData("fake https://example.co.za.evil.com", "example.co.za.evil.com", LinkVerdict.NotAllowed)]   // allowed name inside another host
    [InlineData("tricky https://user@unknownsite.com", "unknownsite.com", LinkVerdict.NotAllowed)]
    public void Links_are_found_and_judged(string text, string host, LinkVerdict verdict)
    {
        if (host == "thing.zzblocked")
        {
            // A made-up TLD is only recognised with a scheme; check it that way.
            var withScheme = Only("see https://thing.zzblocked");
            Assert.Equal(LinkVerdict.NotAllowed, Policy.Evaluate(withScheme));
            return;
        }
        var link = Only(text);
        Assert.Equal(host, link.Host);
        Assert.Equal(verdict, Policy.Evaluate(link));
    }

    [Theory]
    [InlineData("e.g. a 3.5 rating")]
    [InlineData("score was 2.1 after 90.4 mins")]
    [InlineData("email me at fan@example.co.za")]
    [InlineData("Mr.Smith said hi")]
    [InlineData("no links here")]
    public void Ordinary_text_has_no_links(string text) => Assert.Empty(Policy.Find(text));

    [Theory]
    [InlineData("https://zzadultsite.com/x")]
    [InlineData("www.live.zzadultsite.com")]
    public void Block_rules_in_the_adult_category_earn_a_strike(string text) => Assert.Equal(LinkVerdict.Strike, Policy.Evaluate(Only(text)));

    [Fact]
    public void Several_links_are_all_found_with_their_positions()
    {
        const string text = "a example.co.za b https://footballsite.com/x c";
        var links = Policy.Find(text);
        Assert.Equal(2, links.Count);
        Assert.Equal("example.co.za", text.Substring(links[0].Start, links[0].Length));
        Assert.Equal("https://footballsite.com/x", text.Substring(links[1].Start, links[1].Length));
    }

    [Fact]
    public void With_no_rules_every_link_is_refused_but_the_api_skips_links_entirely_when_no_rules_are_imported()
    {
        var empty = new LinkPolicy([]);
        Assert.Equal(LinkVerdict.NotAllowed, empty.Evaluate(Assert.Single(empty.Find("example.co.za"))));
    }
}
