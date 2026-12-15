using Flora.Audio;

namespace Flora.Speech;

/// 导入音视频 on the Mac: the file decoded once (MacMediaDecoder), its length known from the WAV, then
/// recognized by the Core's MediaImport as fast as it decodes (the Windows WindowsMediaImport).
public static class MacMediaImport
{
    public static async Task<Session> Recognize(string path, ISpeechRecognizer recognizer, ModelStore models,
        bool distinguishVoices, IProgress<double>? progress, CancellationToken token, string? saveAudioWavPath = null)
    {
        token.ThrowIfCancellationRequested();
        var wav = await Task.Run(() => MacMediaDecoder.ToWav16k(path), token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            using var source = new MacFileSource(wav, realTime: false);
            return await MediaImport.Recognize(Path.GetFileNameWithoutExtension(path), MacMediaDecoder.Seconds(wav), source,
                recognizer, models, distinguishVoices, progress, token, saveAudioWavPath).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(wav); } catch { }
        }
    }
}
