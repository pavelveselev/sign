using System.Net;
using System.Text;
using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.Infrastructure.Stages;

namespace Invest.Sign.Router.IntegrationTests.Stages;

/// <summary>Протокол HTTP-этапа поверх подменённого обработчика сообщений; сеть не нужна.</summary>
public sealed class HttpStagesTests : IDisposable
{
    private readonly FakeServer _server = new();
    private readonly HttpClient _client;
    private readonly HttpSubmitStageHandler _submit;
    private readonly HttpWaitStageHandler _wait;

    public HttpStagesTests()
    {
        _client = new HttpClient(_server)
        {
            BaseAddress = new HttpStageOptions { BaseAddress = "https://subscriptions.test/api" }.GetBaseUri(),
        };
        _submit = new HttpSubmitStageHandler(_client);
        _wait = new HttpWaitStageHandler(_client);
    }

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Start_posts_document_with_idempotency_key()
    {
        _server.Reply(HttpStatusCode.OK, """{"status":"DONE"}""");

        var outcome = await _submit.ExecuteAsync(Stage("""{"amount":10}"""), default);

        Assert.IsType<StageOutcome.Done>(outcome);
        var request = Assert.Single(_server.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://subscriptions.test/api/subscriptions", request.Uri);
        Assert.Equal("req-1", request.IdempotencyKey);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("req-1", body.RootElement.GetProperty("requestId").GetString());
        Assert.Equal("doc-1", body.RootElement.GetProperty("docId").GetString());
        Assert.Equal("contract", body.RootElement.GetProperty("docType").GetString());
        Assert.Equal("auto-sub", body.RootElement.GetProperty("stageKey").GetString());
        Assert.Equal(10, body.RootElement.GetProperty("attributes").GetProperty("amount").GetInt32());
    }

    [Fact]
    public async Task Accepted_request_completes_submit_stage_and_wait_stage_uses_its_id()
    {
        _server.Reply(HttpStatusCode.Accepted, """{"status":"PENDING","id":"ext/42"}""");
        var submitted = Assert.IsType<StageOutcome.Done>(await _submit.ExecuteAsync(Stage(), default));
        Assert.Equal("""{"id":"ext/42"}""", submitted.Data);

        _server.Reply(HttpStatusCode.OK, """{"status":"PENDING"}""");
        Assert.IsType<StageOutcome.Waiting>(await _wait.ExecuteAsync(WaitStage(submitted.Data), default));

        _server.Reply(HttpStatusCode.OK, """{"status":"REJECTED","reason":"limit exceeded"}""");
        var outcome = await _wait.ExecuteAsync(WaitStage(submitted.Data), default);

        Assert.Equal("limit exceeded", Assert.IsType<StageOutcome.Rejected>(outcome).Reason);
        Assert.Equal(HttpMethod.Get, _server.Requests[^1].Method);
        Assert.Equal("https://subscriptions.test/api/subscriptions/ext%2F42", _server.Requests[^1].Uri);
    }

    [Fact]
    public async Task Response_without_id_makes_wait_stage_use_request_id_of_submit_stage()
    {
        _server.Reply(HttpStatusCode.OK, """{"status":"PENDING"}""");
        var submitted = Assert.IsType<StageOutcome.Done>(await _submit.ExecuteAsync(Stage(), default));

        _server.Reply(HttpStatusCode.OK, """{"status":"failed","reason":"invalid account"}""");
        var outcome = await _wait.ExecuteAsync(WaitStage(submitted.Data), default);

        Assert.Equal("invalid account", Assert.IsType<StageOutcome.Failed>(outcome).Reason);
        Assert.Equal("https://subscriptions.test/api/subscriptions/req-1", _server.Requests[^1].Uri);
    }

    [Fact]
    public async Task Wait_without_submitted_request_is_a_business_failure()
    {
        var outcome = await _wait.ExecuteAsync(WaitStage(submitted: null), default);

        Assert.Contains("'submit' has not submitted", Assert.IsType<StageOutcome.Failed>(outcome).Reason);
        Assert.Empty(_server.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task Transient_status_is_a_technical_error(HttpStatusCode status)
    {
        _server.Reply(status, "");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _submit.ExecuteAsync(Stage(), default));
        Assert.Equal(status, ex.StatusCode);
    }

    [Fact]
    public async Task Client_error_is_a_business_failure()
    {
        _server.Reply(HttpStatusCode.BadRequest, "account is closed");

        var outcome = await _submit.ExecuteAsync(Stage(), default);

        Assert.Equal("HTTP 400: account is closed", Assert.IsType<StageOutcome.Failed>(outcome).Reason);
    }

    [Theory]
    [InlineData("""{"status":"UNKNOWN"}""")]
    [InlineData("not json")]
    public async Task Unexpected_response_is_a_technical_error(string body)
    {
        _server.Reply(HttpStatusCode.OK, body);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _submit.ExecuteAsync(Stage(), default));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Cancel_deletes_resource_and_tolerates_missing_one(HttpStatusCode status)
    {
        _server.Reply(status, "");

        await _wait.CancelAsync(WaitStage("""{"id":"ext-1"}"""), default);

        Assert.Equal(HttpMethod.Delete, _server.Requests[^1].Method);
        Assert.Equal("https://subscriptions.test/api/subscriptions/ext-1", _server.Requests[^1].Uri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/absolute")]
    public void Rejects_invalid_path(string path)
    {
        Assert.NotEmpty(_submit.ValidateSettings(new HttpSubmitStageSettings(path)));
        Assert.NotEmpty(_wait.ValidateSettings(new HttpWaitStageSettings(path, "submit")));
    }

    [Fact]
    public void Accepts_relative_path()
    {
        Assert.Empty(_submit.ValidateSettings(new HttpSubmitStageSettings("v1/subscriptions")));
        Assert.Empty(_wait.ValidateSettings(new HttpWaitStageSettings("v1/subscriptions", "submit")));
    }

    private static StageContext Stage(string? attributes = null) =>
        new(1, 2, "auto-sub", "req-1",
            new DocumentContext("doc-1", "contract", attributes, null),
            new HttpSubmitStageSettings("subscriptions"),
            null);

    /// <summary>Этап ожидания: свой requestId, результат этапа отправки — в Results.</summary>
    private static StageContext WaitStage(string? submitted) =>
        new(1, 3, "auto-wait", "req-2",
            new DocumentContext("doc-1", "contract", null, null),
            new HttpWaitStageSettings("subscriptions", "submit"),
            null,
            submitted is null ? null : new Dictionary<string, string> { ["submit"] = submitted });

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string? IdempotencyKey, string? Body);

    private sealed class FakeServer : HttpMessageHandler
    {
        private (HttpStatusCode Status, string Body) _reply = (HttpStatusCode.OK, "{}");

        public List<RecordedRequest> Requests { get; } = [];

        public void Reply(HttpStatusCode status, string body) => _reply = (status, body);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(_reply.Status)
            {
                Content = new StringContent(_reply.Body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
