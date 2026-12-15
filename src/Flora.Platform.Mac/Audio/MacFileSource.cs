using System.Buffers.Binary;
using System.Diagnostics;
using Flora.Localization;

namespace Flora.Audio;

/// Any audio file macOS reads, as 16 kHz mono in 100 ms chunks: the Mac version of the Windows
/// FileSource. Decoded to a temporary WAV first (MacMediaDecoder). `realTime`: paced like
/// live audio (the developer --feed switch), else as fast as it decodes.
public sealed class MacFileSource(string path, bool realTime = true) : IFiniteAudioSource
{
    private const int ChunkSamples = 1600;
    private CancellationTokenSource? cts;

    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action? Finished;
    public bool CanWait => !realTime;

    public void Start()
    {
        cts = new CancellationTokenSource();
        var token = cts.Token;
        Task.Run(() =>
        {
            string? wav = null;
            try
            {
                wav = ToWav16k(path);
                var bytes = File.ReadAllBytes(wav);
                var (offset, length) = DataChunk(bytes);
                var clock = Stopwatch.StartNew();
                long sent = 0;
                for (var at = offset; at < offset + length && !token.IsCancellationRequested; at += ChunkSamples * 2)
                {
                    var n = Math.Min(ChunkSamples, (offset + length - at) / 2);
                    var chunk = new float[n];
                    for (var i = 0; i < n; i++) chunk[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(at + i * 2, 2)) / 32768f;
                    Samples?.Invoke(chunk);
                    sent += n;
                    if (realTime)
                    {
                        var ahead = sent * 1000 / 16000 - clock.ElapsedMilliseconds;
                        if (ahead > 0) token.WaitHandle.WaitOne((int)ahead);
                    }
                }
                // A little silence so voice detection closes the last sentence.
                for (var i = 0; i < 20 && !token.IsCancellationRequested; i++) Samples?.Invoke(new float[ChunkSamples]);
                if (!token.IsCancellationRequested) Finished?.Invoke();
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Log.Debug($"file source: {e.GetType().Name}");
                Failed?.Invoke(L.T("无法读取这个音频文件：") + e.Message);
            }
            finally
            {
                if (wav != null) try { File.Delete(wav); } catch { }
            }
        }, token);
    }

    public void Stop() => cts?.Cancel();

    public void Dispose() => Stop();

    private static string ToWav16k(string path) => MacMediaDecoder.ToWav16k(path);

    /// afconvert writes a plain RIFF: the data chunk's offset and length.
    private static (int Offset, int Length) DataChunk(byte[] bytes)
    {
        var i = 12;
        while (i + 8 <= bytes.Length)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i + 4, 4));
            if (System.Text.Encoding.ASCII.GetString(bytes, i, 4) == "data") return (i + 8, Math.Min(size, bytes.Length - i - 8) & ~1);
            i += 8 + size + (size & 1);
        }
        throw new InvalidDataException("no audio data");
    }
}
