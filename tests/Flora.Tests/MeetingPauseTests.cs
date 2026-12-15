using Flora.Audio;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

public sealed class MeetingPauseTests
{
    private sealed class PushAudioSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Push(float[] chunk) => Samples?.Invoke(chunk);
        public void Fail(string msg) => Failed?.Invoke(msg);
    }

    [Fact]
    public void MeetingController_PauseFreezesElapsedAndResumesCleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"flora-pause-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var prevRoaming = Paths.Roaming;
        Paths.Roaming = tempRoot;
        try
        {
            var settings = new AppSettings();
            var store = new SessionStore();
            var ai = new AiClient();
            var translator = new TranslationService(ai);
            var notes = new NotesEngine(ai, store);
            var models = new ModelStore();
            using var listen = new ListenEngine(null!, models);
            var controller = new MeetingController(settings, store, translator, notes, listen, () => ["zh-CN"]);

            var stateChanges = 0;
            controller.StateChanged += () => stateChanges++;

            var src = new PushAudioSource();
            controller.Start(src);
            Assert.True(controller.IsListening);
            Assert.False(controller.IsPaused);

            Thread.Sleep(120);
            controller.SetPaused(true);
            Assert.True(controller.IsPaused);
            Assert.True(listen.IsPaused);
            var pausedElapsed = controller.ElapsedSeconds;
            Assert.True(pausedElapsed > 0.05);

            // ElapsedSeconds must remain frozen while paused, and pushed samples must not advance FedSeconds.
            var fedBefore = listen.FedSeconds;
            src.Push(new float[1600]);
            Thread.Sleep(220);
            Assert.Equal(pausedElapsed, controller.ElapsedSeconds, precision: 3);
            Assert.Equal(fedBefore, listen.FedSeconds, precision: 3);

            // Resume should continue from pausedElapsed without counting the 220 ms pause interval.
            controller.SetPaused(false);
            Assert.False(controller.IsPaused);
            Assert.False(listen.IsPaused);
            Thread.Sleep(80);
            var resumedElapsed = controller.ElapsedSeconds;
            Assert.True(resumedElapsed >= pausedElapsed + 0.04);
            Assert.True(resumedElapsed < pausedElapsed + 0.25);

            // Stopping while paused must reset pause state cleanly without hanging.
            controller.SetPaused(true);
            Assert.True(controller.IsPaused);
            controller.Stop();
            Assert.False(controller.IsListening);
            Assert.False(controller.IsPaused);
            Assert.False(listen.IsPaused);
            Assert.True(stateChanges >= 4);
        }
        finally
        {
            Paths.Roaming = prevRoaming;
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
