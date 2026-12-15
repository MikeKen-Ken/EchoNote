using System.Diagnostics;
using System.Text;
using Flora;
using Flora.Audio;
using Flora.Speech;

// Developer checks for the engines on a Mac, without the UI (Program.cs is the Windows one):
//   flora-cli models                       download / verify the models
//   flora-cli transcribe <audio>           one decode of a whole file
//   flora-cli listen <audio> [target]      the live pipeline on a file (fast)
//   flora-cli loopback <audio> [target]    play the file on the speakers and hear the Mac (real path)
//   flora-cli mic [seconds]                the live pipeline on the microphone (FLORA_MIC=<uid>)
//   flora-cli both <audio> [target]        the app's source: the Mac and the microphone, file played aloud
//   flora-cli mics                         microphones, the default marked
//   flora-cli permissions                  where the user stands on the microphone
//   flora-cli import <file|link>           导入音视频: a file or video link recognized as the app imports it
//   flora-cli micusers                     meeting apps in a call (开会检测)
// Audio of any kind macOS reads (afconvert). loopback, mic and both need permission: run them from
// Terminal (macOS asks for it), or through scripts/mac-cli.sh, which wraps the CLI in an app.
Console.OutputEncoding = Encoding.UTF8;
Log.Echo = l => Console.Error.WriteLine("  · " + l);
if (Environment.GetEnvironmentVariable("FLORA_DATA") is { Length: > 0 } dataDir) Paths.Roaming = dataDir;
MacPlatform.EnsureRegistered();
var cmd = args.FirstOrDefault() ?? "help";
var models = new ModelStore();
var asrModel = AsrModels.Parse(Environment.GetEnvironmentVariable("FLORA_ASR"));
var asrLang = Environment.GetEnvironmentVariable("FLORA_ASR_LANG");
var asrThreads = int.TryParse(Environment.GetEnvironmentVariable("FLORA_THREADS"), out var thr) && thr > 0 ? thr : 4;
// The system's languages, as GlobalizationPreferences.Languages gives them on Windows.
string[] sys = [System.Globalization.CultureInfo.CurrentUICulture.Name is { Length: > 0 } ui ? ui : "zh-CN"];

switch (cmd)
{
    case "models":
    {
        var last = -1;
        await models.Download(asrModel, new Progress<(long Done, long Total)>(p =>
        {
            var pct = (int)(p.Done * 100 / Math.Max(1, p.Total));
            if (pct != last) { last = pct; Console.Write($"\r[{AsrModels.IdOf(asrModel)}] {pct}%"); }
        }), CancellationToken.None);
        Console.WriteLine($"\n[{AsrModels.IdOf(asrModel)}] ready: {models.IsReady(asrModel)}");
        break;
    }
    case "transcribe":
    {
        using var rec = new Recognizer(models, threads: asrThreads, model: asrModel, language: asrLang) { Fix = GlossaryFix() };
        var samples = ReadAll(args[1]);
        var w = Stopwatch.StartNew();
        var r = rec.Recognize(samples);
        Console.WriteLine($"[{AsrModels.IdOf(asrModel)}:{r.Lang}] {r.Text}");
        Console.WriteLine($"{samples.Length / 16000.0:F1} s audio decoded in {w.ElapsedMilliseconds} ms (RTF {w.Elapsed.TotalSeconds / Math.Max(0.01, samples.Length / 16000.0):F3})");
        break;
    }
    case "listen":
    case "loopback":
    case "mic":
    case "both":
        await Meeting(cmd, args);
        break;
    case "permissions":
        Console.WriteLine($"microphone: {MacPermissions.Microphone}");
        break;
    case "import":
    {
        var input = args[1];
        string? dir = null;
        if (input.Contains("://"))
        {
            dir = Path.Combine(Path.GetTempPath(), "flora-cli-import-" + Guid.NewGuid().ToString("N"));
            var got = await MacVideoDownload.Download(input, dir, CancellationToken.None);
            Console.WriteLine($"downloaded: {got.Title} ({Path.GetExtension(got.Path)})");
            input = got.Path;
        }
        try
        {
            using var rec = new Recognizer(models, threads: asrThreads, model: asrModel, language: asrLang);
            var w = Stopwatch.StartNew();
            var session = await MacMediaImport.Recognize(input, rec, models, false, null, CancellationToken.None);
            foreach (var line in session.Lines) Console.WriteLine($"{line.T,7:F1}  {line.Src}");
            Console.WriteLine($"{session.Lines.Count} lines, {(session.EndedAt - session.StartedAt)?.TotalSeconds:F1} s in {w.ElapsedMilliseconds} ms");
        }
        finally { if (dir != null) Directory.Delete(dir, true); }
        break;
    }
    case "micusers":
        foreach (var (k, v) in MacMicUsers.InCall()) Console.WriteLine($"{v} ({k})");
        Console.WriteLine("done");
        break;
    case "mics":
        foreach (var d in MacAudioDevices.Inputs())
            Console.WriteLine($"{(d.IsDefault ? "*" : " ")} {d.Name}  {d.Id}{(MacAudioDevices.IsStuck(d.Id) == true ? "  STUCK (sudo killall coreaudiod)" : "")}");
        break;
    default:
        Console.WriteLine("usage: models | transcribe <f> | listen <f> [target] | loopback <f> [target] | mic [seconds] | both <f> [target] | mics | permissions | import <file|link> | micusers");
        break;
}

async Task Meeting(string cmd, string[] args)
{
    var target = cmd != "mic" && args.Length > 2 ? args[2] : "auto";
    var settings = new AppSettings { Target = target, TranslationOn = false };
    var tmp = Path.Combine(Path.GetTempPath(), "flora-cli-sessions");
    var store = new SessionStore(tmp);
    var ai = new AiClient();
    var translator = new TranslationService(ai) { Machine = () => settings.MachineTranslator };
    var notes = new NotesEngine(ai, store);
    using var rec = new Recognizer(models, threads: asrThreads, model: asrModel, language: asrLang) { Fix = GlossaryFix() };
    var listen = new ListenEngine(rec, models);
    using var prints = new Voiceprints(models);
    var tagger = new SpeakerTagger(() => prints);
    if (Environment.GetEnvironmentVariable("FLORA_TURNS") != "0")
        listen.Turns = (s, heard) => new TurnFinder(prints.Embed, tagger.Nearest).Points(s, heard.SentenceEnds());
    var meeting = new MeetingController(settings, store, translator, notes, listen, () => sys, tagger);
    var w = Stopwatch.StartNew();
    var lastPartial = "";
    meeting.SubtitleChanged += s =>
    {
        if (!s.Live || s.Source == lastPartial) return;
        lastPartial = s.Source;
        Console.WriteLine($"{w.Elapsed.TotalSeconds,6:F1}s  ~ {Tail(s.Source)}");
    };
    var failed = new TaskCompletionSource();
    meeting.Error += e => { Console.WriteLine("ERROR " + e); failed.TrySetResult(); };

    MacLoopbackSource? tap = null;
    MacMicSource? mic = null;
    if (cmd == "listen")
    {
        var wav = ToWav16k(args[1]);
        var file = new Pcm16WavSource(wav);
        var done = new TaskCompletionSource();
        file.Finished += () => done.TrySetResult();
        meeting.Start(file);
        await Task.WhenAny(done.Task, failed.Task);
        // Read faster than real time, the decoder is still behind: wait until it stops moving.
        double fed;
        do { fed = listen.FedSeconds; await Task.Delay(1500); } while (listen.FedSeconds > fed);
    }
    else
    {
        // Live sources: the first start asks macOS for permission and waits for the answer.
        if (cmd is "loopback" or "both") tap = new MacLoopbackSource();
        if (cmd is "mic" or "both") mic = new MacMicSource(Environment.GetEnvironmentVariable("FLORA_MIC"));
        IAudioSource source = cmd switch
        {
            "loopback" => new SteadySource(tap!),
            "mic" => new SteadySource(mic!),
            _ => new BothEnds(new SteadySource(tap!), new SteadySource(mic!)),
        };
        meeting.Start(source);
        if (cmd == "mic")
        {
            var seconds = args.Length > 1 && double.TryParse(args[1], out var s) ? s : 15;
            Console.WriteLine($"listening to the microphone for {seconds:F0} s…");
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(seconds)), failed.Task);
        }
        else
        {
            // A moment for the device to start, then the file on the speakers.
            await Task.Delay(800);
            using var player = Process.Start("afplay", [args[1]])!;
            await Task.WhenAny(player.WaitForExitAsync(), failed.Task);
        }
        // The last sentence ends on the quiet after it.
        await Task.Delay(2500);
    }
    var id = meeting.SessionId!;
    Console.WriteLine("\n=== lines ===");
    var snap = store.Snapshot(id)!;
    var numbers = SpeakerLabels.Numbers(snap.Lines);
    var names = SpeakerLabels.Names(snap);
    foreach (var l in snap.Lines)
        Console.WriteLine($"{TranscriptExport.Clock(l.T)} {SpeakerLabels.Who(l, numbers, names),-6} [{l.Speaker}] (voice {l.Voice?.ToString() ?? "-"}) {l.Src}"
                          + (l.Fixes is { Count: > 0 } f ? "   [词库: " + string.Join(", ", f.Select(x => $"{x.From}→{x.To}")) + "]" : ""));
    Console.WriteLine($"speakers on show: {SpeakerLabels.ShownCount(snap.Lines)}");
    if (tap != null) Console.WriteLine($"tap: {tap.FramesIn} frames at {tap.DeviceRate} Hz");
    if (mic != null) Console.WriteLine($"mic: {mic.FramesIn} frames at {mic.DeviceRate} Hz{(mic.Failure != MacCaptureFailure.None ? $", failed: {mic.Failure}" : "")}");
    meeting.Stop();
    try { Directory.Delete(tmp, true); } catch { }
}

static string Tail(string s) => s.Length > 60 ? "…" + s[^60..] : s;

// FLORA_GLOSSARY=<glossary.json>: recognition corrected against that glossary, as the app does.
static Func<string, (string, IReadOnlyList<TermFix>)>? GlossaryFix() =>
    Environment.GetEnvironmentVariable("FLORA_GLOSSARY") is { Length: > 0 } g ? new Glossary(g).FixWithDetails : null;

// Any audio macOS reads, as 16 kHz mono 16-bit WAV (afconvert ships with macOS), in a temp file.
static string ToWav16k(string path)
{
    var wav = Path.Combine(Path.GetTempPath(), $"flora-cli-{Guid.NewGuid():N}.wav");
    using var p = Process.Start(new ProcessStartInfo("afconvert", ["-f", "WAVE", "-d", "LEI16@16000", "-c", "1", path, wav])
    {
        RedirectStandardError = true,
    })!;
    var error = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) throw new InvalidDataException($"afconvert could not read {path}: {error.Trim()}");
    AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { File.Delete(wav); } catch { } };
    return wav;
}

static float[] ReadAll(string path)
{
    var bytes = File.ReadAllBytes(ToWav16k(path));
    // afconvert writes a plain RIFF: find the data chunk, then 16-bit samples.
    var i = 12;
    while (i + 8 <= bytes.Length)
    {
        var size = BitConverter.ToInt32(bytes, i + 4);
        if (Encoding.ASCII.GetString(bytes, i, 4) == "data")
        {
            var n = Math.Min(size, bytes.Length - i - 8) / 2;
            var samples = new float[n];
            for (var k = 0; k < n; k++) samples[k] = BitConverter.ToInt16(bytes, i + 8 + k * 2) / 32768f;
            return samples;
        }
        i += 8 + size + (size & 1);
    }
    throw new InvalidDataException("no audio in " + path);
}
