using System.Diagnostics;
using Flora.Audio;
using Xunit;

namespace Flora.Tests;

public sealed class P2HardeningTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-p2-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void EchoCheck_LongPcUtteranceDoesNotSwallowShortScatteredReply()
    {
        const string heard = "send the specification to the team";
        const string played = "Please send the updated quarterly architecture specification document to the whole engineering team by Friday afternoon";

        Assert.False(EchoCheck.IsEcho(heard, played));
    }

    [Fact]
    public void EchoCheck_ContiguousEchoInsideLongPcUtteranceRemainsDetected()
    {
        const string heard = "the updated quarterly architecture specification";
        const string played = "Good morning everyone, before we jump into the roadmap, please send the updated quarterly architecture specification document to the whole engineering team by Friday afternoon so QA can review every section.";

        Assert.True(EchoCheck.IsEcho(heard, played));
    }

    [Fact]
    public void TodoCenter_CountPendingUnifiedMatchesCollectUnifiedForArchivedLegacyQuoteCommitment()
    {
        var profile = SubDir("todo-arch-legacy");
        var store = new SessionStore(Path.Combine(profile, "Sessions"));
        var book = new ResearchBook(profile);

        var t0 = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var archived = store.Import(new Session
        {
            Title = "已归档旧会议",
            Renamed = true,
            StartedAt = t0,
            EndedAt = t0.AddMinutes(10),
            Lines = [new TranscriptLine { Id = "l1", T = 5.0, Speaker = "them", Src = "请周五前补齐压测报告。" }],
        });
        var archivedSnap = store.Snapshot(archived)!;
        var legacyQuoteKey = Evidence.Quote(archivedSnap, archivedSnap.Lines[0]).Key;

        // Legacy commitment created without QuoteLineId referencing only an archived transcript Quote.
        book.Confirm(null, "补齐压测报告", "张三", "周五", ActionState.Open, [legacyQuoteKey], DateTime.UtcNow, quoteLineId: null);
        store.SetArchived(archived, true);

        Assert.Empty(TodoCenter.CollectUnified(store, book, includeArchived: false));
        Assert.Equal(0, TodoCenter.CountPendingUnified(store, book, includeArchived: false));
        Assert.Single(TodoCenter.CollectUnified(store, book, includeArchived: true));
        Assert.Equal(1, TodoCenter.CountPendingUnified(store, book, includeArchived: true));

        // When an active meeting also exists without that quote, archived commitment remains hidden.
        var active = store.Import(new Session
        {
            Title = "未归档新会议",
            Renamed = true,
            StartedAt = t0.AddDays(1),
            EndedAt = t0.AddDays(1).AddMinutes(10),
            Lines = [new TranscriptLine { Id = "a1", T = 2.0, Speaker = "them", Src = "讨论其他议题。" }],
        });
        Assert.False(store.IsArchived(active));
        Assert.Empty(TodoCenter.CollectUnified(store, book, includeArchived: false));
        Assert.Equal(0, TodoCenter.CountPendingUnified(store, book, includeArchived: false));
    }

    [Fact]
    public void QwenWorker_IsolatesNativeFd1FromProtocolJsonStream()
    {
        var repoRoot = FindRepoRoot();
        var workerPath = Path.Combine(repoRoot, "src", "Flora.Platform.Windows", "Speech", "QwenWorker.py");
        var source = File.ReadAllText(workerPath);

        // Verify fd=1 duplication & redirection happen before heavy native imports (torch/numpy).
        var dupIdx = source.IndexOf("os.dup(1)", StringComparison.Ordinal);
        var dup2Idx = source.IndexOf("os.dup2(2, 1)", StringComparison.Ordinal);
        var torchIdx = source.IndexOf("import torch", StringComparison.Ordinal);
        Assert.True(dupIdx > 0 && dup2Idx > dupIdx && torchIdx > dup2Idx);

        // Execute the exact fd=1 isolation preamble under Python if available on this host.
        var pythonExe = FindPython();
        if (pythonExe == null) return;

        var script =
            "import json, os, sys\n" +
            "_protocol_fd = os.dup(1)\n" +
            "os.dup2(2, 1)\n" +
            "protocol = os.fdopen(_protocol_fd, 'w', encoding='utf-8', buffering=1)\n" +
            "sys.stdout = sys.stderr\n" +
            "os.write(1, b'native CUDA warning noise\\n')\n" +
            "print('python stdout noise')\n" +
            "print(json.dumps({'ready': True}), file=protocol, flush=True)\n";

        var psi = new ProcessStartInfo(pythonExe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd().Trim();
        var stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(10_000));
        Assert.Equal(0, proc.ExitCode);
        Assert.Equal("{\"ready\": true}", stdout);
        Assert.Contains("native CUDA warning noise", stderr);
        Assert.Contains("python stdout noise", stderr);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot locate Flora.sln");
    }

    private static string? FindPython()
    {
        foreach (var candidate in new[] { "python", "python3" })
        {
            try
            {
                var psi = new ProcessStartInfo(candidate)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("--version");
                using var proc = Process.Start(psi);
                if (proc != null && proc.WaitForExit(3000) && proc.ExitCode == 0)
                    return candidate;
            }
            catch { }
        }
        return null;
    }
}
