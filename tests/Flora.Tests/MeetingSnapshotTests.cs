using Xunit;

namespace Flora.Tests;

public sealed class MeetingSnapshotTests
{
    [Fact]
    public async Task TimedNotesInlinePhotosAndBundledVideoSurviveReload()
    {
        var folder = Directory.CreateTempSubdirectory("flora-capture-");
        try
        {
            var store = new SessionStore(folder.FullName);
            var s = store.Begin(false);
            store.SetUserNotes(s.Id, "legacy");
            store.AppendTimedNote(s.Id, 65.5, "first");
            store.AppendTimedNote(s.Id, 3601, "second");
            store.AppendTimedNote(s.Id, 70, " ");
            store.End();
            store = new SessionStore(folder.FullName);
            var notes = store.Snapshot(s.Id)!.UserNotes!;
            Assert.Equal("legacy\n[01:05] first\n[1:00:01] second", notes);
            Assert.Equal([65d, 3601d], TimedNote.Positions(notes).Select(m => m.Seconds));
            Assert.Contains("[01:10] first", TimedNote.Shift(notes, 5));
            var image = new byte[100001];
            new Random(17).NextBytes(image);
            var photo = store.AddSnapshot(s.Id, 65, image, ".jpg", "whiteboard")!;
            var where = store.Folder(s.Id);
            using var md = new MemoryStream();
            TranscriptExport.WriteMarkdown(md, store.Snapshot(s.Id)!, where, SpeakerDisplayMode.Name, [], false);
            var text = System.Text.Encoding.UTF8.GetString(md.ToArray());
            Assert.Contains($"![01:05][photo-{photo.FileName}]", text);
            Assert.Contains($"[photo-{photo.FileName}]: data:image/jpeg;base64,{Convert.ToBase64String(image)}", text);
            Assert.DoesNotContain("snapshots/", text);
            Assert.Contains("whiteboard", text);
            Assert.Contains("[01:05] first", text);
            var mp4 = "0000ftypmp42-test"u8.ToArray();
            await store.AddVideoAsync(s.Id, 124.5, new MemoryStream(mp4));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AddVideoAsync(s.Id, 0, new MemoryStream("bad-video----"u8.ToArray())));
            var videos = new SessionStore(folder.FullName).Videos(s.Id);
            var video = Assert.Single(videos);
            Assert.Equal(124, video.Second);
            using var output = new MemoryStream();
            TranscriptExport.WriteMarkdown(output, store.Snapshot(s.Id)!, where, SpeakerDisplayMode.Name, videos, true);
            output.Position = 0;
            using var archive = new System.IO.Compression.ZipArchive(output);
            byte[] Bytes(string name)
            {
                using var stream = archive.GetEntry(name)!.Open();
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                return bytes.ToArray();
            }
            var doc = System.Text.Encoding.UTF8.GetString(Bytes("meeting.md"));
            Assert.Contains($"![01:05](snapshots/{photo.FileName})", doc);
            Assert.Contains("**02:04**", doc);
            Assert.Contains($"(pocket-media/{video.Name})", doc);
            Assert.Equal(mp4, Bytes($"pocket-media/{video.Name}"));
            Assert.Equal(image, Bytes($"snapshots/{photo.FileName}"));
            Assert.Throws<InvalidOperationException>(() =>
                TranscriptExport.WriteMarkdown(md, s, where, SpeakerDisplayMode.Name, videos, false));
            File.Delete(Path.Combine(where, "snapshots", photo.FileName));
            using var missing = new MemoryStream();
            TranscriptExport.WriteMarkdown(missing, store.Snapshot(s.Id)!, where, SpeakerDisplayMode.Name, [], false);
            Assert.Contains("本机缺少原图", System.Text.Encoding.UTF8.GetString(missing.ToArray()));
            store.RemoveSnapshot(s.Id, photo.Id);
            store.Delete(s.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddVideoAsync(s.Id, 1, new MemoryStream(mp4)));
            Assert.False(Directory.Exists(where));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("../private.jpg")]
    [InlineData("..\\private.jpg")]
    [InlineData("file.json")]
    public void PortableMarkdownRejectsUntrustedPaths(string path)
    {
        var s = new Session { Snapshots = [new() { FileName = path }] };
        Assert.Throws<InvalidDataException>(() =>
            TranscriptExport.WriteMarkdown(Stream.Null, s, Path.GetTempPath(), SpeakerDisplayMode.Name, [], true));
    }

    [Fact]
    public void AddSnapshot_PersistsImageAndCaption_ExportsToMarkdown_AndRemovesCleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flora-snap-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x =>
            {
                x.Title = "架构评审会";
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 12, Speaker = "them", Src = "大家看这张架构图" });
            });

            var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            var snap = store.AddSnapshot(s.Id, 15.5, fakePng, ".png", "网关 -> 支付引擎 -> 清算库三层架构");
            Assert.NotNull(snap);
            var imgPath = Path.Combine(store.SessionFolder(s.Id), "snapshots", snap!.FileName);
            Assert.True(File.Exists(imgPath));

            store.End();

            // Reload from disk and verify snapshot + Markdown export.
            var reloaded = new SessionStore(dir);
            var loaded = reloaded.Snapshot(s.Id);
            Assert.NotNull(loaded?.Snapshots);
            Assert.Single(loaded!.Snapshots!);
            Assert.Equal("网关 -> 支付引擎 -> 清算库三层架构", loaded.Snapshots![0].Caption);

            var md = TranscriptExport.Markdown(loaded);
            Assert.Contains("## 会议截图", md);
            Assert.Contains($"snapshots/{snap.FileName}", md);
            Assert.Contains("网关 -> 支付引擎 -> 清算库三层架构", md);

            // Remove snapshot cleans up both metadata and PNG file.
            reloaded.RemoveSnapshot(s.Id, snap.Id);
            Assert.False(File.Exists(imgPath));
            Assert.Null(reloaded.Snapshot(s.Id)?.Snapshots);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
