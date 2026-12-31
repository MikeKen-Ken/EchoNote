using System.Net;
using System.Text.Json.Nodes;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class CoachProviderTests : IDisposable
{
    private readonly IKeyStore? original = AIKey.Backend;
    private readonly AiProvider service = ProviderPreset.Find("openai").Create();

    public CoachProviderTests()
    {
        AIKey.Backend = new Keys();
        service.BaseUrl = "https://example.invalid/v1";
        service.Model = "gpt-6.1-terra";
        Assert.True(AIKey.Save(service.Id, "synthetic"));
    }

    public void Dispose() => AIKey.Backend = original;

    private sealed class Keys : IKeyStore
    {
        private readonly Dictionary<string, string> values = [];
        public string? Read(string providerId) => values.GetValueOrDefault(providerId);
        public bool Save(string providerId, string key) { values[providerId] = key; return true; }
        public void Remove(string providerId) => values.Remove(providerId);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpStatusCode>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var status = await respond(request);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""")
            };
        }
    }

    [Fact]
    public void OpenAiPresetDefaultsToLuna6()
    {
        var preset = ProviderPreset.Find("openai");
        Assert.Equal("gpt-6-luna", preset.Create().Model);
        Assert.Equal("gpt-6-luna", preset.Models[0]);
        Assert.Equal("gpt-6-luna", preset.SuggestedModels[0]);
        Assert.Contains("gpt-6.3-astra", preset.SuggestedModels);
        Assert.Contains("gpt-6.2-sol", preset.SuggestedModels);
        Assert.Contains("gpt-6.2-astra", preset.SuggestedModels);
        Assert.Contains("gpt-6.1-terra", preset.SuggestedModels);
        Assert.Equal(preset.SuggestedModels.Count, preset.SuggestedModels.Distinct().Count());
    }

    [Theory]
    [InlineData("openai", "gpt-6.1-terra", "none")]
    [InlineData("openai", "gpt-6.1-terra-2026-10-30", "none")]
    [InlineData("openai", "gpt-6-luna", "none")]
    [InlineData("openai", "gpt-6-luna-2026-11-01", "none")]
    [InlineData("openai", "gpt-6-luna-2026-13-45", null)]
    [InlineData("openai", "gpt-6.3-astra-preview", null)]
    [InlineData("openai", "gpt-6.1-terra-preview", null)]
    [InlineData("openai", "gpt-4o", null)]
    [InlineData("custom", "gpt-6.3-astra", "medium")]
    [InlineData("custom", "gpt-6.1-terra", "none")]
    [InlineData("custom", "my-custom-model", null)]
    [InlineData("bailian", "qwen-flash", null)]
    public async Task UsesOnlyPresetCompatibleParameters(string preset, string model, string? expectedReasoning)
    {
        service.Preset = preset;
        service.Model = model;
        JsonNode? body = null;
        using var http = new HttpClient(new Handler(async request =>
        {
            Assert.Equal("/v1/chat/completions", request.RequestUri!.AbsolutePath);
            body = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
            return HttpStatusCode.OK;
        }));
        var client = new AiClient(http) { Provider = () => service };
        Assert.Equal("ok", await client.Chat("context", "JSON", AiClient.Priority.Notes, json: true,
            maxTokens: 10, approvedTarget: AiClient.TargetId(service)));
        Assert.Equal(model, body!["model"]!.GetValue<string>());
        Assert.Equal("json_object", body["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal("system", body["messages"]![0]!["role"]!.GetValue<string>());
        Assert.Equal(expectedReasoning, body["reasoning_effort"]?.GetValue<string>());
        Assert.Equal(expectedReasoning != null, body["temperature"] == null);
        Assert.False(body.AsObject().ContainsKey("max_tokens"));
        Assert.False(body.AsObject().ContainsKey("max_completion_tokens"));
        if (preset == "bailian") Assert.False(body["enable_thinking"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ServiceCheckAndImageUseTheSameOptions()
    {
        var bodies = new List<JsonNode>();
        using var http = new HttpClient(new Handler(async request =>
        {
            bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync())!);
            return HttpStatusCode.OK;
        }));
        var client = new AiClient(http) { Provider = () => service };
        await client.Check();
        Assert.Equal("ok", await client.DescribeImageAsync([1]));
        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, body =>
        {
            Assert.Equal("none", body["reasoning_effort"]!.GetValue<string>());
            Assert.Null(body["temperature"]);
            Assert.Null(body["max_tokens"]);
            Assert.Null(body["max_completion_tokens"]);
        });
    }

    [Theory]
    [InlineData("service")]
    [InlineData("key")]
    [InlineData("cancel")]
    public async Task ApprovalRecheckedAfterWaitingForASlot(string change)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var http = new HttpClient(new Handler(async _ =>
        {
            if (Interlocked.Increment(ref calls) == AiClient.MaxInFlight) full.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return HttpStatusCode.OK;
        }));
        var client = new AiClient(http) { Provider = () => service };
        using var cts = new CancellationTokenSource();
        var running = Enumerable.Range(0, AiClient.MaxInFlight)
            .Select(_ => client.Chat("a", "b", AiClient.Priority.Translate)).ToArray();
        try
        {
            await full.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var queued = client.Chat("context", "JSON", AiClient.Priority.Notes, ct: cts.Token,
                approvedTarget: AiClient.TargetId(service));
            Assert.Equal(1, client.Queued);
            if (change == "service") service.BaseUrl = "https://other.invalid/v1";
            if (change == "key") AIKey.Save(service.Id, "replacement");
            if (change == "cancel") cts.Cancel();
            release.TrySetResult();
            if (change == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            else Assert.Equal(AiFailure.NoKey, (await Assert.ThrowsAsync<AiException>(() => queued)).Failure);
            Assert.Equal(AiClient.MaxInFlight, calls);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(running);
        }
    }

    [Fact]
    public async Task RetryNeverSendsAfterModelChange()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(_ => Task.FromResult(
            ++calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)));
        var client = new AiClient(http) { Provider = () => service };
        var pending = client.Chat("context", "JSON", AiClient.Priority.Notes, approvedTarget: AiClient.TargetId(service));
        Assert.Equal(1, calls);
        service.Model = "gpt-6-luna";
        Assert.Equal(AiFailure.NoKey, (await Assert.ThrowsAsync<AiException>(() => pending)).Failure);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OldRejectionDoesNotInvalidateCurrentService()
    {
        using var http = new HttpClient(new Handler(_ =>
        {
            service.Model = "gpt-6-luna";
            return Task.FromResult(HttpStatusCode.Unauthorized);
        }));
        var client = new AiClient(http) { Provider = () => service };
        var error = await Assert.ThrowsAsync<AiException>(() =>
            client.Chat("context", "JSON", AiClient.Priority.Notes, approvedTarget: AiClient.TargetId(service)));
        Assert.Equal(AiFailure.NoKey, error.Failure);
        Assert.NotEqual(AiClient.KeyState.Invalid, client.State);
    }
}
