using System.IO;
using Flora.Localization;
using Flora.Speech;

namespace Flora.App;

internal sealed class InboxController : IDisposable
{
    private readonly AppModel model;
    public PhoneHost Phone { get; }
    internal AiClient Ai => model.Ai;
    public InboxAutomation Automation { get; } = new(Path.Combine(Paths.Roaming, "Inbox"));
    public string? AutomationIssue { get; private set; }

    public string? NotesStatus(string id) =>
        model.Store.Get(id)?.Notes is { IsEmpty: false } ? "纪要已生成" : Automation.Status(id) switch
        {
            InboxAutomation.NotesState.Working => "整理中…",
            InboxAutomation.NotesState.Failed => "纪要生成未完成",
            InboxAutomation.NotesState.Pending => "等待整理",
            _ => null
        };
    public RecordingInbox Queue { get; }
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private Task? watchTask;
    private Task? processTask;
    private Task? notesTask;
    private int disposed;
    private CancellationTokenSource? active;
    private string? current;
    private bool committing;
    internal bool IsCommitting(string id) { lock (gate) return committing && current == id; }
    public string? FolderIssue { get; private set; }
    public string? QueueIssue { get; private set; }

    public InboxController(AppModel model, bool preview)
    {
        this.model = model;
        Queue = new RecordingInbox(Path.Combine(Paths.Roaming, "Inbox"), id =>
            model.Store.Get(id) != null && File.Exists(Path.Combine(model.Store.SessionFolder(id), "session.json")), model.Store.SessionFolder);
        Phone = new PhoneHost(Queue, model.Store, preview);
        if (!preview) Start();
    }

    public void Start()
    {
        lock (gate)
        {
            if (disposed != 0 || watchTask != null) return;
            watchTask = Task.Run(WatchLoop);
            processTask = Task.Run(ProcessLoop);
            notesTask = Task.Run(NotesLoop);
        }
    }

    private InboxItem[] SnapshotItems()
    {
        lock (gate) return Queue.Items.ToArray();
    }

    private async Task NotesLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var items = SnapshotItems();
                string? handledId = null;
                var hadNotesBefore = false;
                if (!model.IsListening && !model.Notes.IsBusy &&
                    await Automation.RunNextAsync(model.Store, model.Ai, id =>
                    {
                        var ok = items.Any(i => i.Id == id && i.State == InboxState.Complete && i.Title.Length > 0)
                            && model.Notes.GeneratingId != id;
                        if (ok && handledId == null)
                        {
                            handledId = id;
                            hadNotesBefore = model.Store.Get(id)?.Notes != null;
                        }
                        return ok;
                    }, model.Notes.Language, stop.Token))
                {
                    if (handledId != null && !hadNotesBefore
                        && Automation.Status(handledId) == null
                        && model.Store.Get(handledId)?.Notes != null
                        && model.Store.GroupOf(handledId) is { } groupId
                        && model.Store.GroupExportFolder(groupId) != null)
                    {
                        _ = model.TryAutoExportAsync(handledId, quiet: true);
                    }
                    continue;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch { AutomationIssue = "无法保存设置，请检查磁盘空间和权限。"; }
            try { await Task.Delay(1500, stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task WatchLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Queue.ScanAsync(stop.Token);
                FolderIssue = null;
            }
            catch (OperationCanceledException) { return; }
            catch { FolderIssue = "暂时无法读取目录或文件，将自动重试。"; }
            try { await Task.Delay(3000, stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void Cancel(string id)
    {
        lock (gate)
        {
            if (id == current && Queue.Items.Any(i => i.Id == id && i.State == InboxState.Working))
            {
                if (!committing) active?.Cancel();
            }
            else Queue.Change(id, InboxState.Cancelled);
        }
    }

    private async Task ProcessLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                InboxItem? item;
                lock (gate)
                {
                    item = Queue.Items.FirstOrDefault(i => i.State is InboxState.Queued or InboxState.Working ||
                        (i.State == InboxState.Waiting && i.RetryAfter <= DateTime.UtcNow));
                    if (item != null)
                    {
                        Queue.Change(item.Id, InboxState.Working);
                        current = item.Id;
                        active = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    }
                }
                QueueIssue = null;
                if (item != null) await Process(item, active!.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception) { QueueIssue = "无法保存队列，请检查磁盘空间和权限。"; }
            finally
            {
                lock (gate)
                {
                    active?.Dispose();
                    active = null;
                    current = null;
                    committing = false;
                }
            }
            try { await Task.Delay(1000, stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task Process(InboxItem item, CancellationToken token)
    {
        string wav = Queue.Input(item) + ".decoding.wav";
        try
        {
            if (model.Store.Get(item.Id) == null)
            {
                Session session;
                if (QwenImport.IsAvailable())
                {
                    Func<string, (string Text, IReadOnlyList<TermFix> Fixes)> fix =
                        text => model.Settings.GlossaryOn ? model.Glossary.FixWithDetails(text) : (text, []);
                    var glossaryContext = model.Settings.GlossaryOn ? model.Glossary.ContextPrompt() : null;
                    session = await QwenImport.Recognize(Queue.Input(item), model.Models, null, token, wav,
                        distinguishVoices: Automation.Voices,
                        speakersUnavailable: () => model.Say(L.T("声纹模型不可用，本次仅转写。")),
                        fix: fix,
                        glossaryContext: glossaryContext);
                }
                else if (model.Recognizer is { IsRemote: false } localRec)
                {
                    // Yield CPU while a live meeting is actively recording so local batch import never starves live captions.
                    while (model.IsListening)
                        await Task.Delay(500, token);
                    session = await WindowsMediaImport.Recognize(
                        Queue.Input(item), localRec, model.Models, model.Settings.SpeakerVoices, null, token, wav);
                }
                else
                {
                    throw new InvalidOperationException(L.T("本机暂无可用的本地语音识别引擎，请先下载本地模型或安装 GPU 引擎。"));
                }
                session.Title = item.Title;
                session.Renamed = false;
                var duration = session.Duration;
                session.StartedAt = item.Recorded;
                session.EndedAt = item.Recorded.Add(duration);
                session.TemplateId = model.Settings.DefaultTemplateId;
                session.HasAudio = true;
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    committing = true;
                }
                // Persist consent and transcript identity before publishing the meeting. A restarted
                // worker can only consume the job after the corresponding queue receipt is complete.
                try { Automation.Enqueue(item.Id, session); }
                catch { AutomationIssue = "无法保存设置，请检查磁盘空间和权限。"; }
                model.Store.Import(session, Guid.ParseExact(item.Id, "N"), folder =>
                {
                    if (WindowsAudioArchive.CompressToLocalArchive(folder, [wav]) == null) throw new IOException();
                });
            }
            Queue.Change(item.Id, InboxState.Complete);
            try { File.Delete(Queue.Input(item)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try
            {
                if (Automation.Notify) model.Say(L.T("收件箱转写完成，可打开会议回听。"));
            }
            catch { AutomationIssue = "无法保存设置，请检查磁盘空间和权限。"; }
        }
        catch (GpuBusyException)
        {
            lock (gate)
            {
                if (token.IsCancellationRequested)
                    Queue.Change(item.Id, stop.IsCancellationRequested ? InboxState.Queued : InboxState.Cancelled);
                else Queue.Change(item.Id, InboxState.Waiting, null, DateTime.UtcNow.AddMinutes(1));
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            Queue.Change(item.Id, stop.IsCancellationRequested ? InboxState.Queued : InboxState.Cancelled);
        }
        catch (Exception e)
        {
            Queue.Change(item.Id, InboxState.Failed, e is InvalidOperationException ? e.Message :
                L.T("请检查录音格式、磁盘空间和权限。"));
        }
        finally { try { File.Delete(wav); } catch { } }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Phone.Dispose();
        stop.Cancel();
        Automation.Stop();
        Task[] tasks;
        lock (gate)
            tasks = new[] { watchTask, processTask, notesTask }.OfType<Task>().ToArray();
        if (tasks.Length == 0)
        {
            stop.Dispose();
            return;
        }
        var all = Task.WhenAll(tasks);
        try
        {
            if (all.Wait(TimeSpan.FromSeconds(2)))
                stop.Dispose();
            else
                _ = all.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        }
        catch
        {
            stop.Dispose();
        }
    }
}
