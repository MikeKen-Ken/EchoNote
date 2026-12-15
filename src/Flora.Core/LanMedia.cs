using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Flora;

public sealed partial record LanPeer
{
    internal async Task SendMediaAsync(PocketRecording clip, string audioHash, PocketMedia media, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        await using var file = File.OpenRead(media.Path);
        if (file.Length is <= 0 or > PocketMedia.Limit) throw new InvalidDataException();
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        file.Position = 0;
        using var client = new TcpClient();
        using var tls = await Connect(client, ct).ConfigureAwait(false);
        // Negative size makes legacy receivers reject this before accepting any payload.
        await Write(tls, new Request(Token, clip.Id, -2, audioHash, clip.Recorded, Media:
            new MediaHeader(media.Name, file.Length, digest)), ct).ConfigureAwait(false);
        if ((await Read<Response>(tls, ct).ConfigureAwait(false)).Offset != 0) throw new InvalidDataException();
        await file.CopyToAsync(tls, ct).ConfigureAwait(false);
        var receipt = await Read<Response>(tls, ct).ConfigureAwait(false);
        if (receipt.Offset != file.Length || receipt.Key != digest) throw new InvalidDataException();
    }
}

public sealed partial class LanReceiver
{
    private async Task ReceiveMedia(SslStream tls, LanPeer.Request req, CancellationToken ct)
    {
        if (req.Media is not { Bytes: > 0 and <= PocketMedia.Limit, Digest.Length: 64 } media ||
            queue.FindPhoneRecording(req.Id, req.Hash, req.Token) == null) throw new InvalidDataException();
        var entry = PocketMedia.Parse(folder, media.Name);
        if (entry.Second > 28800) throw new InvalidDataException();
        Directory.CreateDirectory(folder);
        if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < media.Bytes + 10485760) throw new IOException();
        string temp = Path.Combine(folder, "attachment.tmp");
        try
        {
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                await LanPeer.Write(tls, new LanPeer.Response(0), ct);
                var block = new byte[65536];
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (file.Length < media.Bytes)
                {
                    int n = await tls.ReadAsync(block.AsMemory(0, (int)Math.Min(media.Bytes - file.Length, block.Length)), ct);
                    if (n == 0) throw new EndOfStreamException();
                    hash.AppendData(block, 0, n);
                    await file.WriteAsync(block.AsMemory(0, n), ct);
                }
                if (Convert.ToHexString(hash.GetHashAndReset()) != media.Digest) throw new InvalidDataException();
                file.Flush(true);
                PocketMedia.Check(file, entry.Kind);
            }
            ct.ThrowIfCancellationRequested();
            queue.AcceptMedia(req, temp);
            await LanPeer.Write(tls, new LanPeer.Response(media.Bytes, media.Digest), ct);
        }
        finally { File.Delete(temp); }
    }
}
