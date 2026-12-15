using Flora;

namespace Flora.Tests;

/// HeardText cleanup and sentence joining tests.
public class HeardTextTests
{
    [Theory]
    [InlineData("in..........", "in…")]
    [InlineData(", , that", "that")]
    [InlineData(",...... has translated at its end into infrastructure...", "has translated at its end into infrastructure…")]
    [InlineData(". , that is causing a product twice.", "that is causing a product twice.")]
    [InlineData("that.......... in increased production", "that… in increased production")]
    [InlineData("would.. would be oversupplied.", "would… would be oversupplied.")]
    [InlineData(", and......... in alternative infrastructure routes that let's.................", "and… in alternative infrastructure routes that let's…")]
    [InlineData("whether it's in the UALE, , Saudi Arab, or the wider.", "whether it's in the UALE, Saudi Arab, or the wider.")]
    [InlineData(",, and there should be more diversified.", "and there should be more diversified.")]
    [InlineData(", you... lucrative", "you… lucrative")]
    [InlineData("of people..", "of people…")]
    [InlineData("to over 1.4 million a day.", "to over 1.4 million a day.")]
    [InlineData("The U.S. said no.", "The U.S. said no.")]
    [InlineData("，，我们周四上线。。。", "我们周四上线…")]
    [InlineData("........", "")]
    public void CleanStrayMarks(string input, string expected) => Assert.Equal(expected, HeardText.Clean(input));

    [Fact]
    public void JoinOnlyWhatCarriesOn()
    {
        Assert.True(HeardText.Continues("that… in increased production that you would have expected at this",
            "because I think as soon as this crisis is over,", 0.2, true));
        Assert.True(HeardText.Continues("in, diesel and gasoline crisis in Russia that is combined with the Middle",
            "that is causing a product twice.", 0.1, false));
        Assert.True(HeardText.Continues("So, I think the long term headwinds for global energy markets are going to be.",
            "in the, and in the getting the tanker market back", 0.3, true));
        Assert.False(HeardText.Continues("It's not just rhetoric.", "it costs a lot more to transport.", 0.2, false));
        Assert.False(HeardText.Continues("are going to be.", "So the tanker market", 0.2, true));
        Assert.False(HeardText.Continues("Is it the headlines that are moving markets?", "or is it more", 0.1, true));
        Assert.False(HeardText.Continues("at this", "because I think", 2.4, true));
        Assert.False(HeardText.Continues(string.Concat(Enumerable.Repeat("word ", 40)), "and more", 0.1, true));
        Assert.True(HeardText.Continues(string.Concat(Enumerable.Repeat("word ", 39)), "and five or six more words", 0.1, true));
        Assert.True(HeardText.Continues("我们下周", "再看这个方案", 0.3, true));
        Assert.False(HeardText.Continues("我们下周再看。", "这个方案", 0.3, true));
    }

    [Theory]
    [InlineData("are going to be.", "in the tanker market", "are going to be in the tanker market")]
    [InlineData("at this", "because I think", "at this because I think")]
    [InlineData("between…", "loading a ship.", "between… loading a ship.")]
    [InlineData("我们下周", "再看", "我们下周再看")]
    public void JoinedText(string a, string b, string expected) => Assert.Equal(expected, HeardText.Join(a, b));

    [Theory]
    [InlineData("[laughter]", "")]
    [InlineData("[Music] Hello everyone (applause)", "Hello everyone")]
    [InlineData("♪ la la la ♪ Good morning", "Good morning")]
    [InlineData("without needing to (static buzzing) purge a lot", "without needing to purge a lot")]
    [InlineData("let's talk about [VIDEO PLAY what that means.", "let's talk about what that means.")]
    [InlineData("API (v2) [important]", "API (v2) [important]")]
    public void StripsWhisperSoundTagsOnly(string input, string expected) => Assert.Equal(expected, HeardText.Clean(input));

    [Fact]
    public void JoinedCutLineStripsTrailingEllipsis()
    {
        Assert.Equal("And if you remember the H2C used it.",
            HeardText.Join("And if you remember…", "the H2C used it.", stripEllipsis: true));
        Assert.Equal("我们之前聊过这个方案",
            HeardText.Join("我们之前聊过…", "这个方案", stripEllipsis: true));
        // Non-cut hesitation ellipsis stays intact by default.
        Assert.Equal("between… loading a ship.", HeardText.Join("between…", "loading a ship."));
    }

    [Fact]
    public void ConvertsTraditionalChineseToSimplified()
    {
        Assert.Equal("原来这个社会对于女性的要求是贤妻良母，现代的独立女性不能够有情感的动摇",
            HeardText.ToSimplified("原來這個社會對於女性的要求是賢妻良母，現代的獨立女性不能夠有情感的動搖"));
        const string plain = "已经是简体中文 Hello 123";
        Assert.Same(plain, HeardText.ToSimplified(plain));
    }
}
