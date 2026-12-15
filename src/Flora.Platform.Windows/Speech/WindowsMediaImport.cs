using Flora.Audio;
using Flora.Localization;
using NAudio.Wave;

namespace Flora.Speech;

/// Windows media import backed by Media Foundation file probing and decoding.
public static class WindowsMediaImport
{
    public static async Task<Session> Recognize(string path, ISpeechRecognizer recognizer, ModelStore models,
        bool distinguishVoices, IProgress<double>? progress, CancellationToken token, string? saveAudioWavPath = null)
    {
        token.ThrowIfCancellationRequested();
        double duration;
        using (var reader = new MediaFoundationReader(path)) duration = reader.TotalTime.TotalSeconds;
        if (duration <= 0) throw new InvalidOperationException(L.T("文件没有可识别的音轨"));
        using var source = new FileSource(path, realTime: false);
        return await MediaImport.Recognize(Path.GetFileNameWithoutExtension(path), duration, source, recognizer, models, distinguishVoices, progress, token, saveAudioWavPath).ConfigureAwait(false);
    }
}
