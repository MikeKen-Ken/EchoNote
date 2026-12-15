using Flora.Speech;

namespace Flora.Tests;

public class ModelStoreTests
{
    [Fact]
    public void OrderUrlsPutsChinaMirrorFirstWhenEnabledAndOfficialFirstWhenDisabled()
    {
        foreach (var file in ModelStore.Files)
        {
            var cnFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: true);
            Assert.Equal(file.Urls.Length, cnFirst.Length);
            Assert.True(ModelStore.IsChinaMirrorUrl(cnFirst[0]), $"Expected China mirror first for {file.RelativePath}, got {cnFirst[0]}");
            Assert.False(ModelStore.IsChinaMirrorUrl(cnFirst[^1]), $"Expected official fallback last for {file.RelativePath}, got {cnFirst[^1]}");

            var officialFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: false);
            Assert.Equal(file.Urls.Length, officialFirst.Length);
            Assert.False(ModelStore.IsChinaMirrorUrl(officialFirst[0]), $"Expected official host first for {file.RelativePath}, got {officialFirst[0]}");
            Assert.True(ModelStore.IsChinaMirrorUrl(officialFirst[^1]), $"Expected China mirror fallback last for {file.RelativePath}, got {officialFirst[^1]}");
        }
    }

    [Fact]
    public void WhisperModelsIncludeSharedModelsAndChinaMirrors()
    {
        foreach (var (model, prefix, files) in new[]
        {
            (AsrModel.WhisperBase, "whisper-base/", ModelStore.WhisperBaseFiles),
            (AsrModel.WhisperSmall, "whisper-small/", ModelStore.WhisperSmallFiles),
        })
        {
            var all = ModelStore.FilesFor(model);
            Assert.Equal(3, files.Length);
            Assert.All(files, f => Assert.StartsWith(prefix, f.RelativePath));
            Assert.Contains(all, f => f.RelativePath == "silero_vad.onnx");
            Assert.DoesNotContain(all, f => f.RelativePath.StartsWith("sense-voice/"));
            foreach (var file in files)
            {
                Assert.Equal(64, file.Sha256.Length);
                var cnFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: true);
                Assert.True(ModelStore.IsChinaMirrorUrl(cnFirst[0]));
            }
        }
    }

    [Fact]
    public void DeleteAsrRemovesOnlyTargetEngineFilesAndKeepsSharedModels()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "flora-model-del-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ModelStore(tmp);
            Directory.CreateDirectory(Path.GetDirectoryName(store.WhisperBaseEncoder)!);
            Directory.CreateDirectory(Path.GetDirectoryName(store.Vad)!);
            File.WriteAllText(store.WhisperBaseEncoder, "enc");
            File.WriteAllText(store.WhisperBaseEncoder + ".ok", "hash");
            File.WriteAllText(store.Vad, "vad");
            File.WriteAllText(store.Vad + ".ok", "hash");

            store.DeleteAsr(AsrModel.WhisperBase);

            Assert.False(File.Exists(store.WhisperBaseEncoder));
            Assert.False(File.Exists(store.WhisperBaseEncoder + ".ok"));
            Assert.True(File.Exists(store.Vad));
            Assert.True(File.Exists(store.Vad + ".ok"));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Theory]
    [InlineData(null, "Привет, как дела?", true, "ru")]
    [InlineData("de", "Alles hat ein Ende.", true, "de")]
    [InlineData("en", "Hello everyone", true, "en")]
    [InlineData(null, "مرحبا بالعالم", true, "ar")]
    [InlineData(null, "สวัสดีครับ", true, "th")]
    [InlineData(null, "Bonjour, ça va très bien!", true, "auto")]
    [InlineData(null, "Alles hat ein Ende, nur die Wurst hat zwei.", true, "auto")]
    [InlineData(null, "Hello everyone", false, "en")]
    public void MultilingualLanguageDetectionHandlesSmallLanguages(string? tag, string text, bool multilingual, string expected) =>
        Assert.Equal(expected, Languages.FromRecognizer(tag, text, multilingual));

    [Theory]
    [InlineData("auto", "")]
    [InlineData("zh-CN", "zh")]
    [InlineData("zh-TW", "zh")]
    [InlineData("ru", "ru")]
    [InlineData("de", "de")]
    public void WhisperLanguageCodeNormalizesRegionalTags(string input, string expected) =>
        Assert.Equal(expected, Recognizer.WhisperLanguageCode(input));

    [Fact]
    public void LooksTranslatedChecksRussianScript()
    {
        Assert.True(TranslationService.LooksTranslated("Hello world", "Привет мир", "ru"));
        Assert.False(TranslationService.LooksTranslated("Hello world", "Hello there", "ru"));
    }
}
