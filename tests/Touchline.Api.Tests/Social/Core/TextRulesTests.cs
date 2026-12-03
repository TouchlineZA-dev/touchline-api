using System.Text;
using Touchline.Social.Core.Moderation;

namespace Touchline.Api.Tests.Social.Core;

public sealed class TextRulesTests
{
    [Fact]
    public void Clean_normalises_to_NFC_so_the_same_text_hashes_the_same()
    {
        var decomposed = "Mamelodi Sundé"; // e + combining acute
        Assert.Equal("Mamelodi Sundé", TextRules.Clean(decomposed));
        Assert.Equal(TextRules.Clean("Sundé").Normalize(NormalizationForm.FormC), TextRules.Clean("Sundé"));
    }

    [Fact]
    public void Clean_drops_control_and_invisible_formatting_characters()
    {
        Assert.Equal("Chiefs win", TextRules.Clean("Chi​efs\u0007 win‮"));
        Assert.Equal("a b", TextRules.Clean("a\tb"));
    }

    [Fact]
    public void Clean_unifies_line_breaks_trims_and_collapses_blank_lines()
    {
        Assert.Equal("one\n\ntwo\nthree", TextRules.Clean("  one\r\n\r\n\r\n\r\ntwo\rthree  "));
        Assert.Equal("", TextRules.Clean(null));
        Assert.Equal("", TextRules.Clean(" ​ \n "));
    }

    [Fact]
    public void CleanLine_makes_one_line_with_single_spaces()
    {
        Assert.Equal("Chiefs v Pirates", TextRules.CleanLine("Chiefs\nv   Pirates"));
    }

    [Fact]
    public void Check_reports_empty_and_too_long()
    {
        Assert.Null(TextRules.Check("ok", "The post", 10));
        Assert.Equal("The post can't be empty.", TextRules.Check("", "The post", 10));
        Assert.Contains("at most 3 characters", TextRules.Check("abcd", "The post", 3));
    }
}
