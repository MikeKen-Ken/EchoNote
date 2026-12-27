using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Flora;

// QR holds the endpoint, certificate fingerprint and a one-use invitation. The permanent
// credential travels only inside the pinned TLS session after desktop confirmation.
public sealed partial record LanPeer(string Address, int Port, string Fingerprint, string Token)
{
    public string Encode() => $"EN1|{Address}|{Port}|{Fingerprint}|{Token}";
    public static LanPeer Parse(string text)
    {
        var fields = text.Split('|');
        if (fields.Length != 5 || fields[0] != "EN1" || !IPAddress.TryParse(fields[1], out var ip) ||
            !Local(ip) || !int.TryParse(fields[2], out int port) || port is < 1024 or > 65535 ||
            fields.Skip(3).Any(s => s.Length != 64 || !s.All(Uri.IsHexDigit))) throw new InvalidDataException();
        var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        return new(normalized.ToString(), port, fields[3], fields[4]);
    }

    public static bool Local(IPAddress ip)
    {
        var addr = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        return addr.GetAddressBytes() is
            [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _] or [127, 0, 0, 1];
    }

    internal static bool SecretEquals(string? left, string? right)
    {
        if (left == null || right == null) return false;
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        try
        {
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(a);
            CryptographicOperations.ZeroMemory(b);
        }
    }
    internal static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal record Request(string Token, Guid Id, long Size, string Hash, DateTime Recorded, string? Revision = null, MediaHeader? Media = null);
    internal record MediaHeader(string Name, long Bytes, string Digest);
    internal record Response(long Offset, string? Key = null);

    internal static async Task Write<T>(Stream stream, T value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, bytes.Length);
        await stream.WriteAsync(prefix, ct);
        await stream.WriteAsync(bytes, ct);
    }

    internal static async Task<T> Read<T>(Stream stream, CancellationToken ct)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct);
        int count = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (count is < 1 or > 2048) throw new InvalidDataException();
        byte[] data = new byte[count];
        await stream.ReadExactlyAsync(data, ct);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException();
    }

    public async Task<LanPeer> PairAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        using var client = new TcpClient();
        using var tls = await Connect(client, deadline.Token).ConfigureAwait(false);
        await Write(tls, new Request(Token, Guid.Empty, 0, "", default), deadline.Token).ConfigureAwait(false);
        var answer = await Read<Response>(tls, deadline.Token).ConfigureAwait(false);
        if (answer.Key is not { Length: 64 }) throw new InvalidDataException();
        return this with { Token = answer.Key };
    }

    private async Task<SslStream> Connect(TcpClient client, CancellationToken ct)
    {
        var endpoint = IPAddress.Parse(Address);
        if (!Local(endpoint)) throw new InvalidDataException();
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(endpoint, Port, handshake.Token).ConfigureAwait(false);
        var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
            cert?.GetCertHashString(HashAlgorithmName.SHA256) is { } certHash && SecretEquals(certHash, Fingerprint));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "echonote.local" }, handshake.Token)
                .ConfigureAwait(false);
            return tls;
        }
        catch { tls.Dispose(); throw; }
    }

    public async Task SendAsync(string path, Guid id, DateTime recorded, IProgress<double>? progress, CancellationToken token)
    {
        if (id == Guid.Empty) throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var ct = deadline.Token;
        await using var file = File.OpenRead(path);
        if (file.Length is <= 44 or > RecordingInbox.Limit) throw new InvalidDataException();
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        using var client = new TcpClient();
        using var tls = await Connect(client, ct).ConfigureAwait(false);
        await Write(tls, new Request(Token, id, file.Length, hash, recorded.ToUniversalTime()), ct).ConfigureAwait(false);
        var response = await Read<Response>(tls, ct).ConfigureAwait(false);
        if (response.Offset < 0 || response.Offset > file.Length) throw new InvalidDataException();
        file.Position = response.Offset;
        var block = new byte[65536];
        int n;
        while ((n = await file.ReadAsync(block, ct).ConfigureAwait(false)) != 0)
        {
            await tls.WriteAsync(block.AsMemory(0, n), ct).ConfigureAwait(false);
            progress?.Report((double)file.Position / file.Length);
        }
        var receipt = await Read<Response>(tls, ct).ConfigureAwait(false);
        if (receipt.Offset != file.Length || receipt.Key != hash) throw new InvalidDataException();
    }
}

public sealed partial class LanReceiver : IDisposable
{
    private const int MaxConcurrentConnections = 4;
    private readonly SessionStore? sessions;
    private readonly RecordingInbox queue;
    private readonly string folder;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly SemaphoreSlim receiveGate = new(1, 1);
    private readonly SemaphoreSlim mediaGate = new(1, 1);
    private readonly X509Certificate2 certificate;
    private readonly string fingerprint;
    private Func<string, Task<bool>> confirm;
    private readonly Func<string, bool> save;
    private string? key;
    private string? invitation;
    private DateTime expires;
    private bool disposed;
    private bool serveFinished;
    private readonly object gate = new();
    public bool HasInvitation { get { lock (gate) return invitation != null && expires > DateTime.UtcNow; } }
    public bool Paired { get { lock (gate) return key != null; } }
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public Task Completion { get; }

    public static string CreateIdentity()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=echonote.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        return Convert.ToBase64String(cert.Export(X509ContentType.Pfx));
    }

    public LanReceiver(IPAddress ip, int port, string identity, string? key, Func<string, Task<bool>> confirm,
        Func<string, bool> save, RecordingInbox queue, string folder, SessionStore? sessions = null)
    {
        this.sessions = sessions;
        if (!LanPeer.Local(ip)) throw new ArgumentException(nameof(ip));
        this.queue = queue;
        this.folder = folder;
        this.confirm = confirm;
        this.save = save;
        this.key = key;
        certificate = new X509Certificate2(Convert.FromBase64String(identity), (string?)null, OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        listener = new TcpListener(ip, port);
        try { listener.Start(MaxConcurrentConnections * 2); }
        catch
        {
            certificate.Dispose();
            connectionSlots.Dispose();
            receiveGate.Dispose();
            mediaGate.Dispose();
            stop.Dispose();
            throw;
        }
        Completion = Task.Run(Serve);
    }

    public LanPeer Invite()
    {
        lock (gate)
        {
            if (disposed || serveFinished) throw new ObjectDisposedException(nameof(LanReceiver));
            invitation = LanPeer.Secret();
            expires = DateTime.UtcNow.AddMinutes(2);
            return new(((IPEndPoint)listener.LocalEndpoint).Address.ToString(), Port,
                fingerprint, invitation);
        }
    }

    private async Task Serve()
    {
        var active = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    Log.Debug($"inbox: accept error ({e.GetType().Name})");
                    continue;
                }

                bool isLocal = false;
                try
                {
                    isLocal = client.Client.RemoteEndPoint is IPEndPoint ep && LanPeer.Local(ep.Address);
                }
                catch (Exception e)
                {
                    if (!stop.IsCancellationRequested)
                        Log.Debug($"inbox: remote endpoint error ({e.GetType().Name})");
                }
                if (!isLocal)
                {
                    client.Dispose();
                    continue;
                }

                try
                {
                    await connectionSlots.WaitAsync(stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }

                var handler = HandleClientAsync(client);
                lock (active)
                {
                    active.RemoveAll(t => t.IsCompleted);
                    active.Add(handler);
                }
            }
        }
        finally
        {
            Task[] pending;
            lock (active) pending = active.ToArray();
            if (pending.Length > 0)
            {
                try { await Task.WhenAll(pending); }
                catch { }
            }
            lock (gate)
            {
                serveFinished = true;
                certificate.Dispose();
                connectionSlots.Dispose();
                receiveGate.Dispose();
                mediaGate.Dispose();
                stop.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate },
                    deadline.Token);
                var req = await LanPeer.Read<LanPeer.Request>(tls, deadline.Token);
                if (req.Id == Guid.Empty)
                {
                    Func<string, Task<bool>> confirmHandler;
                    lock (gate)
                    {
                        if (invitation == null || !LanPeer.SecretEquals(req.Token, invitation) || expires < DateTime.UtcNow) return;
                        invitation = null;
                        confirmHandler = confirm;
                    }
                    deadline.CancelAfter(TimeSpan.FromMinutes(1));
                    if (!await confirmHandler(client.Client.RemoteEndPoint!.ToString()!).WaitAsync(deadline.Token)) return;
                    var next = LanPeer.Secret();
                    lock (gate)
                    {
                        if (stop.IsCancellationRequested || !save(next)) return;
                        key = next;
                        confirm = _ => Task.FromResult(false);
                    }
                    await LanPeer.Write(tls, new LanPeer.Response(0, next), deadline.Token);
                }
                else
                {
                    lock (gate) if (key == null || !LanPeer.SecretEquals(req.Token, key)) return;
                    if (req.Size == -1)
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(20));
                        await SendResult(tls, req, deadline.Token);
                        return;
                    }
                    deadline.CancelAfter(TimeSpan.FromMinutes(30));
                    if (req.Size == -2)
                    {
                        await mediaGate.WaitAsync(deadline.Token);
                        try { await ReceiveMedia(tls, req, deadline.Token); }
                        finally { mediaGate.Release(); }
                    }
                    else
                    {
                        await receiveGate.WaitAsync(deadline.Token);
                        try { await Receive(tls, req, deadline.Token); }
                        finally { receiveGate.Release(); }
                    }
                }
            }
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            Log.Debug($"inbox: connection closed ({e.GetType().Name})");
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        finally
        {
            connectionSlots.Release();
        }
    }

    private async Task Receive(SslStream tls, LanPeer.Request req, CancellationToken ct)
    {
        if (req.Size is <= 44 or > RecordingInbox.Limit || req.Hash is not { Length: 64 } || !req.Hash.All(Uri.IsHexDigit)
            || req.Recorded.Kind != DateTimeKind.Utc || req.Recorded.Year is < 2000 or > 2200) throw new InvalidDataException();
        Directory.CreateDirectory(folder);
        var part = Path.Combine(folder, req.Hash + ".wav");
        if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < req.Size * 2 + 10485760) throw new IOException();
        // Only the paired phone can write one resumable partial, never a caller-supplied path.
        foreach (var old in Directory.EnumerateFiles(folder, "*.wav"))
            if (Path.GetFileNameWithoutExtension(old) is { Length: 64 } name && name.All(Uri.IsHexDigit) && name != req.Hash)
            {
                try { File.Delete(old); } catch (IOException) { }
            }
        await using (var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536, true))
        {
            if (file.Length > req.Size) file.SetLength(0);
            file.Position = file.Length;
            await LanPeer.Write(tls, new LanPeer.Response(file.Length), ct);
            var block = new byte[65536];
            while (file.Position < req.Size)
            {
                int n = await tls.ReadAsync(block.AsMemory(0, (int)Math.Min(req.Size - file.Position, block.Length)), ct);
                if (n == 0) throw new EndOfStreamException();
                await file.WriteAsync(block.AsMemory(0, n), ct);
            }
            file.Flush(true);
            file.Position = 0;
            await file.ReadExactlyAsync(block.AsMemory(0, 12), ct);
            if (!block.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !block.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            {
                file.SetLength(0);
                throw new InvalidDataException();
            }
        }
        try { await queue.AddAsync(part, ct, req.Id, req.Recorded, req.Hash, req.Token); }
        catch (InvalidDataException) { File.Delete(part); throw; }
        File.Delete(part);
        await LanPeer.Write(tls, new LanPeer.Response(req.Size, req.Hash), ct);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (!serveFinished)
            {
                try { stop.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        listener.Stop();
    }
}
