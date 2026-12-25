namespace Flora.Tests;

[Collection("ProjectMemory")]
public sealed class ProjectMemoryTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("project-note-");
    private ProjectMemory Open() => new(temp.FullName);
    private string FileName => Path.Combine(temp.FullName, "project-memory.json");
    public void Dispose() => temp.Delete(true);

    [Fact]
    public void IndependentLocalCopySurvivesRestartAndNeverMovesToAnotherProject()
    {
        var db = Open();
        Assert.Empty(db.Read("a"));
        var saved = db.Save("a", MemoryKind.Preference, " 本地运行 ", " 会议 ", customer: " 客户甲 ");
        Assert.True(Guid.TryParseExact(saved.Id, "N", out _));
        Assert.Equal(DateTimeKind.Utc, saved.UpdatedUtc.Kind);
        Assert.Equal("客户甲", saved.Customer);
        Assert.Equal("本地运行", saved.Text);
        Assert.Equal("会议", saved.Source);
        Assert.Equal(saved, Assert.Single(Open().Read("a")));
        Assert.Empty(Open().Read("b"));
        Assert.Empty(new ProjectMemory(Path.Combine(temp.FullName, "other")).Read("a"));
        Assert.Throws<InvalidOperationException>(() => db.Save("b", saved.Kind, "new", "", saved));
        var other = db.Save("b", saved.Kind, saved.Text, saved.Source, customer: saved.Customer);
        Assert.NotEqual(other.Id, saved.Id);
        db.Remove(saved);
        Assert.Empty(Open().Read("a"));
        Assert.Equal(other, Assert.Single(Open().Read("b")));
        Assert.Equal("b", Assert.Single(Open().GroupIds()));
    }

    [Fact]
    public void ContextRequiresBothUnmodifiedTextAndAnExistingProject()
    {
        var store = new SessionStore(temp.FullName);
        var group = store.CreateGroup("Test");
        var memory = Open();
        var note = memory.Save(group.Id, MemoryKind.Requirement, "first", "");
        Assert.True(ProjectContext.IsCurrent(Open(), store, [note]));
        var updated = memory.Save(group.Id, note.Kind, "second", "", note);
        Assert.False(ProjectContext.IsCurrent(Open(), store, [note]));
        Assert.True(ProjectContext.IsCurrent(Open(), store, [updated]));
        store.DeleteGroup(group.Id);
        Assert.False(ProjectContext.IsCurrent(Open(), store, [updated]));
        Assert.Equal(updated, Assert.Single(Open().Read(group.Id)));
    }

    [Fact]
    public void RejectsStaleEditsDeletesAndAccidentalDuplicates()
    {
        var db = Open();
        var old = db.Save("a", MemoryKind.Decision, "original", "", customer: "甲");
        var edit = Open().Save("a", MemoryKind.Requirement, "updated", "meeting", old);
        Assert.Equal(old.Id, edit.Id);
        Assert.Equal(old.Customer, edit.Customer);
        Assert.True(edit.UpdatedUtc > old.UpdatedUtc);
        Assert.Throws<InvalidOperationException>(() => db.Remove(old));
        Assert.Throws<InvalidOperationException>(() => db.Save("a", old.Kind, "cannot overwrite", "", old));
        Assert.Equal(edit, Assert.Single(db.Read("a")));
        var other = db.Save("a", MemoryKind.Preference, "second", "", customer: "乙");
        Assert.Throws<InvalidOperationException>(() => db.Save("a", edit.Kind, edit.Text, edit.Source, other, edit.Customer));
        Assert.Equal(2, db.Read("a").Length);
        db.Remove(edit);
        Assert.Throws<InvalidOperationException>(() => db.Save("a", edit.Kind, "cannot restore", "", edit));
        Assert.Equal(other, Assert.Single(Open().Read("a")));
    }

    [Fact]
    public void NotifiesOnlyAfterSuccessfulChanges()
    {
        var db = Open();
        var states = new List<int>();
        void OnChange() => states.Add(db.Read("a").Length);
        ProjectMemory.Changed += OnChange;
        try
        {
            var first = db.Save("a", MemoryKind.Constraint, "offline", "");
            Assert.Equal(first, db.Save("a", first.Kind, " offline ", ""));
            Assert.Equal(first, db.Save("a", first.Kind, first.Text, "", first));
            using (File.Open(FileName + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                Assert.Throws<IOException>(() => db.Remove(first));
            Assert.Equal(first, Assert.Single(db.Read("a")));
            db.Remove(first);
            Assert.Equal(new[] { 1, 0 }, states);
        }
        finally { ProjectMemory.Changed -= OnChange; }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    [InlineData("null")]
    public void FailedReadNeverReplacesCorruptRecords(string invalid)
    {
        File.WriteAllText(FileName, invalid);
        Assert.Throws<InvalidDataException>(() => Open().Read("a"));
        Assert.Throws<InvalidDataException>(() => Open().Save("a", MemoryKind.Constraint, "offline", ""));
        Assert.Equal(invalid, File.ReadAllText(FileName));
    }

    [Fact]
    public void RejectsInvalidFieldsAndAcceptsLimits()
    {
        var db = Open();
        const MemoryKind kind = MemoryKind.Preference;
        Assert.Throws<ArgumentException>(() => db.Save(" ", kind, "test", ""));
        Assert.Throws<ArgumentException>(() => db.Save("a", kind, " ", ""));
        Assert.Throws<ArgumentException>(() => db.Save("a", (MemoryKind)100, "test", ""));
        Assert.Throws<ArgumentException>(() => db.Save("a", kind, new string('x', 401), ""));
        Assert.Throws<ArgumentException>(() => db.Save("a", kind, "test", new string('x', 181)));
        Assert.Throws<ArgumentException>(() => db.Save("a", kind, "test", "", customer: new string('x', 81)));
        Assert.False(File.Exists(FileName));
        var saved = db.Save("a", kind, new string('x', 400), new string('x', 180), customer: new string('x', 80));
        Assert.Equal(saved, Assert.Single(Open().Read("a")));
    }

    [Fact]
    public void ConcurrentWindowsDoNotLoseNotes()
    {
        Parallel.For(0, 8, i => Open().Save("a", MemoryKind.Requirement, $"item {i}", ""));
        Assert.Equal(8, Open().Read("a").Select(n => n.Text).Distinct().Count());
    }
}
