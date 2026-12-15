using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Flora;

public sealed record LanLine(double Seconds, string Text);
public sealed record LanResult(Guid Recording, string? Meeting, InboxState? State, DateTime Recorded,
    string? Title = null, LanLine[]? Lines = null, string? Notes = null)
{
    public static LanResult Missing(Guid id) => new(id, null, null, default);
}

public sealed partial class SessionStore
{
    // Project only the fields belonging to this recording while the meeting is locked.
    // Never send a session.json, private scratchpad, screenshots or biometric vectors.
    internal LanResult ProjectResult(Guid recording, InboxItem item)
    {
        lock (gate)
        {
            var meeting = sessions.FirstOrDefault(s => s.Id == item.Id);
            if (meeting == null) return LanResult.Missing(recording);
            var notes = meeting.Notes;
            var sections = new List<string>();
            if (notes != null)
            {
                if (!string.IsNullOrWhiteSpace(notes.Title)) sections.Add(notes.Title);
                if (!string.IsNullOrWhiteSpace(notes.Summary)) sections.Add(notes.Summary);
                foreach (var topic in notes.Topics)
                    sections.Add(string.Join("\n", new[] { topic.Title, topic.Summary }.Concat(topic.Points)));
                foreach (var part in notes.Parts().Where(p => p.Items.Count > 0))
                {
                    sections.Add(part.Title + "\n" + string.Join("\n", part.Items.Select(i =>
                        (i.Done == true ? "✓ " : "• ") +
                        string.Join(" · ", new[] { i.Text, i.Owner, i.Due }.Where(s => !string.IsNullOrWhiteSpace(s))))));
                }
            }
            return new(recording, item.Id, item.State, meeting.StartedAt, meeting.DisplayTitle,
                meeting.Lines.Select(l => new LanLine(l.T, l.Src)).ToArray(),
                sections.Count == 0 ? null : string.Join("\n\n", sections));
        }
    }
}

public sealed partial record LanPeer
{
    internal const int MaxResultBytes = 16 * 1024 * 1024;
    public async Task<(LanResult? Result, string Revision)> FetchAsync(Guid recording, string audioHash,
        string? revision, CancellationToken token)
    {
        if (recording == Guid.Empty || audioHash.Length != 64) throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        using var client = new TcpClient();
        using var tls = await Connect(client, ct).ConfigureAwait(false);
        await Write(tls, new Request(Token, recording, -1, audioHash, default, revision), ct).ConfigureAwait(false);
        var header = await Read<Response>(tls, ct).ConfigureAwait(false);
        if (header.Key is not { Length: 64 }) throw new InvalidDataException();
        if (header.Offset == 0 && revision == header.Key) return (null, header.Key);
        if (header.Offset is <= 0 or > MaxResultBytes) throw new InvalidDataException();
        var data = new byte[(int)header.Offset];
        await tls.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (Convert.ToHexString(SHA256.HashData(data)) != header.Key) throw new InvalidDataException();
        var value = JsonSerializer.Deserialize<LanResult>(data);
        if (value == null || value.Recording != recording ||
            (value.Meeting != null && !Guid.TryParseExact(value.Meeting, "N", out _))) throw new InvalidDataException();
        return (value, header.Key);
    }
}

public sealed partial class LanReceiver
{
    private async Task SendResult(SslStream tls, LanPeer.Request req, CancellationToken ct)
    {
        var item = queue.FindPhoneRecording(req.Id, req.Hash, req.Token);
        var result = item switch
        {
            null => LanResult.Missing(req.Id),
            { State: InboxState.Complete } => sessions?.ProjectResult(req.Id, item) ?? LanResult.Missing(req.Id),
            _ => new LanResult(req.Id, item.Id, item.State, item.Recorded)
        };
        var data = JsonSerializer.SerializeToUtf8Bytes(result);
        if (data.Length > LanPeer.MaxResultBytes) throw new InvalidDataException();
        var revision = Convert.ToHexString(SHA256.HashData(data));
        bool same = revision == req.Revision;
        await LanPeer.Write(tls, new LanPeer.Response(same ? 0 : data.Length, revision), ct);
        if (!same) await tls.WriteAsync(data, ct);
    }
}
