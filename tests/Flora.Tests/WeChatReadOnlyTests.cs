namespace Flora.Tests;

public sealed class WeChatReadOnlyTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wechat-readonly-");
    public void Dispose() => root.Delete(true);

    [Fact]
    public void NoExporterOrCommandBridgeShipsInCore()
    {
        var core = typeof(WeChatFolder).Assembly;
        Assert.DoesNotContain("Flora.WeChatWorker.py", core.GetManifestResourceNames());
        Assert.Null(core.GetType("Flora.WeChatWorker"));
        Assert.Null(core.GetType("Flora.WeChatDelta"));
    }

    [Fact]
    public void RefreshNeverUsesLegacyBindingOrModifiesExports()
    {
        var profile = root.CreateSubdirectory("profile").FullName;
        var legacy = Path.Combine(profile, "wechat-worker.json");
        File.WriteAllText(legacy, "obsolete");
        var export = root.CreateSubdirectory("export").FullName;
        var path = Path.Combine(export, "chat_full_parsed.json");
        const string original = """{"chat_name":"Plan","messages":[{"server_id":1,"content":"before"}]}""";
        File.WriteAllText(path, original);
        new WeChatPreference(profile).Save(export);
        var first = WeChatFolder.Scan(new WeChatPreference(profile).Load()!);
        var delta = Directory.CreateDirectory(Path.Combine(export, "delta_001")).FullName;
        const string added = """{"chat_name":"Plan","messages":[{"server_id":1,"content":"before"},{"server_id":2,"content":"after"}]}""";
        var extra = Path.Combine(delta, "chat_delta_parsed.json");
        File.WriteAllText(extra, added);
        var next = WeChatFolder.Scan(export, first);
        Assert.Equal(2, next.Messages.Count);
        Assert.Single(next.Messages, m => m.Text == "after");
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(added, File.ReadAllText(extra));
        Assert.Equal(2, Directory.GetFiles(export, "*", SearchOption.AllDirectories).Length);
        new WeChatPreference(profile).Save(null);
        Assert.Null(new WeChatPreference(profile).Load());
        Assert.Equal("obsolete", File.ReadAllText(legacy));
    }

    [Fact]
    public async Task OnlyOpenThePinnedGuiWithNoArgumentsEvenWithOldProtocolMarker()
    {
        var file = Path.Combine(root.FullName, WeChatTool.ProgramName);
        File.WriteAllText(file, "synthetic");
        var tool = new WeChatTool(root.FullName);
        Assert.Null(tool.LaunchInfo());
        await tool.BindAsync(file, default);
        File.WriteAllText(file + ".echonote-delta-v1", "ignored");
        var launch = new WeChatTool(root.FullName).LaunchInfo();
        Assert.NotNull(launch);
        Assert.Equal(file, launch.FileName);
        Assert.Equal(root.FullName, launch.WorkingDirectory);
        Assert.False(launch.UseShellExecute);
        Assert.Empty(launch.Arguments);
        Assert.Empty(launch.ArgumentList);
        File.AppendAllText(file, "updated");
        Assert.Null(tool.LaunchInfo());
        await tool.BindAsync(file, default);
        Assert.NotNull(tool.LaunchInfo());
        File.Delete(file);
        Assert.Null(tool.LaunchInfo());
    }

    [Fact]
    public async Task InvalidChoiceCannotReplaceWorkingAssociationAndUnlinkKeepsFolder()
    {
        var file = Path.Combine(root.FullName, WeChatTool.ProgramName);
        File.WriteAllText(file, "sample");
        var pref = new WeChatPreference(root.FullName);
        pref.Save(root.FullName);
        var tool = new WeChatTool(root.FullName);
        await tool.BindAsync(file, default);
        var wrong = Path.Combine(root.FullName, "another.exe");
        File.WriteAllText(wrong, "another");
        await Assert.ThrowsAsync<IOException>(() => tool.BindAsync(wrong, default));
        Assert.Equal(file, tool.LaunchInfo()!.FileName);
        using var closed = new CancellationTokenSource();
        closed.Cancel();
        var other = Path.Combine(root.CreateSubdirectory("other").FullName, WeChatTool.ProgramName);
        File.WriteAllText(other, "replacement");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.BindAsync(other, closed.Token));
        Assert.Equal(file, tool.LaunchInfo()!.FileName);
        tool.Unbind();
        Assert.Null(new WeChatTool(root.FullName).LaunchInfo());
        Assert.Equal(root.FullName, pref.Load());
    }
}
