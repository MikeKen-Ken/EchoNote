using Flora.Speech;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class ImportedVoiceTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("echo-speaker-").FullName;
    private readonly string originalLocal = Paths.Local;
    private string LibraryPath => Path.Combine(dir, "library.json");
    private string Meetings => Path.Combine(dir, "meetings");
    private readonly VoiceLibrary library;

    public ImportedVoiceTests()
    {
        Paths.Local = dir;
        library = new VoiceLibrary(LibraryPath);
        library.Enroll("Alice", [1, 0, 0]);
        library.Enroll("Bob", [0, 1, 0]);
    }

    public void Dispose()
    {
        Paths.Local = originalLocal;
        Directory.Delete(dir, true);
    }

    private static Session Meeting()
    {
        var session = new Session { StartedAt = DateTime.UtcNow.AddMinutes(-1), EndedAt = DateTime.UtcNow };
        foreach (var id in new[] { 0, 4, 0, 4, 7 })
            session.Lines.Add(new TranscriptLine { Id = Guid.NewGuid().ToString("N"), Src = "完整的一句话", Voice = id });
        VoiceSuggestions.Capture(session, id => id switch
        {
            0 => [4, 0, 0],
            4 => [0, 1, 0],
            _ => throw new InvalidOperationException("Only established speakers should be stored")
        });
        return session;
    }

    [Fact]
    public void TwoSpeakersRemainNumbersUntilConfirmedAndCanBeCorrectedOrReset()
    {
        var store = new SessionStore(Meetings);
        var id = store.Import(Meeting());
        var session = store.Snapshot(id)!;
        var choices = VoiceSuggestions.For(session, library);
        Assert.Equal(2, session.VoiceVectors!.Count);
        Assert.Equal(1f, session.VoiceVectors["0"][0]);
        Assert.Equal("Alice", choices[0]);
        Assert.Equal("Bob", choices[4]);
        Assert.Empty(SpeakerLabels.Names(session));
        Assert.DoesNotContain("Alice", TranscriptExport.Markdown(session));
        store.Mutate(id, s => Assert.True(VoiceSuggestions.Confirm(s, library, 0, "Alice")));
        store.Flush();
        var reopened = new SessionStore(Meetings);
        Assert.Equal("Alice", SpeakerLabels.Names(reopened.Snapshot(id)!)[1]);
        reopened.SetVoiceName(id, 0, "Carol");
        Assert.False(VoiceSuggestions.Confirm(reopened.Snapshot(id)!, library, 0, "Alice"));
        reopened.SetVoiceName(id, 0, "");
        reopened.Flush();
        var undone = new SessionStore(Meetings).Snapshot(id)!;
        Assert.Empty(SpeakerLabels.Names(undone));
        Assert.False(VoiceSuggestions.For(undone, library).ContainsKey(0));
        Assert.Equal("Bob", VoiceSuggestions.For(undone, library)[4]);
        Assert.Equal(2, library.Count);
    }

    [Fact]
    public void WeakAndAmbiguousMatchesAndDuplicateVoicesNeverPickNames()
    {
        var session = Meeting();
        var v = session.VoiceVectors!;
        v["0"] = [0.71f, 0.70f, 0];
        v["4"] = [0, 0.65f, 0.76f];
        Assert.Empty(VoiceSuggestions.For(session, library));
        v["0"] = [1, 0, 0];
        v["4"] = [1, 0, 0];
        Assert.Empty(VoiceSuggestions.For(session, library));
        session.VoiceNames = new() { ["4"] = "alice" };
        Assert.Empty(VoiceSuggestions.For(session, library));
        session.VoiceNames.Clear();
        v["4"] = [float.NaN, 0, 1];
        Assert.False(VoiceSuggestions.For(session, library).ContainsKey(4));
        session.VoiceVectors = null;
        Assert.Empty(VoiceSuggestions.For(session, library));
    }

    [Fact]
    public void RenameOrRemoveInvalidatesPendingSuggestionWithoutChangingPastNames()
    {
        var session = Meeting();
        var alice = library.Profiles.Single(p => p.Name == "Alice");
        Assert.False(library.Rename(alice.Id, "Bob"));
        Assert.True(library.Rename(alice.Id, "Carol"));
        Assert.False(VoiceSuggestions.Confirm(session, library, 0, "Alice"));
        Assert.True(VoiceSuggestions.Confirm(session, library, 0, "Carol"));
        Assert.True(library.Remove(alice.Id));
        var reopened = new VoiceLibrary(LibraryPath);
        Assert.False(VoiceSuggestions.Confirm(Meeting(), reopened, 0, "Carol"));
        Assert.Equal("Carol", SpeakerLabels.Names(session)[1]);
    }

    [Fact]
    public void FailedVoiceLibraryWriteCannotPublishChanges()
    {
        var changes = 0;
        library.Changed += () => changes++;
        Directory.CreateDirectory(LibraryPath + ".tmp");
        var alice = library.Profiles.Single(p => p.Name == "Alice");
        Assert.False(library.Rename(alice.Id, "Carol"));
        Assert.False(library.Remove(alice.Id));
        Assert.Null(library.Enroll("Alice", [0, 0, 1]));
        Assert.Null(library.Enroll("Carol", [0, 0, 1]));
        Assert.Equal(0, changes);
        Assert.Equal(2, library.Count);
        Assert.Equal(1, library.Profiles.Single(p => p.Name == "Alice").Samples);
        Assert.Equal(2, new VoiceLibrary(LibraryPath).Count);
    }

    [Fact]
    public void VoiceEditsStayPendingOnWriteFailureAndCanRetry()
    {
        var store = new SessionStore(Meetings);
        var id = store.Import(Meeting());
        var blocked = Path.Combine(store.SessionFolder(id), "session.json.tmp");
        Directory.CreateDirectory(blocked);
        store.Mutate(id, s => s.UserNotes = "keep pending unrelated changes");
        var changed = 0;
        store.Changed += () => changed++;
        Assert.False(store.TryClearVoiceVectors(id));
        Assert.False(store.TryConfirmVoice(id, library, 0, "Alice"));
        Assert.Equal(2, store.Snapshot(id)!.VoiceVectors!.Count);
        Assert.Empty(SpeakerLabels.Names(store.Snapshot(id)!));
        Assert.Equal(0, changed);
        Directory.Delete(blocked);
        store.Flush();
        Assert.Equal("keep pending unrelated changes", new SessionStore(Meetings).Snapshot(id)!.UserNotes);

        Assert.True(store.TryConfirmVoice(id, library, 0, "Alice"));
        Assert.Equal("Alice", SpeakerLabels.Names(new SessionStore(Meetings).Snapshot(id)!)[1]);
        Directory.CreateDirectory(blocked);
        Assert.False(store.TryResetVoiceName(id, 0, "Alice"));
        Assert.Equal("Alice", SpeakerLabels.Names(store.Snapshot(id)!)[1]);
        Assert.Equal(1, changed);
        Directory.Delete(blocked);
        Assert.False(store.TryResetVoiceName(id, 0, "Bob"));
        Assert.True(store.TryResetVoiceName(id, 0, "Alice"));
        Assert.True(store.TryClearVoiceVectors(id));
        var reopened = new SessionStore(Meetings).Snapshot(id)!;
        Assert.Empty(reopened.VoiceVectors!);
        Assert.Empty(SpeakerLabels.Names(reopened));
        Assert.Equal(3, changed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyVoiceVectorsWinInEitherConflictDirectionButMissingDoesNot(bool preferLocal)
    {
        var left = Meeting();
        var right = Meeting();
        left.VoiceVectors = new();
        var cleared = Flora.Sync.SyncEngine.MergeSessions(left, right, preferLocal);
        Assert.NotNull(cleared.VoiceVectors);
        Assert.Empty(cleared.VoiceVectors!);
        Assert.Empty(Flora.Sync.SyncEngine.MergeSessions(right, left, preferLocal).VoiceVectors!);
        left.VoiceVectors = null;
        Assert.Equal(2, Flora.Sync.SyncEngine.MergeSessions(left, right, preferLocal).VoiceVectors!.Count);
    }

    [Fact]
    public void SyncedPullCannotRestoreClearedVectorsOrReplaceUnrelatedMetadata()
    {
        var store = new SessionStore(Meetings);
        var tombstone = Meeting();
        tombstone.VoiceVectors = new();
        var id = store.Import(tombstone);
        var incoming = Meeting();
        incoming.Id = id;
        incoming.Title = "Remote rename";
        Assert.True(store.UpsertSynced(incoming));
        Assert.Equal("Remote rename", store.Snapshot(id)!.Title);
        Assert.Empty(new SessionStore(Meetings).Snapshot(id)!.VoiceVectors!);
        Assert.Equal(2, incoming.VoiceVectors!.Count);
        store.SetVoiceVector(id, 0, [1, 0, 0]);
        store.Flush();
        Assert.Empty(store.Snapshot(id)!.VoiceVectors!);
    }

#if WINDOWS
    [Fact]
    public async Task CorruptModelWithStaleMarkerDoesNotRunAndCancellationPropagates()
    {
        var models = new ModelStore(dir);
        using (var file = File.Create(models.Speaker))
            file.SetLength(ModelStore.Files.Single(f => f.RelativePath == Path.GetFileName(models.Speaker)).Size);
        File.WriteAllText(models.Speaker + ".ok", "stale");
        Assert.False(await QwenImport.PrepareVoices(models, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QwenImport.PrepareVoices(models, new(true)));
        Assert.False(File.Exists(models.SenseVoiceModel));
    }
#endif
}
