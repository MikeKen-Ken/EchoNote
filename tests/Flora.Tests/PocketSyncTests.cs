using System.Net;
using System.Text.Json;
using Flora.Audio;
using Xunit;

namespace Flora.Tests;

public sealed class PocketSyncTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("return-test").FullName;
    private string Phone => Path.Combine(dir, "phone");
    private string Queue => Path.Combine(dir, "queue");
    private string Library => Path.Combine(dir, "sessions");
    private readonly string identity = LanReceiver.CreateIdentity();
    private readonly string secret = LanPeer.Secret();
    private LanReceiver Server(RecordingInbox queue, SessionStore store, int port = 0, string? other = null) =>
        new(IPAddress.Loopback, port, identity, other ?? secret, _ => Task.FromResult(false), _ => false, queue,
            Path.Combine(dir, "incoming"), store);
    private LanPeer Peer(LanReceiver receiver) => receiver.Invite() with { Token = secret };
    private PocketRecording Record(DateTime? date = null, float value = 0.3f)
    {
        Directory.CreateDirectory(Phone);
        var time = date ?? DateTime.UtcNow;
        var id = Guid.NewGuid();
        string path = Path.Combine(Phone, $"{time.Ticks}-{id:N}.wav");
        using var writer = new Pcm16WavWriter(path);
        writer.Write(Enumerable.Repeat(value, 16000).ToArray());
        return new(path, id, time);
    }

    [Fact]
    public async Task ArchivedMeetingStaysManualAndCanBeTranscribedSeparately()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var queue = new RecordingInbox(Queue);
        using var server = Server(queue, new SessionStore(Path.Combine(dir, "desktop")));
        var peer = Peer(server);
        var sync = new PocketSync(Phone);
        sync.SetAutomatic(peer, true);
        var store = new SessionStore(Library);
        var s = store.Begin(automaticNotes: false);
        s.Lines.Add(new() { Src = "phone text", T = 0 });
        var path = Path.Combine(store.Folder(s.Id), "audio.wav");
        using (var wav = new Pcm16WavWriter(path)) wav.Write(Enumerable.Repeat(.3f, 16000).ToArray());
        store.SetHasAudio(s.Id, true);
        Assert.Empty(PocketRecording.Meetings(store));
        store.End();
        var meeting = Assert.Single(PocketRecording.Meetings(store));
        Assert.False(sync.Eligible(meeting, peer));
        await sync.RunAsync(peer, timeout.Token);
        Assert.Empty(queue.Items);
        await sync.ManualAsync(meeting, peer, true, null, timeout.Token);
        var reloaded = new SessionStore(Library);
        var again = Assert.Single(PocketRecording.Meetings(reloaded));
        Assert.Equal(meeting.Id, again.Id);
        await sync.ManualAsync(again, peer, true, null, timeout.Token);
        Assert.Single(queue.Items);
        Assert.True(sync.Status(again, peer)!.Received);
        Assert.Equal("phone text", reloaded.Snapshot(s.Id)!.Lines.Single().Src);
        using var exported = new MemoryStream();
        await sync.ExportWavAsync(again.Id, exported, timeout.Token, reloaded);
        Assert.Equal(File.ReadAllBytes(path), exported.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.DeleteAsync(meeting));
        Assert.True(AudioArchive.DeleteAudioFiles(store.Folder(s.Id)));
        Assert.Empty(PocketRecording.Meetings(store));
        await Assert.ThrowsAsync<FileNotFoundException>(() => sync.ExportWavAsync(again.Id, exported, timeout.Token, reloaded));
    }

    [Fact]
    public async Task ExportWithoutPairingPreservesOriginalEvenIfListOrderChanges()
    {
        var clip = Record(DateTime.UtcNow.AddMinutes(-1));
        var original = File.ReadAllBytes(clip.Path);
        Record(value: 0.8f);
        var sync = new PocketSync(Phone);
        using var exported = new MemoryStream();

        await sync.ExportWavAsync(clip.Id, exported);

        Assert.Equal(original, exported.ToArray());
        Assert.Equal(original, File.ReadAllBytes(clip.Path));
        Assert.Equal(2, Directory.GetFiles(Phone).Length);
        Assert.Equal(0, sync.Changes);
    }

    [Fact]
    public async Task ExportFailureOrCancellationNeverDeletesOrSubstitutesARecording()
    {
        var clip = Record();
        var sync = new PocketSync(Phone);
        using var readOnly = new MemoryStream([], writable: false);
        await Assert.ThrowsAsync<NotSupportedException>(() => sync.ExportWavAsync(clip.Id, readOnly));
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sync.ExportWavAsync(clip.Id, output, new CancellationToken(true)));
        Assert.True(File.Exists(clip.Path));

        await sync.DeleteAsync(clip);
        Record();
        await Assert.ThrowsAsync<FileNotFoundException>(() => sync.ExportWavAsync(clip.Id, output));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task MergeCarriesAttachmentsAcrossDaysBeforeRemovingSourceDirectories()
    {
        var store = new SessionStore(Library);
        var start = DateTime.UtcNow.Date.AddDays(-3);
        string Make(DateTime at) => store.Import(new Session
        {
            StartedAt = at, EndedAt = at.AddMinutes(1),
            Lines = [new() { T = 1, Src = "test" }]
        });
        var first = Make(start);
        var second = Make(start.AddDays(2));
        foreach (var id in new[] { first, second })
            await PocketMedia.AddAsync(Path.Combine(store.Folder(id), "pocket-media"), 10, "txt",
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(id)));
        var merged = store.MergeSessions([second, first]);
        var entries = PocketMedia.List(Path.Combine(store.Folder(merged.Id), "pocket-media"));
        Assert.Equal(new[] { "00:00:10", "48:00:10" }, entries.Select(m => m.Time));
        Assert.Equal(second, File.ReadAllText(entries[1].Path));
    }

    [Fact]
    public async Task SilentMeetingKeepsMediaAfterEndAndReload()
    {
        var store = new SessionStore(Library);
        var meeting = store.Begin();
        var folder = Path.Combine(store.Folder(meeting.Id), "pocket-media");
        await PocketMedia.AddAsync(folder, 4, "txt", new MemoryStream("demo"u8.ToArray()));
        store.End();
        var reloaded = new SessionStore(Library);
        Assert.NotNull(reloaded.Get(meeting.Id));
        Assert.Single(PocketMedia.List(folder));
        var audioOnly = reloaded.Begin();
        reloaded.End(keepRecording: true);
        Assert.NotNull(new SessionStore(Library).Get(audioOnly.Id));
        var empty = reloaded.Begin();
        reloaded.End();
        Assert.Null(reloaded.Get(empty.Id));
    }

    [Fact]
    public async Task RemovedQueueItemCanBeResentWithOutstandingAttachments()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var queue = new RecordingInbox(Queue);
        using var receiver = Server(queue, new SessionStore(Library));
        var peer = Peer(receiver);
        var clip = Record();
        var phone = new PocketSync(Phone);
        await phone.ManualAsync(clip, peer, true, null, timeout.Token);
        queue.Remove(Assert.Single(queue.Items).Id);
        await PocketMedia.AddAsync(PocketMedia.Folder(clip.Path), 0, "txt", new MemoryStream("hello"u8.ToArray()));
        await phone.ManualAsync(clip, peer, false, null, timeout.Token);
        Assert.True(phone.Status(clip, peer)!.Missing);
        await phone.ManualAsync(clip, peer, true, null, timeout.Token);
        Assert.False(phone.Status(clip, peer)!.Missing);
        Assert.Single(phone.Status(clip, peer)!.Media!);
    }

    [Fact]
    public async Task MediaFollowsVerifiedAudioAcrossRestartAndLateDelivery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var store = new SessionStore(Library);
        var queue = new RecordingInbox(Queue, id => store.Get(id) != null, store.Folder);
        using var server = Server(queue, store);
        var pc = Peer(server);
        var phone = new PocketSync(Phone);
        phone.SetAutomatic(pc, true);
        var clip = Record();
        string folder = PocketMedia.Folder(clip.Path);
        var note = await PocketMedia.AddAsync(folder, 8, "txt", new MemoryStream("my note"u8.ToArray()), ct);
        var video = await PocketMedia.AddAsync(folder, 6, "mp4", new MemoryStream("0000ftypisom-test"u8.ToArray()), ct);
        await phone.RunAsync(pc, ct);
        var item = Assert.Single(queue.Items);
        Assert.Equal(2, phone.Status(clip, pc)!.Media!.Length);
        store.Import(new Session { StartedAt = clip.Recorded, EndedAt = clip.Recorded.AddSeconds(10),
            Lines = [new() { T = 0, Src = "hello" }] }, Guid.ParseExact(item.Id, "N"), null);
        queue.Change(item.Id, InboxState.Complete);
        string dest = Path.Combine(store.Folder(item.Id), "pocket-media");
        var entries = PocketMedia.List(dest);
        Assert.Equal(new[] { 6, 8 }, entries.Select(x => x.Second));
        Assert.Equal("00:00:06", entries[0].Time);
        Assert.Equal(File.ReadAllBytes(video.Path), File.ReadAllBytes(entries[0].Path));
        Assert.Equal("my note", File.ReadAllText(entries[1].Path));
        var image = await PocketMedia.AddAsync(folder, 9, "jpg", new MemoryStream([255,216,255,220,30]), ct);
        phone = new PocketSync(Phone);
        await phone.ManualAsync(clip, pc, false, null, ct);
        Assert.Equal(3, PocketMedia.List(dest).Length);
        await pc.SendMediaAsync(clip, item.Hash, image, ct);
        Assert.Equal(3, PocketMedia.List(dest).Length);
        await Assert.ThrowsAnyAsync<IOException>(() => pc.SendMediaAsync(clip, new string('0', 64), note, ct));
        await Assert.ThrowsAnyAsync<IOException>(() => pc.SendMediaAsync(clip with { Id = Guid.NewGuid() }, item.Hash, note, ct));
        Assert.DoesNotContain("my note", File.ReadAllText(Path.Combine(store.Folder(item.Id), "session.json")));
        await phone.DeleteAsync(clip);
        Assert.False(Directory.Exists(folder));
        Assert.True(Directory.Exists(dest));
        store.Delete(item.Id);
        Assert.False(Directory.Exists(dest));
    }

    [Fact]
    public async Task MediaRejectsTraversalBadTypesAndCancelledWrites()
    {
        var path = Path.Combine(dir, "media");
        Assert.Throws<InvalidDataException>(() => PocketMedia.Parse(path, "../escape.mp4"));
        foreach (var kind in new[] { "exe", "jpg", "mp4", "txt" })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                PocketMedia.AddAsync(path, 0, kind, new MemoryStream("   "u8.ToArray())));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PocketMedia.AddAsync(path, 10, "txt",
            new MemoryStream("test"u8.ToArray()), new CancellationToken(true)));
        Assert.Empty(Directory.EnumerateFiles(path));
    }

    [Fact]
    public void WeChatMediaUsesOnlyExplicitLocalLinksAndSameSpeakerWithinTwoMinutes()
    {
        var path = Path.Combine(dir, "chat_full_parsed.json");
        File.WriteAllText(path, """
        {"chat_name":"demo","messages":[
            {"time":"2026-01-01 10:00:00","sender":"A","transcript":"go"},
            {"time":"2026-01-01 10:02:00","sender":"A","media":{"available":true,"kind":"image","path":"private.jpg"}},
            {"time":"2026-01-01 10:02:01","sender":"A","media":{"available":true,"kind":"video","path":"late.mp4"}},
            {"time":"2026-01-01 10:01:00","sender":"B","media":{"available":true,"kind":"image","path":"other.jpg"}},
            {"time":"2026-01-01 10:01:00","sender":"A","media":{"available":true,"kind":"image","path":"../escape.jpg"}},
            {"time":"2026-01-01 10:01:00","sender":"A","media":{"available":true,"kind":"image","path":"bad.exe"}}
        ]}
        """);
        var rows = WeChatSnapshot.Read(path);
        Assert.Equal(4, rows.Count);
        var attachment = Assert.Single(WeChatMedia.Nearby(rows[0], rows)).Attachment!;
        Assert.ThrowsAny<IOException>(() => attachment.Resolve());
        File.WriteAllBytes(Path.Combine(dir, "private.jpg"), [255,216,255,220]);
        Assert.Equal(Path.Combine(dir, "private.jpg"), attachment.Resolve());
        Assert.DoesNotContain("private.jpg", JsonSerializer.Serialize(rows));
        Assert.Empty(WeChatMedia.Nearby(rows[0] with { ConversationId = "different" }, rows));
    }

    [Fact]
    public async Task TranscriptsAndLaterNotesReturnWithoutPrivateDataOrSessionWrites()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var queue = new RecordingInbox(Queue);
        var store = new SessionStore(Library);
        using var server = Server(queue, store);
        var pc = Peer(server);
        var phone = new PocketSync(Phone);
        var old = Record(DateTime.UtcNow.AddDays(-4), 0.1f);
        var interrupted = Record(value: 0.9f);
        File.WriteAllText(interrupted.Path + ".interrupted", "");
        Assert.False(phone.Enabled(pc));
        phone.SetAutomatic(pc, true);
        var clip = Record();
        await phone.RunAsync(pc, ct);
        Assert.Null(phone.Status(old, pc));
        Assert.Null(phone.Status(interrupted, pc));
        var item = Assert.Single(queue.Items);
        Assert.Equal(InboxState.Queued, phone.Status(clip, pc)?.State);
        queue.Change(item.Id, InboxState.Working);
        await phone.RunAsync(pc, ct);
        Assert.Equal(InboxState.Working, phone.Status(clip, pc)?.State);
        var session = new Session
        {
            StartedAt = clip.Recorded, EndedAt = clip.Recorded.AddSeconds(1), Title = "meeting",
            UserNotes = "LOCAL_SECRET", VoiceNames = new() { ["1"] = "LOCAL_NAME" },
            Snapshots = [new() { Caption = "LOCAL_IMAGE" }], VoiceVectors = new() { ["1"] = [0.44f] },
            Lines = [new() { T = 0.15, Src = new string('文', 4000), Dst = "LOCAL_TRANSLATION" }]
        };
        store.Import(session, Guid.ParseExact(item.Id,"N"), null);
        queue.Change(item.Id, InboxState.Complete);
        phone = new PocketSync(Phone);
        await phone.RunAsync(pc, ct);
        var receipt = phone.Status(clip, pc)!;
        var result = phone.Result(clip, pc)!;
        Assert.Equal(4000, result.Lines!.Single().Text.Length);
        Assert.Equal(item.Id, result.Meeting);
        Assert.DoesNotContain("LOCAL_", JsonSerializer.Serialize(result));
        Assert.Null((await pc.FetchAsync(clip.Id, receipt.Hash, receipt.Revision, ct)).Result);
        Assert.Null((await pc.FetchAsync(Guid.NewGuid(), receipt.Hash, null, ct)).Result!.Meeting);
        Assert.Null((await pc.FetchAsync(clip.Id, new string('0',64), null, ct)).Result!.Meeting);
        store.SetNotes(item.Id, new MeetingNotes { Todos = [new() { Text = "follow up", Owner = "A" }] });
        await phone.RunAsync(pc, ct, refreshCompleted:true);
        Assert.Contains("follow up", phone.Result(clip, pc)!.Notes);
        File.WriteAllText(clip.Path + ".result", "{");
        Assert.Null(phone.Result(clip, pc));
        await phone.ManualAsync(clip, pc, false, null, ct);
        Assert.Contains("follow up", phone.Result(clip, pc)!.Notes);
        Assert.NotEqual(receipt.Revision, phone.Status(clip, pc)!.Revision);
        Assert.Equal("LOCAL_SECRET", store.Snapshot(item.Id)!.UserNotes);
        Assert.DoesNotContain(secret, File.ReadAllText(Path.Combine(Queue, "queue.json")));
        Assert.DoesNotContain(secret, File.ReadAllText(clip.Path + ".echo"));
        await phone.DeleteAsync(clip);
        Assert.Null(phone.Result(clip, pc));
        Assert.Single(store.All);
    }

    [Fact]
    public async Task OfflinePauseRetryAndLostReceiptKeepOneJob()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var queue = new RecordingInbox(Queue);
        var store = new SessionStore(Library);
        using var pcOff = Server(queue, store);
        var pc = Peer(pcOff);
        pcOff.Dispose();
        await pcOff.Completion;
        var phone = new PocketSync(Phone);
        phone.SetAutomatic(pc, true);
        var clip = Record();
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => phone.RunAsync(pc, ct));
        Assert.False(phone.Status(clip, pc)!.Received);
        phone.SetAutomatic(pc, false);
        using var server = Server(queue, store, pc.Port);
        await phone.RunAsync(pc, ct);
        Assert.Empty(queue.Items);
        phone = new PocketSync(Phone);
        await pc.SendAsync(clip.Path, clip.Id, clip.Recorded, null, ct);
        phone.SetAutomatic(pc, true);
        await phone.RunAsync(pc, ct);
        Assert.Single(queue.Items);
        Assert.True(phone.Status(clip, pc)!.Received);
        var other = pc with { Token = LanPeer.Secret() };
        Assert.False(phone.Enabled(other));
        Assert.Null(phone.Status(clip, other));
        Assert.Null(queue.FindPhoneRecording(clip.Id, queue.Items.Single().Hash, other.Token));
        Assert.True(File.Exists(clip.Path));
    }

    [Fact]
    public async Task OldManualFailureDoesNotGrantPermissionAndPauseKeepsOfflineBacklog()
    {
        var queue = new RecordingInbox(Queue);
        using var offline = Server(queue, new SessionStore(Library));
        var pc = Peer(offline);
        offline.Dispose();
        await offline.Completion;
        var phone = new PocketSync(Phone);
        var old = Record(DateTime.UtcNow.AddDays(-3));
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() =>
            phone.ManualAsync(old, pc, true, null, default));
        phone.SetAutomatic(pc, true);
        var backlog = Record(DateTime.UtcNow);
        await Task.Delay(15);
        phone.SetAutomatic(pc, false);
        await Task.Delay(15);
        var paused = Record(DateTime.UtcNow);
        await Task.Delay(15);
        phone.SetAutomatic(pc, true);
        phone = new PocketSync(Phone);
        Assert.True(phone.Eligible(backlog, pc));
        Assert.False(phone.Eligible(paused, pc));
        Assert.False(phone.Eligible(old, pc));
    }

    [Fact]
    public async Task LegacyAndOtherPairingsNeverExposeOldNotes()
    {
        var queue = new RecordingInbox(Queue);
        var clip = Record();
        var legacy = await queue.AddAsync(clip.Path, default, clip.Id);
        queue.Change(legacy.Id, InboxState.Complete);
        Assert.Null(queue.FindPhoneRecording(clip.Id, legacy.Hash, secret));
        var first = await queue.AddAsync(clip.Path, default, clip.Id, ownerToken: secret);
        Assert.NotEqual(legacy.Id, first.Id);
        queue.Change(first.Id, InboxState.Complete);
        var secondPair = LanPeer.Secret();
        var second = await queue.AddAsync(clip.Path, default, clip.Id, ownerToken: secondPair);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Null(queue.FindPhoneRecording(clip.Id, legacy.Hash, secret));
        Assert.Equal(second.Id, queue.FindPhoneRecording(clip.Id, legacy.Hash, secondPair)?.Id);
        Assert.Equal(second.Id, (await queue.AddAsync(clip.Path, default, clip.Id, ownerToken: secondPair)).Id);
    }

    private sealed class UploadProgress : IProgress<double>
    {
        public bool Uploaded { get; private set; }
        public void Report(double value) => Uploaded = true;
    }

    [Fact]
    public async Task StaleSendButtonAfterBackgroundDeliveryOnlyRefreshesStatus()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var queue = new RecordingInbox(Queue);
        using var server = Server(queue, new SessionStore(Library));
        var pc = Peer(server);
        var phone = new PocketSync(Phone);
        phone.SetAutomatic(pc, true);
        var clip = Record();
        await phone.RunAsync(pc, timeout.Token);
        queue.Change(Assert.Single(queue.Items).Id, InboxState.Working);
        var progress = new UploadProgress();
        await phone.ManualAsync(clip, pc, true, progress, timeout.Token);
        Assert.False(progress.Uploaded);
        Assert.Equal(InboxState.Working, phone.Status(clip, pc)?.State);
    }

    public void Dispose() => Directory.Delete(dir, true);
}
