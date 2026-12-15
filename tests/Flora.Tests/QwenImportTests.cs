#if WINDOWS
using System.Text.Json;
using Flora.Speech;

namespace Flora.Tests;

public sealed class QwenImportTests : IDisposable
{
    private readonly DirectoryInfo test = Directory.CreateTempSubdirectory("EchoNote-Qwen-");
    public void Dispose() => test.Delete(recursive: true);

    [Fact]
    public void ImportOnlyCannotReplaceLiveOrDownloadableModels()
    {
        Assert.DoesNotContain(AsrModels.All, m => m.Model == AsrModel.Qwen3Import);
        Assert.Equal("qwen3_asr_1_7b_gpu", AsrModels.IdOf(AsrModel.Qwen3Import));
        Assert.Throws<NotSupportedException>(() => ModelStore.AsrFilesOf(AsrModel.Qwen3Import));
        Assert.Throws<NotSupportedException>(() => ModelStore.FilesFor(AsrModel.Qwen3Import));
        Assert.Throws<NotSupportedException>(() => new Recognizer(new ModelStore(test.FullName), model: AsrModel.Qwen3Import));
        Assert.Equal(AsrModel.SenseVoice, AsrModels.Parse("sensevoice"));
        Assert.Equal(AsrModel.WhisperSmall, AsrModels.Parse("whisper-small"));
    }

    private string Runtime(string name)
    {
        string root = test.CreateSubdirectory(name).FullName;
        Directory.CreateDirectory(Path.Combine(root, "models", "Qwen3-ASR-1.7B"));
        var scripts = Directory.CreateDirectory(Path.Combine(root, ".venv", "Scripts"));
        File.WriteAllText(Path.Combine(scripts.FullName, "python.exe"), "not executable");
        return root;
    }

    [Fact]
    public async Task ResolvesWithoutWritesAndRejectsMismatchedFilesBeforeLaunching()
    {
        var dir = Runtime("模型 引擎");
        var other = Runtime("other");
        var file = Path.Combine(test.FullName, "settings.json");
        var json = JsonSerializer.Serialize(new { asr_model = "qwen3_asr_1_7b_gpu", gpu_engine_dir = dir });
        File.WriteAllText(file, json);
        var install = QwenInstallation.Resolve(test.FullName, null);
        Assert.StartsWith(dir, install.Weights);
        Assert.StartsWith(other, QwenInstallation.Resolve(test.FullName, other).Python);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install.VerifyAsync(new CancellationToken(true)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => install.VerifyAsync(default));
        Assert.DoesNotContain(dir, error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(install.Weights));
        Assert.Equal(json, File.ReadAllText(file));
    }

    [Fact]
    public void WrongModelMissingInstallOrNonLocalPathCannotStart()
    {
        var runtime = Runtime("gpu-engine");
        Assert.StartsWith(runtime, QwenInstallation.Resolve(test.FullName, null).Python);
        Assert.Throws<InvalidDataException>(() => QwenInstallation.Resolve(test.FullName, "relative"));
        Assert.Throws<InvalidDataException>(() => QwenInstallation.Resolve(test.FullName, @"\\server\dir"));
        Assert.Throws<FileNotFoundException>(() => QwenInstallation.Resolve(test.FullName, test.FullName));
        File.WriteAllText(Path.Combine(test.FullName, "settings.json"), """{"asr_model":"sensevoice"}""");
        Assert.Throws<InvalidDataException>(() => QwenInstallation.Resolve(test.FullName, runtime));
    }

    [Fact]
    public void ProcessIsPrivateOfflineAndUsesEmbeddedCode()
    {
        var info = QwenWorker.StartInfo(new("python.exe", "model with spaces"));
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow && info.RedirectStandardOutput && info.RedirectStandardInput && info.RedirectStandardError);
        Assert.Contains("-I", info.ArgumentList);
        Assert.Contains("-B", info.ArgumentList);
        Assert.Equal("model with spaces", info.ArgumentList.Last());
        Assert.Contains("Qwen3ASRModel", info.ArgumentList[^2]);
        Assert.Equal("1", info.Environment["HF_HUB_OFFLINE"]);
        Assert.Equal("1", info.Environment["TRANSFORMERS_OFFLINE"]);
        Assert.DoesNotContain("PYTHONPATH", info.Environment.Keys);
        Assert.DoesNotContain("OPENAI_API_KEY", info.Environment.Keys);
    }

    [Fact]
    public void RepliesPreserveWordsAndLanguage()
    {
        Assert.Empty(QwenWorker.Decode("""{"ready":true}""", 0).Text);
        var r = QwenWorker.Decode("""{"id":3,"text":" 今天开会。 ","language":"Chinese"}""", 3);
        Assert.Equal("今天开会。", r.Text);
        Assert.Equal("zh-CN", r.Lang);
        Assert.Equal("en", QwenWorker.Decode("""{"id":1,"text":"Today","language":"English"}""", 1).Lang);
    }

    [Theory]
    [InlineData("Ukrainian", "Привіт", "uk")]
    [InlineData("Dutch", "Goedemorgen", "nl")]
    [InlineData("Indonesian", "Halo", "id")]
    public void ExplicitLanguageWinsOverScriptGuess(string language, string text, string expected)
    {
        Assert.Equal(expected, QwenWorker.Decode(JsonSerializer.Serialize(new { id = 1, text, language }), 1).Lang);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"id":"1","text":"secret"}""")]
    [InlineData("""{"id":1,"text":"secret","language":12}""")]
    [InlineData("""{"error":false}""")]
    public void WrongJsonTypesUseSafeLocalizedFailure(string input)
    {
        var error = Assert.Throws<InvalidOperationException>(() => QwenWorker.Decode(input, 1));
        Assert.Equal(Flora.Localization.L.T("本地 Qwen 转写失败，未切换到其他模型。"), error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"id":2,"text":"do-not-log"}""")]
    [InlineData("""{"ready":true}""")]
    [InlineData("""{"id":1,"text":null}""")]
    [InlineData("""{"error":"do-not-log"}""")]
    [InlineData("""{"error":"memory"}""")]
    [InlineData("""{"error":"cuda"}""")]
    public void NoFallbackOrRawDiagnostics(string? line)
    {
        var failure = Assert.ThrowsAny<InvalidOperationException>(() => QwenWorker.Decode(line, 1));
        Assert.Equal(line == """{"error":"memory"}""", failure is GpuBusyException);
        Assert.DoesNotContain("do-not-log", failure.ToString());
    }

    [Fact]
    public async Task PreCancelledImportNeverStartsOrCreatesAnArchive()
    {
        var audio = Path.Combine(test.FullName, "sample.wav");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QwenImport.Recognize(
            audio, new ModelStore(test.FullName), null, new CancellationToken(true), audio));
        Assert.Empty(test.EnumerateFileSystemInfos());
    }
}
#endif
