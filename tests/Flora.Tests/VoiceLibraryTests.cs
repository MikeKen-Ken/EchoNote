using Xunit;

namespace Flora.Tests;

public sealed class VoiceLibraryTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"flora-voice-{Guid.NewGuid():N}.json");

    [Fact]
    public void Enroll_And_Match_ReturnsEnrolledSpeaker_AndPersistsAcrossReload()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var aliceVec = new float[] { 1f, 0f, 0f, 0f };
            var bobVec = new float[] { 0f, 1f, 0f, 0f };

            Assert.NotNull(lib.Enroll("Alice", aliceVec));
            Assert.NotNull(lib.Enroll("Bob", bobVec));
            Assert.Equal(2, lib.Count);
            Assert.True(lib.HasName("alice"));

            // Reload from disk and verify match accuracy and ambiguity rejection.
            var reloaded = new VoiceLibrary(path);
            Assert.Equal(2, reloaded.Count);

            var nearAlice = new float[] { 0.96f, 0.1f, 0.05f, 0f };
            var hit = reloaded.Match(nearAlice);
            Assert.NotNull(hit);
            Assert.Equal("Alice", hit!.Name);

            // Ambiguous midpoint between Alice and Bob must not falsely match.
            var ambiguous = new float[] { 0.71f, 0.70f, 0f, 0f };
            Assert.Null(reloaded.Match(ambiguous));

            // Orthogonal unknown voice must not match.
            var stranger = new float[] { 0f, 0f, 1f, 0f };
            Assert.Null(reloaded.Match(stranger));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Enroll_SameName_MergesRunningAverage_AndIncrementsSamples()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var p1 = lib.Enroll("张三", [1f, 0f, 0f]);
            var p2 = lib.Enroll("张三", [0.8f, 0.6f, 0f]);

            Assert.NotNull(p1);
            Assert.NotNull(p2);
            Assert.Equal(1, lib.Count);
            Assert.Equal(2, p2!.Samples);

            // Merged centroid should be normalized (unit length ~1.0).
            var normSq = p2.Embedding.Sum(x => (double)x * x);
            Assert.InRange(normSq, 0.999, 1.001);

            Assert.True(lib.Remove(p2.Id));
            Assert.Equal(0, lib.Count);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void SessionStore_PersistsVoiceVectors()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flora-store-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "1", T = 1, Speaker = "them", Src = "Hello", Voice = 0 }));
            store.SetVoiceVector(s.Id, 0, [3f, 4f, 0f]);
            store.End();

            var reloaded = new SessionStore(dir);
            var loaded = reloaded.Snapshot(s.Id);
            Assert.NotNull(loaded?.VoiceVectors);
            Assert.True(loaded!.VoiceVectors!.TryGetValue("0", out var vec));
            Assert.Equal(3, vec!.Length);
            Assert.InRange(vec[0], 0.59f, 0.61f);
            Assert.InRange(vec[1], 0.79f, 0.81f);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SyncMergeVoices_MergesTwoDevices_AndRespectsTombstones()
    {
        var path = TempPath();
        try
        {
            var t1 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var t2 = t1.AddMinutes(5);
            var local = new Flora.Sync.SyncVoicesPayload
            {
                Profiles =
                [
                    new VoiceProfile { Id = "v1", Name = "Alice", Embedding = [1f, 0f], Samples = 1, UpdatedAt = t1 },
                    new VoiceProfile { Id = "v2", Name = "Bob", Embedding = [0f, 1f], Samples = 2, UpdatedAt = t2 },
                ],
                DeletedIds = new Dictionary<string, DateTime>(StringComparer.Ordinal) { ["v3"] = t2 },
            };
            var remote = new Flora.Sync.SyncVoicesPayload
            {
                Profiles =
                [
                    new VoiceProfile { Id = "v1", Name = "Alice", Embedding = [0.9f, 0.1f], Samples = 3, UpdatedAt = t2 },
                    new VoiceProfile { Id = "v3", Name = "DeletedUser", Embedding = [1f, 0f], Samples = 1, UpdatedAt = t1 },
                    new VoiceProfile { Id = "v4", Name = "Carol", Embedding = [0.5f, 0.5f], Samples = 1, UpdatedAt = t2 },
                ],
            };

            var merged = Flora.Sync.SyncEngine.MergeVoices(local, remote, true, true);
            Assert.Equal(3, merged.Profiles.Count);
            Assert.DoesNotContain(merged.Profiles, p => p.Id == "v3");
            Assert.Equal(3, merged.Profiles.Single(p => p.Id == "v1").Samples);
            Assert.Contains(merged.Profiles, p => p.Name == "Bob");
            Assert.Contains(merged.Profiles, p => p.Name == "Carol");

            var lib = new VoiceLibrary(path);
            lib.ApplySynced(merged.Profiles);
            Assert.Equal(3, lib.Count);
            Assert.Equal(3, lib.ExportSnapshot().Count);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
