using System.Buffers.Binary;

namespace Flora.Audio;

/// Reads a 16 kHz mono 16-bit PCM WAV file into `ListenEngine` in steady 100 ms chunks,
/// followed by 2 seconds of trailing silence so VAD flushes the final utterance cleanly.
public sealed class Pcm16WavSource : IFiniteAudioSource
{
    private const int HeaderBytes = 44;
    private const int ChunkSamples = 1600; // 100 ms at 16 kHz

    private readonly string path;
    private CancellationTokenSource? cts;

    public Pcm16WavSource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.path = path;
    }

    public bool CanWait => true;
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action? Finished;

    public void Start()
    {
        cts = new CancellationTokenSource();
        var token = cts.Token;
        Task.Run(() =>
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var dataOffset = FindDataChunkOffset(stream);
                stream.Seek(dataOffset, SeekOrigin.Begin);

                var bytes = new byte[ChunkSamples * 2];
                while (!token.IsCancellationRequested)
                {
                    var read = ReadFullFrames(stream, bytes);
                    if (read <= 0) break;
                    var count = read / 2;
                    var chunk = new float[count];
                    for (var i = 0; i < count; i++)
                        chunk[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2, 2)) / 32768f;
                    Samples?.Invoke(chunk);
                }

                // Append 2 seconds of trailing silence so Silero VAD closes the last sentence.
                for (var i = 0; i < 20 && !token.IsCancellationRequested; i++)
                    Samples?.Invoke(new float[ChunkSamples]);

                if (!token.IsCancellationRequested)
                    Finished?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Failed?.Invoke(ex.Message);
            }
        }, token);
    }

    public void Stop() => cts?.Cancel();
    public void Dispose() => Stop();

    /// Locates the start of PCM data after the standard RIFF/WAVE `data` chunk header.
    private static long FindDataChunkOffset(Stream stream)
    {
        if (stream.Length < HeaderBytes) return stream.Length;
        Span<byte> riff = stackalloc byte[12];
        if (stream.Read(riff) < 12) return HeaderBytes;
        if (riff[0] != 'R' || riff[1] != 'I' || riff[2] != 'F' || riff[3] != 'F') return HeaderBytes;

        Span<byte> chunkHeader = stackalloc byte[8];
        while (stream.Position + 8 <= stream.Length)
        {
            if (stream.Read(chunkHeader) < 8) break;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            if (chunkHeader[0] == 'd' && chunkHeader[1] == 'a' && chunkHeader[2] == 't' && chunkHeader[3] == 'a')
                return stream.Position;
            var skip = (long)size + (size & 1);
            if (stream.Position + skip > stream.Length) break;
            stream.Seek(skip, SeekOrigin.Current);
        }
        return HeaderBytes;
    }

    private static int ReadFullFrames(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total & ~1;
    }
}
