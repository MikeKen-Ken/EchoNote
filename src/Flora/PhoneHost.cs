using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows.Threading;

namespace Flora.App;

// Owned by the tray model. A closed pairing dialog must not keep an interactive invitation alive.
internal sealed class PhoneHost : IDisposable
{
    internal const string Identity = "echo-lan-identity", Device = "echo-lan-phone";
    private readonly string preference = Path.Combine(Paths.Roaming, "phone-receive.txt");
    private readonly RecordingInbox queue;
    private readonly SessionStore store;
    private readonly DispatcherTimer retry = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly object gate = new();
    private readonly bool preview;
    private int restoring;
    private bool disposed;
    public LanReceiver? Receiver { get; private set; }
    public string? Address { get; private set; }
    public bool Background { get; private set; }

    public PhoneHost(RecordingInbox queue, SessionStore store, bool preview)
    {
        this.queue = queue;
        this.store = store;
        this.preview = preview;
        if (preview) return;
        retry.Tick += (_, _) => Restore();
        try
        {
            if (!File.Exists(preference)) return;
            var address = File.ReadAllText(preference).Trim();
            if (!IPAddress.TryParse(address, out var ip) || !LanPeer.Local(ip) || IPAddress.IsLoopback(ip)) return;
            Address = address;
            Background = true;
            retry.Start();
            Restore();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Restore()
    {
        if (disposed || !Background || Address == null) return;
        if (Interlocked.Exchange(ref restoring, 1) == 1) return;
        var address = Address;
        _ = Task.Run(() =>
        {
            try
            {
                if (disposed || !Background) return;
                bool hasAddress = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Any(a => a.Address.ToString() == address);
                if (!hasAddress)
                {
                    CloseReceiver();
                    return;
                }
                lock (gate)
                {
                    if (disposed || !Background || Address != address) return;
                    if (Receiver != null && !Receiver.Completion.IsCompleted) return;
                }
                var identity = AIKey.Read(Identity);
                var key = AIKey.Read(Device);
                if (identity == null || key == null) return;
                lock (gate)
                {
                    if (disposed || !Background || Address != address) return;
                    CloseReceiverLocked();
                    Receiver = Create(address, identity, key, _ => Task.FromResult(false));
                }
            }
            catch { /* Wi-Fi may reconnect after the app or resume from sleep. */ }
            finally
            {
                Interlocked.Exchange(ref restoring, 0);
            }
        });
    }

    private LanReceiver Create(string address, string identity, string? key, Func<string, Task<bool>> confirm) =>
        new(IPAddress.Parse(address), 47683, identity, key, confirm, token => AIKey.Save(Device, token),
            queue, Path.Combine(Paths.Roaming, "Incoming"), store);

    public LanReceiver Open(string address, string identity, Func<string, Task<bool>> confirm)
    {
        lock (gate)
        {
            if (preview || disposed || Receiver != null) throw new InvalidOperationException();
            var key = AIKey.Read(Device);
            Address = address;
            Receiver = Create(address, identity, key, key == null ? confirm : _ => Task.FromResult(false));
            return Receiver;
        }
    }

    public void SetBackground(bool enabled)
    {
        if (preview || disposed) throw new InvalidOperationException();
        if (enabled)
        {
            if (Receiver?.Paired != true || Address == null) throw new InvalidOperationException();
            File.WriteAllText(preference + ".tmp", Address);
            File.Move(preference + ".tmp", preference, true);
            retry.Start();
        }
        else
        {
            File.Delete(preference);
            retry.Stop();
        }
        Background = enabled;
    }

    private void CloseReceiverLocked()
    {
        Receiver?.Dispose();
        Receiver = null;
    }

    public void CloseReceiver()
    {
        lock (gate) CloseReceiverLocked();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            retry.Stop();
            CloseReceiverLocked();
        }
    }
}
