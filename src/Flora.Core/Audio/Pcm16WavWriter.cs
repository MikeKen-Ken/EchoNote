using System.Buffers.Binary;

namespace Flora.Audio;

/// Writes 16-bit mono PCM WAV audio directly without third-party audio dependencies.
public sealed class Pcm16WavWriter : IDisposable
{
    private const int HeaderBytes = 44;
    private readonly FileStream stream;
    private bool disposed;

    public Pcm16WavWriter(string path, int sampleRate = 16000, bool append = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        stream = new FileStream(path, append ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Span<byte> header = stackalloc byte[HeaderBytes];
            "RIFF"u8.CopyTo(header[0..4]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], 36);
            "WAVE"u8.CopyTo(header[8..12]);
            "fmt "u8.CopyTo(header[12..16]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
            BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)(sampleRate * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 2);
            BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
            "data"u8.CopyTo(header[36..40]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], 0);
            if (append && stream.Length > 0)
            {
                // Only append to our own fixed-format mono WAV. Never truncate an incompatible file.
                Span<byte> existing = stackalloc byte[HeaderBytes];
                stream.ReadExactly(existing);
                if (!existing[..4].SequenceEqual(header[..4]) || !existing[8..40].SequenceEqual(header[8..40]) ||
                    stream.Length % 2 != 0) throw new InvalidDataException();
                DataBytes = stream.Length - HeaderBytes;
                stream.Position = stream.Length;
            }
            else stream.Write(header);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public long DataBytes { get; private set; }

    public void Write(ReadOnlySpan<float> samples)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (samples.IsEmpty) return;

        Span<byte> buffer = stackalloc byte[2048];
        var offset = 0;
        while (offset < samples.Length)
        {
            var count = Math.Min(1024, samples.Length - offset);
            for (var i = 0; i < count; i++)
            {
                var pcm = (short)Math.Clamp(samples[offset + i] * 32767f, short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.Slice(i * 2, 2), pcm);
            }
            stream.Write(buffer[..(count * 2)]);
            DataBytes += count * 2L;
            offset += count;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            Span<byte> size = stackalloc byte[4];
            stream.Seek(4, SeekOrigin.Begin);
            BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)Math.Min(uint.MaxValue, 36 + DataBytes));
            stream.Write(size);

            stream.Seek(40, SeekOrigin.Begin);
            BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)Math.Min(uint.MaxValue, DataBytes));
            stream.Write(size);
        }
        finally
        {
            stream.Dispose();
        }
    }
}
