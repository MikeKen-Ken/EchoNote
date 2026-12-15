using Xunit;

namespace Flora.Tests;

public sealed class MeetingSnapshotTests
{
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
