using System.Net;
using System.Security.Authentication;
using Flora.Audio;
using Xunit;

namespace Flora.Tests;

public class LanTransferTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("echo-lan").FullName;

    [Fact]
    public async Task PairPinnedTlsWithOneTimeInviteResumeAndDeduplicate()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var queue = new RecordingInbox(Path.Combine(root, "queue"));
        var identity = LanReceiver.CreateIdentity();
        string? saved = null;
        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        var server = new LanReceiver(IPAddress.Loopback, 0, identity, null, _ => Task.FromResult(true),
            s => (saved = s) != null, queue, staging);
        using (server)
        {
            var qr = LanPeer.Parse(server.Invite().Encode());
            var phone = await qr.PairAsync(ct);
            Assert.Equal(saved, phone.Token);
            await Assert.ThrowsAnyAsync<IOException>(() => qr.PairAsync(ct));
            await Assert.ThrowsAnyAsync<AuthenticationException>(() =>
                (qr with { Fingerprint = new string('0', 64) }).PairAsync(ct));
            var path = Path.Combine(root, "meeting.wav");
            using (var writer = new Pcm16WavWriter(path)) writer.Write(new float[160000]);
            var data = File.ReadAllBytes(path);
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            File.WriteAllBytes(Path.Combine(staging, hash + ".wav"), data[..80000]);
            var id = Guid.NewGuid();
            var date = DateTime.UtcNow.AddDays(-1);
            await phone.SendAsync(path, id, date, null, ct);
            await phone.SendAsync(path, id, date, null, ct);
            await queue.AddAsync(path);
            var received = Assert.Single(queue.Items);
            Assert.Equal(date, received.Recorded);
            Assert.Equal(data, File.ReadAllBytes(queue.Input(received)));
            await Assert.ThrowsAnyAsync<IOException>(() => qr.SendAsync(path, id, date, null, ct));
            Assert.Empty(Directory.GetFiles(staging));
        }
        await server.Completion.WaitAsync(ct);
    }

    [Fact]
    public async Task RejectedQrExpiresAndNewInvitationCanPair()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        bool accept = false;
        using var receiver = new LanReceiver(IPAddress.Loopback, 0, LanReceiver.CreateIdentity(), null,
            _ => Task.FromResult(accept), _ => true, new RecordingInbox(root), Path.Combine(root, "receiving"));
        var old = receiver.Invite();
        Assert.True(receiver.HasInvitation);
        await Assert.ThrowsAnyAsync<IOException>(() => old.PairAsync(ct));
        Assert.False(receiver.HasInvitation);
        Assert.False(receiver.Paired);
        accept = true;
        var fresh = receiver.Invite();
        await Assert.ThrowsAnyAsync<IOException>(() => old.PairAsync(ct));
        await fresh.PairAsync(ct);
        Assert.True(receiver.Paired);
        Assert.False(receiver.HasInvitation);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("0.0.0.0")]
    [InlineData("example.org")]
    public void RefusesInvalidEndpoints(string address)
    {
        Assert.Throws<InvalidDataException>(() => LanPeer.Parse($"EN1|{address}|47777|{new string('A',64)}|{new string('F',64)}"));
    }

    public void Dispose() => Directory.Delete(root, true);
}
