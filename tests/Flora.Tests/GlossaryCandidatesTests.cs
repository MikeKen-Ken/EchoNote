using Flora;
using Xunit;

namespace Flora.Tests;

public class GlossaryCandidatesTests
{
    private static Glossary MakeGlossary(params GlossaryTerm[] terms)
    {
        var g = new Glossary(Path.Combine(Path.GetTempPath(), "flora-cand-" + Guid.NewGuid().ToString("N") + ".json"));
        foreach (var t in terms) g.Save(t);
        return g;
    }

    private static Session Meeting(string id, params NoteTerm[] terms) =>
        new() { Id = id, Notes = new MeetingNotes { Terms = [.. terms] } };

    [Fact]
    public void ATermSeenInTwoMeetingsIsOneCandidateWithBothSpellingsAndACount()
    {
        var sessions = new[]
        {
            Meeting("a", new NoteTerm { Name = "压测", Note = "压力测试", Heard = ["鸭测"] }),
            Meeting("b", new NoteTerm { Name = "压测", Heard = ["鸭册"] }),
        };
        var c = Assert.Single(GlossaryCandidates.Collect(sessions, MakeGlossary(), new HashSet<string>()));
        Assert.Equal("压测", c.Name);
        Assert.Equal("压力测试", c.Note);
        Assert.Equal(["鸭测", "鸭册"], c.Heard);
        Assert.Equal(2, c.Meetings);
    }

    [Fact]
    public void TermsTheGlossaryAlreadyKnowsAreLeftOut()
    {
        var g = MakeGlossary(new GlossaryTerm { Text = "压测", Misheard = ["鸭测"] }, new GlossaryTerm { Text = "网关" });
        var sessions = new[]
        {
            Meeting("a", new NoteTerm { Name = "压测", Heard = ["鸭测"] }, new NoteTerm { Name = "网关" },
                new NoteTerm { Name = "Kubernetes" }),
        };
        var names = GlossaryCandidates.Collect(sessions, g, new HashSet<string>()).Select(c => c.Name).ToList();
        Assert.Equal(["Kubernetes"], names);
    }

    [Fact]
    public void AKnownTermWithANewMisheardSpellingIsStillOffered()
    {
        var g = MakeGlossary(new GlossaryTerm { Text = "压测", Misheard = ["鸭测"] });
        var sessions = new[] { Meeting("a", new NoteTerm { Name = "压测", Heard = ["鸭册"] }) };
        var c = Assert.Single(GlossaryCandidates.Collect(sessions, g, new HashSet<string>()));
        Assert.Equal(["鸭册"], c.Heard);
    }

    [Fact]
    public void DismissedTermsStayOutAndCorrectedSpellingsComeFirst()
    {
        var sessions = new[]
        {
            Meeting("a", new NoteTerm { Name = "排期" }, new NoteTerm { Name = "压测", Heard = ["鸭测"] }, new NoteTerm { Name = "灰度" }),
            Meeting("b", new NoteTerm { Name = "排期" }),
        };
        var list = GlossaryCandidates.Collect(sessions, MakeGlossary(), new HashSet<string> { "灰度" });
        Assert.Equal(["压测", "排期"], list.Select(c => c.Name).ToList());
    }

    [Fact]
    public void DismissedNamesPersist()
    {
        var file = Path.Combine(Path.GetTempPath(), "flora-dismissed-" + Guid.NewGuid().ToString("N") + ".json");
        new GlossaryDismissed(file).Add(["灰度"]);
        Assert.Contains("灰度", new GlossaryDismissed(file).Names);
    }
}
