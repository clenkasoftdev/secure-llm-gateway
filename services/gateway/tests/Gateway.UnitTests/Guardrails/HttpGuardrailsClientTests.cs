using System.Net;
using System.Text;
using System.Text.Json;
using Gateway.Core.Guardrails;
using Gateway.Infrastructure.Guardrails;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Gateway.UnitTests.Guardrails;

public sealed class HttpGuardrailsClientTests
{
    private static readonly Uri BaseAddress = new("http://guardrails:8000/");
    private static readonly string[] TwoSegments = ["first", "second"];

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static async Task<(InspectionResult Result, StubHandler Handler)> InspectAsync(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        IReadOnlyList<string>? segments = null,
        InspectionDirection direction = InspectionDirection.Input)
    {
        var handler = new StubHandler(respond);
        using var http = new HttpClient(handler) { BaseAddress = BaseAddress };
        var options = Options.Create(new GuardrailsOptions { BaseAddress = BaseAddress, MaxChars = 1234 });
        var sut = new HttpGuardrailsClient(http, options, NullLogger<HttpGuardrailsClient>.Instance);

        var result = await sut.InspectAsync(direction, segments ?? TwoSegments, TestContext.Current.CancellationToken);
        return (result, handler);
    }

    [Fact]
    public async Task Sends_a_contract_shaped_request()
    {
        var (_, handler) = await InspectAsync(_ => Json("""{"decision":"block","segments":[],"findings":[],"reasons":[]}"""));

        Assert.Equal(new Uri(BaseAddress, "v1/inspect"), handler.LastRequestUri);
        Assert.Equal(Encoding.UTF8.GetByteCount(handler.LastRequestBody!), handler.LastContentLength);
        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        var root = body.RootElement;
        Assert.Equal(new[] { "direction", "segments", "policy" }, root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("input", root.GetProperty("direction").GetString());
        Assert.Equal(TwoSegments, root.GetProperty("segments").EnumerateArray().Select(e => e.GetString()!));
        var policy = root.GetProperty("policy");
        Assert.True(policy.GetProperty("redact_pii").GetBoolean());
        Assert.True(policy.GetProperty("detect_injection").GetBoolean());
        Assert.Equal(1234, policy.GetProperty("max_chars").GetInt32());
    }

    [Fact]
    public async Task Sends_output_direction()
    {
        var (_, handler) = await InspectAsync(
            _ => Json("""{"decision":"allow","segments":["x"],"findings":[],"reasons":[]}"""),
            segments: ["x"],
            direction: InspectionDirection.Output);

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal("output", body.RootElement.GetProperty("direction").GetString());
    }

    [Fact]
    public async Task Maps_allow_with_redacted_segments_and_findings()
    {
        var (result, _) = await InspectAsync(_ => Json(
            """{"decision":"allow","segments":["<EMAIL_1>","b"],"findings":[{"type":"EMAIL","count":2}],"reasons":[]}"""));

        var allowed = Assert.IsType<InspectionResult.Allowed>(result);
        Assert.Equal(new[] { "<EMAIL_1>", "b" }, allowed.Segments);
        Assert.Equal(new[] { new Finding("EMAIL", 2) }, allowed.Findings);
    }

    [Fact]
    public async Task Maps_block_with_reasons()
    {
        var (result, _) = await InspectAsync(_ => Json(
            """{"decision":"block","segments":[],"findings":[{"type":"PROMPT_INJECTION","count":1}],"reasons":["PROMPT_INJECTION_SUSPECTED"]}"""));

        var blocked = Assert.IsType<InspectionResult.Blocked>(result);
        Assert.Equal(new[] { "PROMPT_INJECTION_SUSPECTED" }, blocked.Reasons);
        Assert.Equal(new[] { new Finding("PROMPT_INJECTION", 1) }, blocked.Findings);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Non_success_status_fails_closed(HttpStatusCode status)
    {
        var (result, _) = await InspectAsync(_ => Json("{}", status));

        var unavailable = Assert.IsType<InspectionResult.Unavailable>(result);
        Assert.Equal($"status {(int)status}", unavailable.Reason);
    }

    [Fact]
    public async Task Network_error_fails_closed()
    {
        var (result, _) = await InspectAsync(_ => throw new HttpRequestException("connection refused"));

        var unavailable = Assert.IsType<InspectionResult.Unavailable>(result);
        Assert.Equal(nameof(HttpRequestException), unavailable.Reason);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"decision":"allow","segments":["only one"],"findings":[],"reasons":[]}""")]
    [InlineData("""{"decision":"allow","findings":[],"reasons":[]}""")]
    [InlineData("""{"decision":"maybe","segments":["a","b"],"findings":[],"reasons":[]}""")]
    [InlineData("""{"decision":"allow","segments":["a","b"],"findings":[{"type":"EMAIL","count":0}],"reasons":[]}""")]
    [InlineData("""{"decision":"allow","segments":["a","b"],"findings":[{"count":1}],"reasons":[]}""")]
    public async Task Malformed_or_inconsistent_response_fails_closed(string json)
    {
        var (result, _) = await InspectAsync(_ => Json(json));

        Assert.IsType<InspectionResult.Unavailable>(result);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new StubHandler(_ => Json("{}"));
        using var http = new HttpClient(handler) { BaseAddress = BaseAddress };
        var sut = new HttpGuardrailsClient(
            http,
            Options.Create(new GuardrailsOptions { BaseAddress = BaseAddress }),
            NullLogger<HttpGuardrailsClient>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.InspectAsync(InspectionDirection.Input, TwoSegments, cts.Token));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        public string? LastRequestBody { get; private set; }

        public long? LastContentLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            LastContentLength = request.Content?.Headers.ContentLength;
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
