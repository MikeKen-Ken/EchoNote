using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Flora;
using Flora.Speak;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class VoiceCloneTests : IDisposable
{
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly MemoryKeyStore keyStore = new();

    public VoiceCloneTests()
    {
        AIKey.Backend = keyStore;
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
    }

    private sealed class MemoryKeyStore : IKeyStore
    {
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);
        public string? Read(string providerId) => Store.GetValueOrDefault(providerId);
        public bool Save(string providerId, string key) { Store[providerId] = key; return true; }
        public void Remove(string providerId) => Store.Remove(providerId);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    /// Streams exact byte slices on successive ReadAsync calls to deterministically reproduce odd-byte TCP splits.
    private sealed class ChunkedStream(byte[][] chunks) : Stream
    {
        private int index;
        private int offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (index < chunks.Length && offset >= chunks[index].Length)
            {
                index++;
                offset = 0;
            }
            if (index >= chunks.Length) return ValueTask.FromResult(0);
            var current = chunks[index];
            var take = Math.Min(buffer.Length, current.Length - offset);
            current.AsSpan(offset, take).CopyTo(buffer.Span);
            offset += take;
            return ValueTask.FromResult(take);
        }
    }

    /// Yields an optional initial payload, then blocks on subsequent reads until cancelled.
    private sealed class BlockingAfterChunkStream(byte[]? firstChunk) : Stream
    {
        private bool sentFirst = firstChunk == null || firstChunk.Length == 0;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sentFirst && firstChunk != null)
            {
                sentFirst = true;
                var take = Math.Min(buffer.Length, firstChunk.Length);
                firstChunk.AsSpan(0, take).CopyTo(buffer.Span);
                return take;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private static byte[] BuildWav(byte[] pcmData, (string Id, byte[] Payload)[]? extraChunks = null, uint? overrideDataSize = null)
    {
        using var body = new MemoryStream();
        using (var bw = new BinaryWriter(body, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((ushort)1); // PCM
            bw.Write((ushort)1); // mono
            bw.Write(24000);     // sample rate
            bw.Write(48000);     // byte rate
            bw.Write((ushort)2); // block align
            bw.Write((ushort)16);// bits per sample

            if (extraChunks != null)
            {
                foreach (var (id, payload) in extraChunks)
                {
                    bw.Write(Encoding.ASCII.GetBytes(id));
                    bw.Write(payload.Length);
                    bw.Write(payload);
                    if ((payload.Length & 1) != 0) bw.Write((byte)0);
                }
            }

            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(overrideDataSize ?? (uint)pcmData.Length);
            bw.Write(pcmData);
        }

        var bodyBytes = body.ToArray();
        using var riff = new MemoryStream();
        using (var rw = new BinaryWriter(riff, Encoding.ASCII, leaveOpen: true))
        {
            rw.Write(Encoding.ASCII.GetBytes("RIFF"));
            rw.Write(bodyBytes.Length);
            rw.Write(bodyBytes);
        }
        return riff.ToArray();
    }

    [Fact]
    public void ResolveCredentialsPrefersStandaloneKeyAndFallsBackToMatchingAiProvider()
    {
        var bailianAi = new AiProvider
        {
            Id = "ai-bailian-1",
            Preset = "bailian",
            Name = "阿里云百炼",
            BaseUrl = "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
            Model = "qwen-plus",
        };
        var sfAi = new AiProvider
        {
            Id = "ai-sf-1",
            Preset = "siliconflow",
            Name = "硅基流动",
            BaseUrl = "https://custom-sf.example.com/v1/",
            Model = "Qwen/Qwen3-8B",
        };
        var settings = new AppSettings
        {
            Providers = [bailianAi, sfAi],
            ActiveProviderId = bailianAi.Id,
        };
        settings.VoiceClone.Enabled = true;
        settings.VoiceClone.Provider = VoiceCloneProvider.Bailian;
        settings.VoiceClone.SetModel(VoiceCloneProvider.SiliconFlow, "IndexTeam/IndexTTS-2");
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.SiliconFlow, "speech:sf-voice-1");
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.Bailian, "qwen-vc-voice-1");
        settings.VoiceClone.SetModel(VoiceCloneProvider.MiniMax, "speech-2.8-hd");
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.MiniMax, "flora_v_mm123456");

        // No keys yet: nothing resolves and CanUseVoiceClone is false.
        Assert.Null(VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.Bailian));
        Assert.Null(VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.SiliconFlow));
        Assert.Null(VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.MiniMax));

        var aiClient = new AiClient { Provider = settings.ActiveProvider, Settings = () => settings };
        Assert.False(aiClient.CanUseVoiceClone);

        // Save AI provider keys: voice clone falls back to matching AI Preset key + BaseUrl.
        AIKey.Save(bailianAi.Id, "sk-ai-bailian-secret");
        AIKey.Save(sfAi.Id, "sk-ai-sf-secret");

        var bailianCreds = VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.Bailian);
        Assert.NotNull(bailianCreds);
        Assert.Equal("sk-ai-bailian-secret", bailianCreds!.Key);
        Assert.Equal("https://dashscope-intl.aliyuncs.com", bailianCreds.BaseUrl);
        Assert.True(bailianCreds.ReusedFromAi);

        var sfReused = VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.SiliconFlow);
        Assert.NotNull(sfReused);
        Assert.Equal("sk-ai-sf-secret", sfReused!.Key);
        Assert.Equal("https://custom-sf.example.com/v1", sfReused.BaseUrl);
        Assert.True(sfReused.ReusedFromAi);

        // MiniMax has no matching AI service and no standalone key: remains null.
        Assert.Null(VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.MiniMax));
        Assert.True(aiClient.CanUseVoiceClone);

        // Standalone key takes precedence over AI service key and uses provider default BaseUrl.
        Assert.Equal("voice-clone-siliconflow", VoiceCloneProvider.KeyId(VoiceCloneProvider.SiliconFlow));
        Assert.Equal("voice-clone-bailian", VoiceCloneProvider.KeyId(VoiceCloneProvider.Bailian));
        Assert.Equal("voice-clone-minimax", VoiceCloneProvider.KeyId(VoiceCloneProvider.MiniMax));

        AIKey.Save(VoiceCloneProvider.KeyId(VoiceCloneProvider.SiliconFlow), "sk-standalone-sf-secret");
        var sfStandalone = VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.SiliconFlow);
        Assert.NotNull(sfStandalone);
        Assert.Equal("sk-standalone-sf-secret", sfStandalone!.Key);
        Assert.Equal("https://api.siliconflow.cn/v1", sfStandalone.BaseUrl);
        Assert.False(sfStandalone.ReusedFromAi);

        // Bailian is still isolated and keeps its own fallback credentials & voice_id.
        var bailianStillReused = VoiceCloneClient.ResolveCredentials(settings, VoiceCloneProvider.Bailian);
        Assert.Equal("sk-ai-bailian-secret", bailianStillReused!.Key);
        Assert.True(bailianStillReused.ReusedFromAi);

        // Per-provider models and voice IDs are isolated and survive AppSettings serialization without leaking keys.
        var json = JsonSerializer.Serialize(settings, Json.Options);
        Assert.DoesNotContain("sk-ai-bailian-secret", json);
        Assert.DoesNotContain("sk-ai-sf-secret", json);
        Assert.DoesNotContain("sk-standalone-sf-secret", json);

        var roundTripped = JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!;
        Assert.True(roundTripped.VoiceClone.Enabled);
        Assert.Equal(VoiceCloneProvider.Bailian, roundTripped.VoiceClone.Provider);
        Assert.Equal("IndexTeam/IndexTTS-2", roundTripped.VoiceClone.ModelFor(VoiceCloneProvider.SiliconFlow));
        Assert.Equal("qwen3-tts-vc", roundTripped.VoiceClone.ModelFor(VoiceCloneProvider.Bailian));
        Assert.Equal("speech-2.8-hd", roundTripped.VoiceClone.ModelFor(VoiceCloneProvider.MiniMax));
        Assert.Equal("speech:sf-voice-1", roundTripped.VoiceClone.VoiceIdFor(VoiceCloneProvider.SiliconFlow));
        Assert.Equal("qwen-vc-voice-1", roundTripped.VoiceClone.VoiceIdFor(VoiceCloneProvider.Bailian));
        Assert.Equal("flora_v_mm123456", roundTripped.VoiceClone.VoiceIdFor(VoiceCloneProvider.MiniMax));

        // Disabling voice clone or clearing voice_id turns CanUseVoiceClone off.
        settings.VoiceClone.Enabled = false;
        Assert.False(aiClient.CanUseVoiceClone);
        settings.VoiceClone.Enabled = true;
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.Bailian, "");
        Assert.False(aiClient.CanUseVoiceClone);
    }

    [Fact]
    public async Task SiliconFlowEnrollAndStreamPcmHandlesOddByteSplit()
    {
        var seenRequests = new List<(string Method, string Url, string? Auth, string Body)>();
        byte[] expectedPcm = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0];
        // Deliberately split across odd-length chunks: 3 + 1 + 1 + 3 + 3 + 1 = 12 bytes
        byte[][] oddChunks =
        [
            [0x10, 0x20, 0x30],
            [0x40],
            [0x50],
            [0x60, 0x70, 0x80],
            [0x90, 0xA0, 0xB0],
            [0xC0],
        ];

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            var bodyText = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "";
            seenRequests.Add((req.Method.Method, req.RequestUri!.ToString(), req.Headers.Authorization?.ToString(), bodyText));

            if (req.RequestUri.AbsolutePath.EndsWith("/uploads/audio/voice", StringComparison.Ordinal))
            {
                Assert.Contains("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);
                Assert.Contains("name=\"model\"", bodyText);
                Assert.Contains("FunAudioLLM/CosyVoice2-0.5B", bodyText);
                Assert.Contains("name=\"customName\"", bodyText);
                var customNameMatch = Regex.Match(bodyText, "name=\"customName\"\\r?\\n\\r?\\n([^\\r\\n]+)");
                Assert.True(customNameMatch.Success, "customName field missing");
                Assert.Matches("^[A-Za-z0-9_-]+$", customNameMatch.Groups[1].Value.Trim());
                Assert.Contains("name=\"text\"", bodyText);
                Assert.Contains("测试朗读文本", bodyText);
                Assert.Contains("name=\"file\"", bodyText);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"uri":"speech:flora-sf:abc123"}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/audio/speech", StringComparison.Ordinal))
            {
                var json = JsonNode.Parse(bodyText)!.AsObject();
                Assert.Equal("FunAudioLLM/CosyVoice2-0.5B", json["model"]!.GetValue<string>());
                Assert.Equal("Hello team", json["input"]!.GetValue<string>());
                Assert.Equal("speech:flora-sf:abc123", json["voice"]!.GetValue<string>());
                Assert.Equal("pcm", json["response_format"]!.GetValue<string>());
                Assert.Equal(24000, json["sample_rate"]!.GetValue<int>());
                Assert.True(json["stream"]!.GetValue<bool>());
                Assert.False(json.ContainsKey("max_tokens"));
                Assert.False(json.ContainsKey("max_completion_tokens"));

                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ChunkedStream(oddChunks))
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return resp;
            }

            throw new InvalidOperationException("Unexpected URL: " + req.RequestUri);
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings();
        settings.VoiceClone.Enabled = true;
        settings.VoiceClone.Provider = VoiceCloneProvider.SiliconFlow;
        AIKey.Save(VoiceCloneProvider.KeyId(VoiceCloneProvider.SiliconFlow), "sk-sf-key");

        var ai = new AiClient { Settings = () => settings };
        ai.VoiceClone = new VoiceCloneClient(http);

        var uri = await ai.EnrollVoiceAsync(VoiceCloneProvider.SiliconFlow, [1, 2, 3, 4], "sample.wav", "测试朗读文本");
        Assert.Equal("speech:flora-sf:abc123", uri);

        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.SiliconFlow, uri);
        Assert.True(ai.CanUseVoiceClone);

        var receivedChunks = new List<byte[]>();
        await foreach (var chunk in ai.CloneSpeech("Hello team", "en"))
        {
            Assert.NotEmpty(chunk);
            Assert.Equal(0, chunk.Length % 2);
            receivedChunks.Add(chunk);
        }

        var combined = receivedChunks.SelectMany(c => c).ToArray();
        Assert.Equal(expectedPcm, combined);
        Assert.All(seenRequests, r => Assert.Equal("Bearer sk-sf-key", r.Auth));
    }

    [Fact]
    public async Task BailianEnrollAndStreamSseAndUrlWavFallback()
    {
        var mode = "sse";
        byte[] ssePcm1 = [0x01, 0x02, 0x03, 0x04];
        byte[] ssePcm2 = [0x05, 0x06, 0x07, 0x08];
        byte[] fallbackPcm = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
        var fallbackWav = BuildWav(fallbackPcm, extraChunks: [("JUNK", [9, 8, 7, 6, 5])]);

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            var bodyText = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "";

            if (url == "https://dashscope-intl.aliyuncs.com/api/v1/services/audio/tts/customization")
            {
                Assert.Equal("Bearer sk-dash-key", req.Headers.Authorization?.ToString());
                var json = JsonNode.Parse(bodyText)!.AsObject();
                Assert.Equal("qwen-voice-enrollment", json["model"]!.GetValue<string>());
                Assert.False(json.ContainsKey("max_tokens"));
                Assert.False(json.ContainsKey("max_completion_tokens"));
                var input = json["input"]!.AsObject();
                Assert.Equal("create", input["action"]!.GetValue<string>());
                Assert.Equal("qwen3-tts-vc", input["target_model"]!.GetValue<string>());
                Assert.False(string.IsNullOrWhiteSpace(input["preferred_name"]?.GetValue<string>()));
                Assert.StartsWith("data:audio/wav;base64,", input["audio"]!["data"]!.GetValue<string>());

                var respBody = mode == "voice_id_compat"
                    ? """{"output":{"voice_id":"qwen-compat-voice"}}"""
                    : """{"output":{"voice":"qwen-my-voice-001"}}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(respBody, Encoding.UTF8, "application/json")
                };
            }

            if (url == "https://dashscope-intl.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation")
            {
                Assert.Equal("Bearer sk-dash-key", req.Headers.Authorization?.ToString());
                Assert.True(req.Headers.TryGetValues("X-DashScope-SSE", out var sseVals) && sseVals.Contains("enable"));
                var json = JsonNode.Parse(bodyText)!.AsObject();
                Assert.Equal("qwen3-tts-vc", json["model"]!.GetValue<string>());
                Assert.False(json.ContainsKey("max_tokens"));
                Assert.False(json.ContainsKey("max_completion_tokens"));
                var input = json["input"]!.AsObject();
                Assert.Equal("qwen-my-voice-001", input["voice"]!.GetValue<string>());
                Assert.Equal("Japanese", input["language_type"]!.GetValue<string>());

                if (mode == "sse")
                {
                    var sse = new StringBuilder();
                    sse.AppendLine($"data: {{\"output\":{{\"audio\":{{\"data\":\"{Convert.ToBase64String(ssePcm1)}\"}}}}}}");
                    sse.AppendLine();
                    sse.AppendLine($"data: {{\"output\":{{\"audio\":{{\"data\":\"{Convert.ToBase64String(ssePcm2)}\"}}}}}}");
                    sse.AppendLine();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream")
                    };
                }

                // URL fallback mode: no output.audio.data, only output.audio.url
                var urlSse = "data: {\"output\":{\"audio\":{\"url\":\"https://oss.example.com/audio/result.wav?sig=1\"}}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(urlSse, Encoding.UTF8, "text/event-stream")
                };
            }

            if (url == "https://oss.example.com/audio/result.wav?sig=1")
            {
                // Signed OSS download must not carry DashScope's Authorization header.
                Assert.Null(req.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(fallbackWav)
                };
            }

            throw new InvalidOperationException("Unexpected URL: " + url);
        });

        using var http = new HttpClient(handler);
        var client = new VoiceCloneClient(http);

        // 1. Language mapping checks
        Assert.Equal("Chinese", VoiceCloneClient.MapDashScopeLanguage("zh-CN"));
        Assert.Equal("Chinese", VoiceCloneClient.MapDashScopeLanguage("zh-TW"));
        Assert.Equal("English", VoiceCloneClient.MapDashScopeLanguage("en"));
        Assert.Equal("Japanese", VoiceCloneClient.MapDashScopeLanguage("ja"));
        Assert.Equal("Korean", VoiceCloneClient.MapDashScopeLanguage("ko"));
        Assert.Equal("Auto", VoiceCloneClient.MapDashScopeLanguage("auto"));
        Assert.Equal("Auto", VoiceCloneClient.MapDashScopeLanguage(null));

        // 2. Enroll (output.voice and output.voice_id compatibility)
        var voice = await client.EnrollAsync(
            VoiceCloneProvider.Bailian,
            "sk-dash-key",
            "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
            "qwen3-tts-vc",
            [1, 2, 3, 4],
            "clip.wav");
        Assert.Equal("qwen-my-voice-001", voice);

        mode = "voice_id_compat";
        var compatVoice = await client.EnrollAsync(
            VoiceCloneProvider.Bailian,
            "sk-dash-key",
            "https://dashscope-intl.aliyuncs.com",
            "qwen3-tts-vc",
            [1, 2, 3, 4],
            "clip.wav");
        Assert.Equal("qwen-compat-voice", compatVoice);

        // 3. SSE streaming PCM
        mode = "sse";
        var streamed = new List<byte>();
        await foreach (var chunk in client.SynthesizeAsync(
            VoiceCloneProvider.Bailian,
            "sk-dash-key",
            "https://dashscope-intl.aliyuncs.com",
            "qwen3-tts-vc",
            "qwen-my-voice-001",
            "こんにちは",
            "ja"))
        {
            streamed.AddRange(chunk);
        }
        Assert.Equal(ssePcm1.Concat(ssePcm2).ToArray(), streamed.ToArray());

        // 4. URL WAV fallback with JUNK chunk before data
        mode = "url_fallback";
        var downloaded = new List<byte>();
        await foreach (var chunk in client.SynthesizeAsync(
            VoiceCloneProvider.Bailian,
            "sk-dash-key",
            "https://dashscope-intl.aliyuncs.com",
            "qwen3-tts-vc",
            "qwen-my-voice-001",
            "こんにちは",
            "ja"))
        {
            downloaded.AddRange(chunk);
        }
        Assert.Equal(fallbackPcm, downloaded.ToArray());

        // 5. StripWavHeader edge cases (streaming 0xFFFFFFFF data length & raw non-RIFF PCM)
        var streamingWav = BuildWav(fallbackPcm, overrideDataSize: 0xFFFFFFFF);
        Assert.Equal(fallbackPcm, VoiceCloneClient.StripWavHeader(streamingWav));
        Assert.Equal(fallbackPcm, VoiceCloneClient.StripWavHeader(fallbackPcm));
    }

    [Fact]
    public async Task MiniMaxEnrollTwoStepAndStreamDeduplicatesStatus2Tail()
    {
        var scenario = "normal";
        string? capturedVoiceId = null;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var bodyText = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "";
            Assert.Equal("Bearer sk-mm-key", req.Headers.Authorization?.ToString());

            if (path == "/v1/files/upload")
            {
                Assert.Contains("name=\"purpose\"", bodyText);
                Assert.Contains("voice_clone", bodyText);
                Assert.Contains("name=\"file\"", bodyText);

                if (scenario == "upload_biz_error")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"base_resp":{"status_code":1004,"status_msg":"invalid api key"}}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"file":{"file_id":9876543210},"base_resp":{"status_code":0,"status_msg":"success"}}""", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/v1/voice_clone")
            {
                var json = JsonNode.Parse(bodyText)!.AsObject();
                Assert.Equal(9876543210L, json["file_id"]!.GetValue<long>());
                var reqVoiceId = json["voice_id"]!.GetValue<string>();
                Assert.True(reqVoiceId.Length >= 8);
                Assert.True(char.IsLetter(reqVoiceId[0]));
                Assert.False(json.ContainsKey("max_tokens"));
                Assert.False(json.ContainsKey("max_completion_tokens"));

                if (scenario == "clone_biz_error")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"base_resp":{"status_code":2013,"status_msg":"voice sample too short"}}""", Encoding.UTF8, "application/json")
                    };
                }

                capturedVoiceId = reqVoiceId;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"base_resp":{"status_code":0,"status_msg":"success"}}""", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/v1/t2a_v2")
            {
                var json = JsonNode.Parse(bodyText)!.AsObject();
                Assert.Equal("speech-2.8-turbo", json["model"]!.GetValue<string>());
                Assert.Equal("你好世界", json["text"]!.GetValue<string>());
                Assert.True(json["stream"]!.GetValue<bool>());
                Assert.Equal("hex", json["output_format"]!.GetValue<string>());
                Assert.Equal(capturedVoiceId, json["voice_setting"]!["voice_id"]!.GetValue<string>());
                Assert.Equal(24000, json["audio_setting"]!["sample_rate"]!.GetValue<int>());
                Assert.Equal("pcm", json["audio_setting"]!["format"]!.GetValue<string>());
                Assert.Equal(1, json["audio_setting"]!["channel"]!.GetValue<int>());
                Assert.False(json.ContainsKey("max_tokens"));
                Assert.False(json.ContainsKey("max_completion_tokens"));

                if (scenario == "t2a_sse_biz_error")
                {
                    var errSse = "data: {\"base_resp\":{\"status_code\":1008,\"status_msg\":\"insufficient balance\"}}\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(errSse, Encoding.UTF8, "text/event-stream")
                    };
                }

                if (scenario == "t2a_json_biz_error")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"base_resp":{"status_code":1004,"status_msg":"login fail"}}""", Encoding.UTF8, "application/json")
                    };
                }

                if (scenario == "status2_only_fallback")
                {
                    var only2 = "data: {\"data\":{\"audio\":\"AABBCCDD\",\"status\":2},\"base_resp\":{\"status_code\":0,\"status_msg\":\"success\"}}\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(only2, Encoding.UTF8, "text/event-stream")
                    };
                }

                // Normal MiniMax stream: status 1 incremental chunks followed by status 2 containing the full duplicate audio.
                var sse = new StringBuilder();
                sse.AppendLine("data: {\"data\":{\"audio\":\"01020304\",\"status\":1},\"base_resp\":{\"status_code\":0,\"status_msg\":\"success\"}}");
                sse.AppendLine();
                sse.AppendLine("data: {\"data\":{\"audio\":\"05060708\",\"status\":1},\"base_resp\":{\"status_code\":0,\"status_msg\":\"success\"}}");
                sse.AppendLine();
                sse.AppendLine("data: {\"data\":{\"audio\":\"0102030405060708\",\"status\":2},\"base_resp\":{\"status_code\":0,\"status_msg\":\"success\"}}");
                sse.AppendLine();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream")
                };
            }

            throw new InvalidOperationException("Unexpected path: " + path);
        });

        using var http = new HttpClient(handler);
        var client = new VoiceCloneClient(http);

        // 1. Two-step enroll succeeds (even with a non-ASCII local filename) and returns generated voice_id.
        var voiceId = await client.EnrollAsync(
            VoiceCloneProvider.MiniMax,
            "sk-mm-key",
            "https://api.minimaxi.com/v1",
            "speech-2.8-turbo",
            [1, 2, 3, 4],
            "我的声音样本.wav");
        Assert.Equal(capturedVoiceId, voiceId);

        // 2. Streaming deduplicates status==2 tail packet after status==1 chunks.
        var normalAudio = new List<byte>();
        await foreach (var chunk in client.SynthesizeAsync(
            VoiceCloneProvider.MiniMax,
            "sk-mm-key",
            "https://api.minimaxi.com/v1",
            "speech-2.8-turbo",
            voiceId,
            "你好世界",
            "zh-CN"))
        {
            normalAudio.AddRange(chunk);
        }
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 }, normalAudio.ToArray());

        // 3. Fallback: when only status==2 arrives (no status==1), emit status==2 audio once.
        scenario = "status2_only_fallback";
        var fallbackAudio = new List<byte>();
        await foreach (var chunk in client.SynthesizeAsync(
            VoiceCloneProvider.MiniMax,
            "sk-mm-key",
            "https://api.minimaxi.com/v1",
            "speech-2.8-turbo",
            voiceId,
            "你好世界",
            "zh-CN"))
        {
            fallbackAudio.AddRange(chunk);
        }
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, fallbackAudio.ToArray());

        // 4. HTTP 200 business errors must throw explicitly across upload, voice_clone, SSE, and plain JSON responses.
        scenario = "upload_biz_error";
        var uploadErr = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.EnrollAsync(VoiceCloneProvider.MiniMax, "sk-mm-key", "https://api.minimaxi.com/v1", "speech-2.8-turbo", [1, 2], "a.wav"));
        Assert.Contains("1004", uploadErr.Message);

        scenario = "clone_biz_error";
        var cloneErr = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.EnrollAsync(VoiceCloneProvider.MiniMax, "sk-mm-key", "https://api.minimaxi.com/v1", "speech-2.8-turbo", [1, 2], "a.wav"));
        Assert.Contains("2013", cloneErr.Message);

        scenario = "t2a_sse_biz_error";
        var sseErr = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.SynthesizeAsync(VoiceCloneProvider.MiniMax, "sk-mm-key", "https://api.minimaxi.com/v1", "speech-2.8-turbo", voiceId, "你好世界", "zh-CN")) { }
        });
        Assert.Contains("1008", sseErr.Message);

        scenario = "t2a_json_biz_error";
        var jsonErr = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.SynthesizeAsync(VoiceCloneProvider.MiniMax, "sk-mm-key", "https://api.minimaxi.com/v1", "speech-2.8-turbo", voiceId, "你好世界", "zh-CN")) { }
        });
        Assert.Contains("1004", jsonErr.Message);
    }

    [Fact]
    public void WavEncoderWritesValid24kMonoPcm16HeaderAndClampsSamples()
    {
        float[] samples = [0f, 1.0f, -1.0f, 1.5f, -1.5f, 0.5f, -0.5f, float.NaN];
        var wav = WavEncoder.EncodePcm16Mono(samples);

        var expectedDataBytes = samples.Length * 2;
        Assert.Equal(44 + expectedDataBytes, wav.Length);

        // RIFF / WAVE / fmt / data header
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal((uint)(36 + expectedDataBytes), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(16, 4)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)));    // PCM
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));    // mono
        Assert.Equal(24000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));       // sample rate
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(28, 4)));       // byte rate
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(32, 2)));    // block align
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));   // bits per sample
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal((uint)expectedDataBytes, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));

        // PCM16 little-endian clamping checks
        var pcm = VoiceCloneClient.StripWavHeader(wav);
        Assert.Equal(wav.AsSpan(44).ToArray(), pcm);
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(0, 2)));
        Assert.Equal((short)32767, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(2, 2)));
        Assert.Equal((short)-32768, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4, 2)));
        Assert.Equal((short)32767, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(6, 2)));    // 1.5f clamped
        Assert.Equal((short)-32768, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(8, 2)));   // -1.5f clamped
        Assert.InRange(BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(10, 2)), (short)16383, (short)16384);
        Assert.InRange(BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(12, 2)), (short)-16384, (short)-16383);
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(14, 2)));       // NaN -> 0
    }

    [Fact]
    public async Task CloneSpeechRequireEnabledFalseAllowsPreviewWhenDisabled()
    {
        byte[] expectedPcm = [0x12, 0x34, 0x56, 0x78];
        var handler = new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedPcm),
            }));

        using var http = new HttpClient(handler);
        var settings = new AppSettings();
        settings.VoiceClone.Enabled = false;
        settings.VoiceClone.Provider = VoiceCloneProvider.SiliconFlow;
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.SiliconFlow, "speech:sf-preview");
        AIKey.Save(VoiceCloneProvider.KeyId(VoiceCloneProvider.SiliconFlow), "sk-sf-preview");

        var ai = new AiClient { Settings = () => settings };
        ai.VoiceClone = new VoiceCloneClient(http);

        Assert.False(ai.CanUseVoiceClone);

        // Default requireEnabled=true rejects when global toggle is off.
        var err = await Assert.ThrowsAsync<AiException>(async () =>
        {
            await foreach (var _ in ai.CloneSpeech("你好", "zh-CN")) { }
        });
        Assert.Equal(AiFailure.NoKey, err.Failure);

        // requireEnabled=false allows previewing the enrolled voice before enabling global toggle.
        var received = new List<byte>();
        await foreach (var chunk in ai.CloneSpeech("你好", "zh-CN", requireEnabled: false))
            received.AddRange(chunk);
        Assert.Equal(expectedPcm, received.ToArray());
    }

#if WINDOWS
    [Fact]
    public void VoiceSampleRecorderTracksElapsedAutoStopsAtMaxSecondsAndBuilds24kWav()
    {
        Assert.Equal(24000, VoiceSampleRecorder.SampleRate);
        Assert.Equal(3.0, VoiceSampleRecorder.MinSeconds);
        Assert.Equal(30.0, VoiceSampleRecorder.MaxSeconds);

        using var recorder = new VoiceSampleRecorder(() => null);
        var elapsedEvents = new List<double>();
        var autoStopCount = 0;
        recorder.ElapsedChanged += s => elapsedEvents.Add(s);
        recorder.AutoStopped += () => autoStopCount++;

        var tickStep250ms = (long)(Stopwatch.Frequency * 0.25);
        long clock = 1_000_000;
        recorder.BeginSimulatedRecordingForTest(clock);
        Assert.True(recorder.IsRecording);

        // Feed 15 seconds in 5-second blocks with 250ms clock increments.
        var fiveSec = new float[5 * VoiceSampleRecorder.SampleRate];
        Array.Fill(fiveSec, 0.25f);
        for (var i = 0; i < 3; i++)
        {
            clock += tickStep250ms;
            recorder.AppendResampled(fiveSec, clock);
        }
        Assert.True(recorder.IsRecording);
        Assert.Equal(15.0, recorder.ElapsedSeconds, 3);
        Assert.Equal(3, elapsedEvents.Count);
        Assert.Equal(0, autoStopCount);

        // Feed 20 more seconds (total would be 35s): must clamp at exactly 30s and auto-stop.
        var twentySec = new float[20 * VoiceSampleRecorder.SampleRate];
        Array.Fill(twentySec, -0.5f);
        clock += tickStep250ms;
        recorder.AppendResampled(twentySec, clock);

        Assert.False(recorder.IsRecording);
        Assert.Equal(VoiceSampleRecorder.MaxSeconds, recorder.ElapsedSeconds, 3);
        Assert.Equal(1, autoStopCount);
        Assert.Equal(VoiceSampleRecorder.MaxSeconds, elapsedEvents[^1], 3);

        // Extra samples after auto-stop must be ignored.
        recorder.AppendResampled(fiveSec, clock + tickStep250ms);
        Assert.Equal(1, autoStopCount);

        var (wav, seconds) = recorder.StopAndBuildWav();
        Assert.Equal(30.0, seconds, 3);
        var expectedSamples = 30 * VoiceSampleRecorder.SampleRate;
        Assert.Equal(44 + expectedSamples * 2, wav.Length);
        Assert.Equal(24000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
        Assert.Equal(expectedSamples * 2, VoiceCloneClient.StripWavHeader(wav).Length);
    }
#endif

#if WINDOWS
    [Fact]
    public void VoiceSampleRecorderIgnoresStaleCallbacksFromPreviousSession()
    {
        using var recorder = new VoiceSampleRecorder(() => null);
        var failures = new List<string>();
        recorder.Failed += msg => failures.Add(msg);

        var tickStep = (long)(Stopwatch.Frequency * 0.25);
        long clock = 1_000_000;

        // Start session 1, then rapidly start session 2 before old callbacks drain.
        var session1 = recorder.BeginSimulatedRecordingForTest(clock);
        var oneSec = new float[VoiceSampleRecorder.SampleRate];
        Array.Fill(oneSec, 0.5f);
        recorder.AppendResampled(oneSec, clock += tickStep, expectedSession: session1);
        Assert.Equal(1.0, recorder.ElapsedSeconds, 3);

        var session2 = recorder.BeginSimulatedRecordingForTest(clock);
        Assert.NotEqual(session1, session2);
        Assert.True(recorder.IsRecording);
        Assert.Equal(0.0, recorder.ElapsedSeconds, 3);

        // Stale DataAvailable packet and stale RecordingStopped error from session 1 must be ignored.
        recorder.AppendResampled(oneSec, clock += tickStep, expectedSession: session1);
        recorder.FailActiveRecording("stale mic error", expectedSession: session1);
        Assert.True(recorder.IsRecording);
        Assert.Equal(0.0, recorder.ElapsedSeconds, 3);
        Assert.Empty(failures);

        // Current session 2 accepts samples and handles its own failure normally.
        recorder.AppendResampled(oneSec, clock += tickStep, expectedSession: session2);
        Assert.Equal(1.0, recorder.ElapsedSeconds, 3);

        recorder.FailActiveRecording("active mic error", expectedSession: session2);
        Assert.False(recorder.IsRecording);
        Assert.Single(failures);
        Assert.Equal("active mic error", failures[0]);
    }
#endif

    [Fact]
    public async Task SpeakEnginePrioritizesVoiceCloneFallsBackOnFailureAndPreviewsDirectly()
    {
        var shouldFail = false;
        var cloneCalls = 0;
        byte[] pcmPayload = [0x21, 0x43, 0x65, 0x87];

        var handler = new StubHttpHandler((_, _) =>
        {
            cloneCalls++;
            if (shouldFail)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(pcmPayload),
            });
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings();
        settings.VoiceClone.Enabled = true;
        settings.VoiceClone.Provider = VoiceCloneProvider.SiliconFlow;
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.SiliconFlow, "speech:sf-speak-1");
        AIKey.Save(VoiceCloneProvider.KeyId(VoiceCloneProvider.SiliconFlow), "sk-sf-speak");

        var ai = new AiClient { Settings = () => settings };
        ai.VoiceClone = new VoiceCloneClient(http);

        var playedIntoRoom = new List<bool>();
        var playedBytes = new List<byte[]>();
        var problems = new List<string>();

        var engine = new SpeakEngine(settings, null!, new TranslationService(ai), () => null, () => ["zh-CN"], ai)
        {
            PlayStreamOverride = async (chunks, intoRoom, ct) =>
            {
                var buf = new List<byte>();
                await foreach (var c in chunks.WithCancellation(ct)) buf.AddRange(c);
                playedIntoRoom.Add(intoRoom);
                playedBytes.Add(buf.ToArray());
            },
        };
        engine.Problem += p => problems.Add(p);

        // 1. SayIntoRoom prioritizes voice clone when enabled and ready.
        await engine.SayIntoRoom("Hello room", "en", intoRoom: true);
        Assert.Equal(1, cloneCalls);
        Assert.Single(playedIntoRoom);
        Assert.True(playedIntoRoom[0]);
        Assert.Equal(pcmPayload, playedBytes[0]);
        Assert.Empty(problems);

        // 2. When voice clone fails, SayIntoRoom logs and seamlessly falls back without throwing.
        shouldFail = true;
        await engine.SayIntoRoom("Fallback line", "xx-test", intoRoom: true);
        Assert.Equal(2, cloneCalls);
        Assert.Single(playedIntoRoom); // voice clone threw before completing playback
        Assert.Single(problems);       // fell all the way through to missing Windows voice notice

        // 3. PreviewClonedVoiceAsync plays to local speakers even when global Enabled toggle is false.
        shouldFail = false;
        settings.VoiceClone.Enabled = false;
        await engine.PreviewClonedVoiceAsync("试听一下", "zh-CN");
        Assert.Equal(3, cloneCalls);
        Assert.Equal(2, playedIntoRoom.Count);
        Assert.False(playedIntoRoom[1]); // local speakers only (intoRoom: false)
        Assert.Equal(pcmPayload, playedBytes[1]);

        // 4. PreviewClonedVoiceAsync propagates failures directly (no silent fallback).
        shouldFail = true;
        var previewErr = await Assert.ThrowsAsync<AiException>(() => engine.PreviewClonedVoiceAsync("试听失败", "zh-CN"));
        Assert.Equal(AiFailure.Http, previewErr.Failure);

        // 5. PreviewClonedVoiceAsync throws explicitly when ai == null.
        var noAiEngine = new SpeakEngine(settings, null!, new TranslationService(ai), () => null, () => ["zh-CN"], ai: null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => noAiEngine.PreviewClonedVoiceAsync("试听无AI", "zh-CN"));
    }

    [Fact]
    public async Task MidStreamAndBodyTimeoutsClassifyAsTimeoutWhileCallerCancelPropagates()
    {
        byte[] initialPcm = [0x01, 0x02, 0x03, 0x04];
        var sseFirstLine = Encoding.UTF8.GetBytes(
            $"data: {{\"output\":{{\"audio\":{{\"data\":\"{Convert.ToBase64String(initialPcm)}\"}}}}}}\n\n");

        var handler = new StubHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/audio/speech", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingAfterChunkStream(initialPcm)),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return Task.FromResult(resp);
            }
            if (path.EndsWith("/multimodal-generation/generation", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingAfterChunkStream(sseFirstLine)),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(resp);
            }
            if (path.EndsWith("/uploads/audio/voice", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingAfterChunkStream(null)),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return Task.FromResult(resp);
            }
            throw new InvalidOperationException("Unexpected path: " + path);
        });

        using var http = new HttpClient(handler);
        var client = new VoiceCloneClient(http)
        {
            EnrollTimeout = TimeSpan.FromMilliseconds(80),
            SynthesizeTimeout = TimeSpan.FromMilliseconds(80),
        };

        // 1. Raw PCM stream mid-read timeout -> AiException(Timeout) after yielding initial chunk.
        var receivedBeforeTimeout = new List<byte>();
        var pcmTimeout = await Assert.ThrowsAsync<AiException>(async () =>
        {
            await foreach (var chunk in client.SynthesizeAsync(
                VoiceCloneProvider.SiliconFlow, "sk-k", "https://api.siliconflow.cn/v1",
                "FunAudioLLM/CosyVoice2-0.5B", "speech:v1", "hello"))
            {
                receivedBeforeTimeout.AddRange(chunk);
            }
        });
        Assert.Equal(AiFailure.Timeout, pcmTimeout.Failure);
        Assert.Equal(initialPcm, receivedBeforeTimeout.ToArray());

        // 2. SSE ReadLineAsync mid-stream timeout -> AiException(Timeout).
        var sseTimeout = await Assert.ThrowsAsync<AiException>(async () =>
        {
            await foreach (var _ in client.SynthesizeAsync(
                VoiceCloneProvider.Bailian, "sk-k", "https://dashscope.aliyuncs.com",
                "qwen3-tts-vc", "qwen-v1", "你好", "zh-CN")) { }
        });
        Assert.Equal(AiFailure.Timeout, sseTimeout.Failure);

        // 3. JSON body ReadAsStringAsync timeout during Enroll -> AiException(Timeout).
        var enrollTimeout = await Assert.ThrowsAsync<AiException>(() =>
            client.EnrollAsync(VoiceCloneProvider.SiliconFlow, "sk-k", "https://api.siliconflow.cn/v1",
                "FunAudioLLM/CosyVoice2-0.5B", [1, 2, 3, 4], "sample.wav", "测试"));
        Assert.Equal(AiFailure.Timeout, enrollTimeout.Failure);

        // 4. Real caller cancellation during mid-stream read propagates OperationCanceledException (not AiException).
        client.SynthesizeTimeout = TimeSpan.FromSeconds(30);
        using var callerCts = new CancellationTokenSource();
        var receivedBeforeCancel = new List<byte>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chunk in client.SynthesizeAsync(
                VoiceCloneProvider.SiliconFlow, "sk-k", "https://api.siliconflow.cn/v1",
                "FunAudioLLM/CosyVoice2-0.5B", "speech:v1", "hello", ct: callerCts.Token))
            {
                receivedBeforeCancel.AddRange(chunk);
                callerCts.Cancel();
            }
        });
        Assert.Equal(initialPcm, receivedBeforeCancel.ToArray());
    }

    [Fact]
    public async Task BailianHandlesNumericErrorCodeAndRejectsNonHttpFallbackUrl()
    {
        var enrollBody = """{"code":400,"message":"invalid reference audio"}""";
        var fallbackUrlToReturn = "file:///C:/Windows/win.ini";
        var getRequests = 0;

        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                getRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4]),
                });
            }

            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/audio/tts/customization", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(enrollBody, Encoding.UTF8, "application/json"),
                });
            }

            if (path.EndsWith("/multimodal-generation/generation", StringComparison.Ordinal))
            {
                var sse = $"data: {{\"output\":{{\"audio\":{{\"url\":\"{fallbackUrlToReturn}\"}}}}}}\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                });
            }

            throw new InvalidOperationException("Unexpected request: " + req.RequestUri);
        });

        using var http = new HttpClient(handler);
        var client = new VoiceCloneClient(http);

        // 1. Numeric DashScope error code extracts cleanly without JsonElement type mismatch.
        var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.EnrollAsync(VoiceCloneProvider.Bailian, "sk-dash", "https://dashscope.aliyuncs.com",
                "qwen3-tts-vc", [1, 2, 3, 4], "clip.wav"));
        Assert.Contains("百炼语音接口错误 (400): invalid reference audio", err.Message);

        // 2. Numeric code accompanied by output payload succeeds normally.
        enrollBody = """{"code":200,"output":{"voice":"qwen-numeric-ok"}}""";
        var voiceId = await client.EnrollAsync(VoiceCloneProvider.Bailian, "sk-dash", "https://dashscope.aliyuncs.com",
            "qwen3-tts-vc", [1, 2, 3, 4], "clip.wav");
        Assert.Equal("qwen-numeric-ok", voiceId);

        // 3. Non-HTTP/HTTPS fallback URLs are rejected with AiFailure.Parse before issuing any GET request.
        foreach (var badUrl in new[] { "file:///C:/Windows/win.ini", "ftp://example.com/audio.wav", "/relative/audio.wav", "javascript:alert(1)" })
        {
            fallbackUrlToReturn = badUrl;
            var parseErr = await Assert.ThrowsAsync<AiException>(async () =>
            {
                await foreach (var _ in client.SynthesizeAsync(
                    VoiceCloneProvider.Bailian, "sk-dash", "https://dashscope.aliyuncs.com",
                    "qwen3-tts-vc", "qwen-numeric-ok", "你好", "zh-CN")) { }
            });
            Assert.Equal(AiFailure.Parse, parseErr.Failure);
        }
        Assert.Equal(0, getRequests);
    }

    [Fact]
    public async Task SpeakEngineMonitorGuardTracksPlaybackAndDrainTailOnlyWhenMonitoring()
    {
        var settings = new AppSettings { SpeakMonitor = true };
        settings.VoiceClone.Enabled = true;
        settings.VoiceClone.Provider = VoiceCloneProvider.SiliconFlow;
        settings.VoiceClone.SetVoiceId(VoiceCloneProvider.SiliconFlow, "speech:me:1");
        AIKey.Save(VoiceCloneProvider.KeyId(VoiceCloneProvider.SiliconFlow), "sk-sf-monitor");

        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3, 4]),
        })));
        var ai = new AiClient { Settings = () => settings, VoiceClone = new VoiceCloneClient(http) };
        var speak = new SpeakEngine(settings, null!, new TranslationService(ai), () => "ja", () => ["zh-CN"], ai);

        bool? duringMonitored = null;
        speak.PlayStreamOverride = async (chunks, intoRoom, ct) =>
        {
            duringMonitored = speak.IsMonitoringPlayback;
            await foreach (var _ in chunks.WithCancellation(ct)) { }
        };

        Assert.False(speak.IsMonitoringPlayback);
        await speak.SayIntoRoom("こんにちは", "ja", intoRoom: true);
        Assert.True(duringMonitored);
        Assert.True(speak.IsMonitoringPlayback); // Drain tail remains active right after playback finishes

        await Task.Delay(550);
        Assert.False(speak.IsMonitoringPlayback);

        // When SpeakMonitor is off and playing only into VB-CABLE (intoRoom: true), local loopback must NOT be muted.
        settings.SpeakMonitor = false;
        bool? duringCableOnly = null;
        speak.PlayStreamOverride = async (chunks, intoRoom, ct) =>
        {
            duringCableOnly = speak.IsMonitoringPlayback;
            await foreach (var _ in chunks.WithCancellation(ct)) { }
        };
        await speak.SayIntoRoom("こんにちは", "ja", intoRoom: true);
        Assert.False(duringCableOnly);
        Assert.False(speak.IsMonitoringPlayback);
    }

    [Fact]
    public void BailianIncludesMiniMax28ModelsAndIsolatesVoiceSlots()
    {
        var bailian = VoiceCloneProvider.Find(VoiceCloneProvider.Bailian);
        Assert.Contains("qwen3-tts-vc", bailian.Models);
        Assert.Contains("MiniMax/speech-2.8-turbo", bailian.Models);
        Assert.Contains("MiniMax/speech-2.8-hd", bailian.Models);

        var vc = new VoiceCloneSettings { Provider = VoiceCloneProvider.Bailian };
        vc.SetModel(VoiceCloneProvider.Bailian, "qwen3-tts-vc");
        vc.SetVoiceId(VoiceCloneProvider.Bailian, "qwen-voice-01");
        Assert.Equal("qwen-voice-01", vc.VoiceIdFor(VoiceCloneProvider.Bailian));

        vc.SetModel(VoiceCloneProvider.Bailian, "MiniMax/speech-2.8-turbo");
        Assert.Null(vc.VoiceIdFor(VoiceCloneProvider.Bailian));
        vc.SetVoiceId(VoiceCloneProvider.Bailian, "minimax-voice-02");
        Assert.Equal("minimax-voice-02", vc.VoiceIdFor(VoiceCloneProvider.Bailian));

        // Switching between turbo and hd shares the Bailian MiniMax voice slot, while Qwen stays isolated.
        vc.SetModel(VoiceCloneProvider.Bailian, "MiniMax/speech-2.8-hd");
        Assert.Equal("minimax-voice-02", vc.VoiceIdFor(VoiceCloneProvider.Bailian));

        vc.SetModel(VoiceCloneProvider.Bailian, "qwen3-tts-vc");
        Assert.Equal("qwen-voice-01", vc.VoiceIdFor(VoiceCloneProvider.Bailian));
    }

    [Fact]
    public async Task BailianMiniMaxEnrollAndSynthesizeFollowDashScopeProtocol()
    {
        var calls = new List<(HttpMethod Method, string Url, bool HasAuth, bool HasOssResolve, bool HasSse)>();
        string? cloneAudioUrl = null;
        string? cloneModel = null;
        string? synthModel = null;
        string? synthVoiceId = null;

        using var http = new HttpClient(new StubHttpHandler(async (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var hasAuth = req.Headers.Authorization != null;
            var hasOssResolve = req.Headers.TryGetValues("X-DashScope-OssResourceResolve", out var ossVals)
                && ossVals.Contains("enable");
            var hasSse = req.Headers.TryGetValues("X-DashScope-SSE", out var sseVals)
                && sseVals.Contains("enable");
            calls.Add((req.Method, url, hasAuth, hasOssResolve, hasSse));

            if (req.Method == HttpMethod.Get && url.Contains("/api/v1/uploads?action=getPolicy"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "data": {
                        "upload_host": "https://dashscope-temp.oss-cn-beijing.aliyuncs.com",
                        "upload_dir": "dashscope-instant/testdir",
                        "oss_access_key_id": "LTAI-test",
                        "policy": "cG9saWN5",
                        "signature": "sig123",
                        "x_oss_object_acl": "private",
                        "x_oss_forbid_overwrite": "true"
                      }
                    }
                    """, Encoding.UTF8, "application/json"),
                };
            }

            if (req.Method == HttpMethod.Post && url.StartsWith("https://dashscope-temp.oss-cn-beijing.aliyuncs.com"))
            {
                Assert.False(hasAuth);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            var bodyText = await req.Content!.ReadAsStringAsync();
            var json = JsonNode.Parse(bodyText)!;
            var action = json["input"]?["action"]?.GetValue<string>();
            if (action == "voice_clone")
            {
                cloneModel = json["model"]?.GetValue<string>();
                cloneAudioUrl = json["input"]?["audio_url"]?.GetValue<string>();
                var requestedVoiceId = json["input"]?["voice_id"]?.GetValue<string>();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""
                    {
                      "output": {
                        "base_resp": { "status_code": 0, "status_msg": "success" },
                        "voice_id": "{{requestedVoiceId}}"
                      }
                    }
                    """, Encoding.UTF8, "application/json"),
                };
            }

            synthModel = json["model"]?.GetValue<string>();
            synthVoiceId = json["input"]?["voice_setting"]?["voice_id"]?.GetValue<string>();
            var sse = "data: {\"output\":{\"base_resp\":{\"status_code\":0},\"data\":{\"status\":1,\"audio\":\"01020304\"}}}\n\n"
                + "data: {\"output\":{\"base_resp\":{\"status_code\":0},\"data\":{\"status\":2,\"audio\":\"01020304\"}}}\n\n";
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
            return resp;
        }));

        var client = new VoiceCloneClient(http);
        var voiceId = await client.EnrollAsync(
            VoiceCloneProvider.Bailian,
            "sk-dash-test",
            "https://dashscope.aliyuncs.com",
            "MiniMax/speech-2.8-turbo",
            BuildWav([1, 2, 3, 4]),
            "ref.wav");

        Assert.StartsWith("flora_v_", voiceId);
        Assert.Equal("MiniMax/speech-2.8-turbo", cloneModel);
        Assert.Equal("oss://dashscope-instant/testdir/ref.wav", cloneAudioUrl);
        Assert.Contains(calls, c => c.Url.Contains("/multimodal-generation/generation") && c.HasOssResolve && c.HasAuth);

        var pcm = new List<byte>();
        await foreach (var chunk in client.SynthesizeAsync(
            VoiceCloneProvider.Bailian,
            "sk-dash-test",
            "https://dashscope.aliyuncs.com",
            "MiniMax/speech-2.8-hd",
            voiceId,
            "你好百炼"))
        {
            pcm.AddRange(chunk);
        }

        Assert.Equal("MiniMax/speech-2.8-hd", synthModel);
        Assert.Equal(voiceId, synthVoiceId);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, pcm.ToArray());
        Assert.Contains(calls, c => c.Url.Contains("/multimodal-generation/generation") && c.HasSse && c.HasAuth);
    }
}
