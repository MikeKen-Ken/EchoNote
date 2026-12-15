using System.Net;
using System.Text;
using Flora.Localization;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class AiClientHttpTests : IDisposable
{
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly string originalLang = L.Language;
    private readonly InMemoryKeyStore keyStore = new();

    public AiClientHttpTests()
    {
        AIKey.Backend = keyStore;
        L.SetLanguage("zh-CN");
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        L.SetLanguage(originalLang);
    }

    private AiProvider MakeCustomProvider(string id = "custom-test")
    {
        var p = new AiProvider
        {
            Id = id,
            Preset = "custom",
            Name = "自定义中转",
            BaseUrl = "https://relay.example.com/v1",
            Model = "qwen3.8-flash",
        };
        AIKey.Save(p.Id, "sk-test-1234567890");
        return p;
    }

    [Fact]
    public async Task DefaultHttpClient_AlwaysSendsFloraUserAgent_OnCheckAndListModels()
    {
        var seenUserAgents = new List<string>();
        var handler = new StubHandler(req =>
        {
            seenUserAgents.Add(req.Headers.UserAgent.ToString());
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"qwen3.8-flash"}]}""");
            }
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""");
        });

        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider();
        var client = new AiClient(http) { Provider = () => provider };

        var models = await AiClient.ListModels(provider, http);
        await client.Check();

        Assert.Single(models);
        Assert.Equal(AiClient.KeyState.Ok, client.State);
        Assert.Equal(2, seenUserAgents.Count);
        Assert.All(seenUserAgents, ua =>
        {
            Assert.False(string.IsNullOrWhiteSpace(ua));
            Assert.StartsWith("Flora/", ua, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Check_On401Unauthorized_MarksKeyInvalid()
    {
        var handler = new StubHandler(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API key"}}"""));
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-401");
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Invalid, client.State);
        Assert.Null(client.CheckError);
    }

    [Fact]
    public async Task Check_On403ForbiddenWithJsonMessage_MarksUnreachableAndSurfacesServerMessage()
    {
        var handler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.Forbidden,
            """{"error":{"message":"不支持当前工具，请切换其他工具。","code":"abuse_rule_rejected"}}"""));
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-403-json");
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Unreachable, client.State);
        Assert.True(client.Usable);
        Assert.NotNull(client.CheckError);
        Assert.Contains("403", client.CheckError);
        Assert.Contains("不支持当前工具，请切换其他工具。", client.CheckError);
    }

    [Fact]
    public async Task Check_On403ForbiddenWithHtmlBody_FallsBackToFriendlyMessageWithoutLeakingHtml()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("<html><body>403 Forbidden by WAF</body></html>", Encoding.UTF8, "text/html"),
        });
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-403-html");
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Unreachable, client.State);
        Assert.NotNull(client.CheckError);
        Assert.Contains("403", client.CheckError);
        Assert.DoesNotContain("<html>", client.CheckError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListModels_Distinguishes401InvalidKeyFrom403Forbidden()
    {
        var provider = MakeCustomProvider("p-models");

        using var http401 = AiClient.CreateDefaultHttpClient(new StubHandler(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":"bad key"}""")));
        var ex401 = await Assert.ThrowsAsync<AiException>(() => AiClient.ListModels(provider, http401));
        Assert.Equal(AiFailure.InvalidKey, ex401.Failure);

        using var http403 = AiClient.CreateDefaultHttpClient(new StubHandler(_ => JsonResponse(
            HttpStatusCode.Forbidden,
            """{"message":"当前 user agent 已经限制,请切换工具重试","code":"abuse_rule_rejected"}""")));
        var ex403 = await Assert.ThrowsAsync<AiException>(() => AiClient.ListModels(provider, http403));
        Assert.Equal(AiFailure.Forbidden, ex403.Failure);
        Assert.Equal(403, ex403.StatusCode);
        Assert.Equal("当前 user agent 已经限制,请切换工具重试", ex403.Detail);
    }

    [Fact]
    public void ExtractErrorMessage_CompactsWhitespaceAndTruncatesLongMessages()
    {
        var longMsg = new string('a', 200);
        var extracted = AiClient.ExtractErrorMessage($"{{\"error\":{{\"message\":\"line1\\n  {longMsg}\"}}}}");

        Assert.NotNull(extracted);
        Assert.DoesNotContain("\n", extracted);
        Assert.EndsWith("…", extracted);
        Assert.True(extracted.Length <= 141);
    }

    [Fact]
    public async Task ConversationAskSendsSelectedEvidenceToApprovedModelOnly()
    {
        var provider = MakeCustomProvider();
        provider.Preset = "openai";
        provider.Model = "gpt-6.1-terra";
        var requests = new List<Task<string>>();
        using var http = AiClient.CreateDefaultHttpClient(new StubHandler(req =>
        {
            requests.Add(req.Content!.ReadAsStringAsync());
            var content = """{"points":[{"text":"confirmed","lines":[1,2]}]}""";
            return JsonResponse(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(
                new { choices = new[] { new { message = new { content }, finish_reason = "stop" } } }));
        }));
        var client = new AiClient(http) { Provider = () => provider };
        var target = AiClient.TargetId(provider)!;
        ConversationLine[] selection =
        [
            new(new Evidence("private-chat", EvidenceKind.Message, null, "private-title", "first-message"), "A"),
            new(new Evidence("private-line", EvidenceKind.Quote, null, "private-title", "second-quote", "private-id"), "B")
        ];
        var point = Assert.Single(await ConversationTimeline.Ask(client, target, selection, "what changed?", "English", default));
        Assert.Equal([1, 2], point.Lines);
        var body = await Assert.Single(requests);
        Assert.Contains("first-message", body);
        Assert.Contains("second-quote", body);
        Assert.DoesNotContain("private-", body);
        Assert.DoesNotContain("max_tokens", body);
        Assert.DoesNotContain("max_completion_tokens", body);
        Assert.Equal("none", System.Text.Json.Nodes.JsonNode.Parse(body)!["reasoning_effort"]!.GetValue<string>());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConversationTimeline.Ask(client, target, selection, "question", "English", new CancellationToken(true)));
        provider.Model = "different";
        var changed = await Assert.ThrowsAsync<AiException>(() =>
            ConversationTimeline.Ask(client, target, selection, "question", "English", default));
        Assert.Equal(AiFailure.NoKey, changed.Failure);
        _ = Assert.Single(requests);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class InMemoryKeyStore : IKeyStore
    {
        private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
