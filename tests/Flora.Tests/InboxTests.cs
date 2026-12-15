using Xunit;

namespace Flora.Tests;

public sealed class InboxTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("inbox-tests").FullName;
    private RecordingInbox Open() => new(Path.Combine(root, "queue"));
    private string Sample(string name, string value = "a")
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, value);
        return path;
    }

    [Fact]
    public async Task ExistingAndPartialFilesAreSkippedThenRestartCatchesUp()
    {
        Sample("old.wav");
        Sample("hidden.part");
        var queue = Open();
        queue.Watch(root);
        var path = Sample("one.wav");
        await queue.ScanAsync(default);
        File.AppendAllText(path, "still copying");
        await queue.ScanAsync(default);
        Assert.Empty(queue.Items);
        queue.Pause(true);
        queue = Open();
        await queue.ScanAsync(default);
        Assert.Empty(queue.Items);
        queue.Pause(false);
        await queue.ScanAsync(default);
        await queue.ScanAsync(default);
        var item = Assert.Single(queue.Items);
        Assert.Equal("one", item.Title);
        Assert.Equal(File.ReadAllText(path), File.ReadAllText(queue.Input(item)));
        queue.Change(item.Id, InboxState.Working);
        queue = Open();
        Assert.Equal(InboxState.Queued, Assert.Single(queue.Items).State);
        queue.Change(item.Id, InboxState.Cancelled);
        Assert.Equal(InboxState.Cancelled, Open().Items.Single().State);
        queue.Change(item.Id, InboxState.Queued);
        queue.Remove(item.Id);
        Assert.True(File.Exists(path));
        Assert.Empty(Open().Items);
    }

    [Fact]
    public async Task DedupeAcrossChannelsAndRejectConflicts()
    {
        var queue = Open();
        var id = Guid.NewGuid();
        var a = Sample("a.wav");
        var b = Sample("b.wav");
        var jobs = await Task.WhenAll(queue.AddAsync(a), queue.AddAsync(b, default, id, DateTime.UtcNow));
        Assert.Equal(jobs[0].Id, jobs[1].Id);
        Assert.Single(Open().Items);
        File.AppendAllText(b, "different");
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.AddAsync(b, default, id));
        await queue.AddAsync(b);
        Assert.Equal(2, queue.Items.Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "queue"), "*.part"));
    }

    [Fact]
    public async Task FailedJournalDoesNotAcknowledgeOrDropInput()
    {
        var queue = Open();
        Directory.CreateDirectory(Path.Combine(root, "queue", "queue.json.tmp"));
        var file = Sample("a.wav");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AddAsync(file));
        Assert.True(File.Exists(file));
        Assert.Empty(queue.Items);
        Assert.Empty(Open().Items);
    }

    [Fact]
    public void ReceiptSurvivesRestartAndDoesNotOverwriteMeeting()
    {
        var id = Guid.NewGuid();
        var store = new SessionStore(root);
        var session = new Session { Title = "first", StartedAt = DateTime.UtcNow, EndedAt = DateTime.UtcNow, Lines = [new() { Src = "one" }] };
        Assert.Throws<IOException>(() => store.Import(session, id, _ => throw new IOException()));
        Assert.Empty(new SessionStore(root).All);
        store.Import(session, id, null);
        session.Title = "second";
        store = new SessionStore(root);
        store.Import(session, id, null);
        Assert.Equal("first", Assert.Single(store.All).Title);
    }

    [Fact]
    public async Task ScanPicksUpAllStableFilesInOnePass()
    {
        var queue = Open();
        queue.Watch(root);
        for (int i = 1; i <= 5; i++) Sample(i + ".wav", i.ToString());
        await queue.ScanAsync(default);
        Assert.Empty(queue.Items);
        await queue.ScanAsync(default);
        Assert.Equal(5, Open().Items.Length);
    }

    [Fact]
    public async Task RedeliveryAfterDeletingMeetingCreatesFreshJob()
    {
        bool exists = true;
        var queue = new RecordingInbox(Path.Combine(root, "queue"), _ => exists);
        var path = Sample("redeliver.wav");
        var phone = Guid.NewGuid();
        var first = await queue.AddAsync(path, default, phone);
        queue.Change(first.Id, InboxState.Complete);
        queue.Remove(first.Id);
        Assert.Equal(first.Id, (await queue.AddAsync(path, default, phone)).Id);
        exists = false;
        var next = await queue.AddAsync(path, default, phone);
        Assert.NotEqual(first.Id, next.Id);
        Assert.True(File.Exists(queue.Input(next)));
        Assert.Equal(InboxState.Queued, Assert.Single(Open().Items).State);
    }

    public void Dispose() => Directory.Delete(root, true);
}
