using System.Security.Cryptography;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Engine;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.Core.Routing;
using Invest.Sign.Router.Tests.Fakes;
using static Invest.Sign.Router.Tests.Engine.EngineHarness;

namespace Invest.Sign.Router.Tests.Engine;

/// <summary>Этапы со своим обработчиком: исходы, данные этапа, транзакция перехода, срок, проверка при запуске.</summary>
public class StageHandlerTests
{
    private readonly EngineHarness _h = new();

    private InMemoryDatabase Db => _h.Db;

    private ScriptedStageHandler Handler => _h.Scripted;

    [Fact]
    public async Task Done_on_first_call_completes_stage_in_one_step_and_moves_to_next_stage()
    {
        Handler.OnExecute = _ => new StageOutcome.Done(Data: "{\"target\":\"out/doc-1.pdf\"}");
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);   // вход в "x"
        var x = Db.CurrentStage(id);

        await _h.StepAdvancedAsync(id);   // запуск "x": сразу DONE

        var done = Db.Stages[x.Id];
        Assert.Equal(StageState.Done, done.State);
        Assert.Equal("{\"target\":\"out/doc-1.pdf\"}", done.Data);
        Assert.NotNull(done.StartedAt);
        Assert.NotNull(done.FinishedAt);

        var context = Assert.Single(Handler.Calls);
        Assert.Equal(x.RequestId, context.RequestId);
        Assert.Equal("x-settings", context.Settings);
        Assert.Equal("doc-1", context.Document.ExternalDocId);

        var transition = Assert.Single(Handler.Transitions);
        Assert.Equal((StageState.Pending, StageState.Done), (transition.From, transition.To));

        await _h.StepAdvancedAsync(id);   // вход в "y"
        Assert.Equal("y", Db.CurrentStage(id).StageKey);
    }

    [Fact]
    public async Task Waiting_stage_keeps_and_updates_its_data_until_done()
    {
        Handler.OnExecute = _ => new StageOutcome.Waiting("{\"id\":\"ext-1\"}");
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        var x = await _h.EnterAndRequestNextStageAsync(id);

        Assert.Equal("{\"id\":\"ext-1\"}", x.Data);
        Assert.Equal(x.StartedAt + TimeSpan.FromHours(1), x.DeadlineAt);
        Assert.Contains(Db.Audit, a => a.Entry.EventType == AuditEventTypes.StageWaiting
            && a.Entry.Payload!.Contains("ScriptedStageHandler") && a.Entry.Payload.Contains("x-settings"));

        Handler.OnExecute = _ => new StageOutcome.Waiting("{\"id\":\"ext-1\",\"progress\":50}");
        Db.Advance(TimeSpan.FromMinutes(1));
        await _h.StepAdvancedAsync(id);

        Assert.Equal(StageState.Waiting, Db.Stages[x.Id].State);
        Assert.Equal("{\"id\":\"ext-1\",\"progress\":50}", Db.Stages[x.Id].Data);

        Handler.OnExecute = _ => new StageOutcome.Done();
        Db.Advance(TimeSpan.FromMinutes(1));
        await _h.StepAdvancedAsync(id);

        Assert.Equal(StageState.Done, Db.Stages[x.Id].State);
        Assert.Equal("{\"id\":\"ext-1\",\"progress\":50}", Db.Stages[x.Id].Data);
        Assert.Equal(3, Handler.Calls.Count);
        Assert.Equal("{\"id\":\"ext-1\",\"progress\":50}", Handler.Calls[^1].Data);
        Assert.Equal(
            [(StageState.Pending, StageState.Waiting), (StageState.Waiting, StageState.Done)],
            Handler.Transitions.Select(t => (t.From, t.To)));
    }

    [Fact]
    public async Task Results_of_done_stages_are_available_to_every_later_stage()
    {
        _h.Registry = new RouteRegistry([new TestRoute("pipeline", new RouteVersion(
            1,
            new ScriptedStage("send", null, timeout: null),
            new ScriptedStage("notify", null, timeout: null),
            new ScriptedStage("wait", null, TimeSpan.FromHours(1), "send")))]);
        Handler.OnExecute = s => s.StageKey switch
        {
            "send" => new StageOutcome.Done(Data: "ext-1"),
            "notify" => new StageOutcome.Done(),
            _ => new StageOutcome.Waiting(),
        };
        var id = await _h.StartDocumentAsync("doc-1", "pipeline");

        for (var i = 0; i < 6; i++)
        {
            await _h.StepAdvancedAsync(id);
        }

        Assert.Equal(["send", "notify", "wait"], Handler.Calls.Select(c => c.StageKey));
        Assert.Null(Handler.Calls[0].FindResult("send"));
        Assert.Equal("ext-1", Handler.Calls[2].FindResult("send"));
        Assert.Null(Handler.Calls[2].FindResult("notify"));
        Assert.Null(Handler.Calls[2].Data);
        Assert.Equal(StageState.Waiting, Db.CurrentStage(id).State);
    }

    [Fact]
    public async Task Stage_without_timeout_must_not_wait()
    {
        _h.Registry = new RouteRegistry([new TestRoute("action", new RouteVersion(
            1, new ScriptedStage("send", null, timeout: null)))]);
        var id = await _h.StartDocumentAsync("doc-1", "action");
        await _h.StepAdvancedAsync(id);

        var result = await _h.StepAsync(id);

        Assert.Equal(StepOutcome.TechnicalFailure, result.Outcome);
        Assert.Contains("has no timeout and must not wait", result.Error!.Message);
        Assert.Equal(StageState.Pending, Db.CurrentStage(id).State);
        Assert.Empty(Handler.Transitions);
    }

    [Fact]
    public async Task Rejected_outcome_rejects_route()
    {
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        var x = await _h.EnterAndRequestNextStageAsync(id);
        Handler.OnExecute = _ => new StageOutcome.Rejected("declined by service");

        await _h.StepAdvancedAsync(id);

        Assert.Equal(RouteStatus.Rejected, Db.Routes[id].Status);
        Assert.Equal(StageState.Rejected, Db.Stages[x.Id].State);
        Assert.Equal("declined by service", Db.Stages[x.Id].Reason);
        var transition = Handler.Transitions[^1];
        Assert.Equal(StageState.Rejected, transition.To);
        Assert.Equal("declined by service", transition.Reason);
    }

    [Fact]
    public async Task Failed_outcome_on_first_call_fails_route_with_stage_error()
    {
        Handler.OnExecute = _ => new StageOutcome.Failed("HTTP 400: bad request");
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);
        var x = Db.CurrentStage(id);

        await _h.StepAdvancedAsync(id);

        Assert.Equal(RouteStatus.Failed, Db.Routes[id].Status);
        Assert.Equal(StatusReasons.StageError, Db.Routes[id].StatusReason);
        Assert.Equal(StageState.Failed, Db.Stages[x.Id].State);
        Assert.Equal("HTTP 400: bad request", Db.Stages[x.Id].Reason);
        Assert.Equal((StageState.Pending, StageState.Failed), (Handler.Transitions[^1].From, Handler.Transitions[^1].To));
    }

    [Fact]
    public async Task Done_with_file_saves_artifact()
    {
        var content = "result"u8.ToArray();
        _h.Files.Files["out/x.pdf"] = content;
        Handler.OnExecute = _ => new StageOutcome.Done(
            File: new StageFile("out/x.pdf", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length));
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);

        await _h.StepAdvancedAsync(id);

        var artifact = Assert.Single(Db.Artifacts).Artifact;
        Assert.Equal(content, artifact.Content);
        Assert.Equal("out/x.pdf", artifact.SourceRef);
    }

    [Fact]
    public async Task Done_with_file_content_saves_artifact_without_reading_the_share()
    {
        var content = "signature"u8.ToArray();
        Handler.OnExecute = _ => new StageOutcome.Done(File: new StageFile("doc.pdf.sig", Content: content));
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);

        await _h.StepAdvancedAsync(id);

        var artifact = Assert.Single(Db.Artifacts).Artifact;
        Assert.Equal(content, artifact.Content);
        Assert.Equal("doc.pdf.sig", artifact.SourceRef);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), artifact.Sha256);
        Assert.Empty(_h.Files.Files);
    }

    [Fact]
    public async Task Done_with_file_content_still_verifies_expected_hash()
    {
        Handler.OnExecute = _ => new StageOutcome.Done(
            File: new StageFile("doc.pdf.sig", Hash: "00", Content: "signature"u8.ToArray()));
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);

        await _h.StepAdvancedAsync(id);

        Assert.Equal(RouteStatus.Failed, Db.Routes[id].Status);
        Assert.Equal(StatusReasons.ArtifactMismatch, Db.Routes[id].StatusReason);
        Assert.Empty(Db.Artifacts);
    }

    [Fact]
    public async Task Expired_stage_is_cancelled_outside_and_reported_inside_the_transaction()
    {
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        var x = await _h.EnterAndRequestNextStageAsync(id);
        Db.Advance(TimeSpan.FromHours(1));

        await _h.StepAdvancedAsync(id);

        Assert.Equal(RouteStatus.Expired, Db.Routes[id].Status);
        Assert.Equal(StageState.Expired, Db.Stages[x.Id].State);
        Assert.Equal(x.RequestId, Assert.Single(Handler.Cancels).RequestId);
        var transition = Handler.Transitions[^1];
        Assert.Equal((StageState.Waiting, StageState.Expired), (transition.From, transition.To));
        Assert.Null(transition.Outcome);
    }

    [Fact]
    public async Task Exception_from_handler_is_retried_with_the_same_request_id()
    {
        var calls = 0;
        Handler.OnExecute = _ => ++calls == 1 ? throw new IOException("share unavailable") : new StageOutcome.Done();
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);
        var x = Db.CurrentStage(id);

        var failed = await _h.StepAsync(id);

        Assert.Equal(StepOutcome.TechnicalFailure, failed.Outcome);
        Assert.Equal(StageState.Pending, Db.Stages[x.Id].State);
        Assert.Equal(1, Db.Routes[id].Attempts);

        Db.Advance(TimeSpan.FromSeconds(10));
        await _h.StepAdvancedAsync(id);

        Assert.Equal(StageState.Done, Db.Stages[x.Id].State);
        Assert.All(Handler.Calls, s => Assert.Equal(x.RequestId, s.RequestId));
        Assert.Equal(2, Handler.Calls.Count);
    }

    [Fact]
    public async Task Exception_in_transition_rolls_back_the_step()
    {
        Handler.OnExecute = _ => new StageOutcome.Done(Data: "data");
        Handler.OnTransition = _ => throw new InvalidOperationException("db write failed");
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);
        var x = Db.CurrentStage(id);

        var result = await _h.StepAsync(id);

        Assert.Equal(StepOutcome.TechnicalFailure, result.Outcome);
        Assert.Equal(x, Db.Stages[x.Id]);
        Assert.DoesNotContain(Db.Audit, a => a.Entry.EventType == AuditEventTypes.StageDone);
    }

    [Fact]
    public async Task Lost_lease_skips_transition_hook()
    {
        Handler.OnExecute = _ => new StageOutcome.Done();
        var id = await _h.StartDocumentAsync("doc-1", "custom");
        await _h.StepAdvancedAsync(id);
        Db.BeforeOperation = op =>
        {
            if (op == Ops.UpdateAndRelease)
            {
                Db.BeforeOperation = null;
                Db.Routes[id] = Db.Routes[id] with { LockedBy = ReplicaB, LockedUntil = Db.Now + TimeSpan.FromMinutes(10) };
            }
        };

        Assert.Equal(StepOutcome.LeaseLost, (await _h.StepAsync(id)).Outcome);

        Assert.Single(Handler.Calls);
        Assert.Empty(Handler.Transitions);
        Assert.Equal(StageState.Pending, Db.CurrentStage(id).State);
    }

    [Fact]
    public async Task Stage_waiting_audit_describes_handler_and_settings()
    {
        var id = await _h.StartDocumentAsync("doc-1", "two-stage");

        await _h.EnterAndRequestNextStageAsync(id);

        var requested = Db.Audit.Single(a => a.Entry.EventType == AuditEventTypes.StageWaiting).Entry.Payload!;
        Assert.Contains("\"handler\":\"FakeSigningStageHandler\"", requested);
        Assert.Contains("\"signer\":\"alice\"", requested);
    }

    [Fact]
    public void Engine_does_not_start_when_a_stage_handler_is_not_registered()
    {
        var registry = new StageHandlerRegistry(new FakeSigningStageHandler(Db), _h.Feed);

        var ex = Assert.Throws<InvalidOperationException>(() => new SigningEngine(
            new FakeUnitOfWorkFactory(Db), _h.Incoming, _h.Files, registry, new RouteRegistry([Custom]), _h.Options, ReplicaA));

        Assert.Contains("Route custom@v1, stage 'x': handler ScriptedStageHandler is not registered.", ex.Message);
    }

    [Fact]
    public void Engine_does_not_start_when_the_feed_of_a_route_is_not_registered()
    {
        var registry = new StageHandlerRegistry(new FakeSigningStageHandler(Db));

        var ex = Assert.Throws<InvalidOperationException>(() => new SigningEngine(
            new FakeUnitOfWorkFactory(Db), _h.Incoming, _h.Files, registry, new RouteRegistry([TwoStage]), _h.Options, ReplicaA));

        Assert.Contains("Feed TestFeed (routes two-stage): feed is not registered.", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("schema.view")]
    [InlineData("view; DROP TABLE x")]
    [InlineData("\"quoted\"")]
    [InlineData("1view")]
    public void Engine_does_not_start_when_a_feed_view_is_not_a_plain_identifier(string view)
    {
        var registry = new StageHandlerRegistry(new FakeSigningStageHandler(Db), new TestFeed(view));

        var ex = Assert.Throws<InvalidOperationException>(() => new SigningEngine(
            new FakeUnitOfWorkFactory(Db), _h.Incoming, _h.Files, registry, new RouteRegistry([TwoStage]), _h.Options, ReplicaA));

        Assert.Contains("must be an unquoted database identifier", ex.Message);
    }

    [Fact]
    public void Engine_does_not_start_when_two_feeds_read_one_view()
    {
        var registry = new StageHandlerRegistry(new FakeSigningStageHandler(Db), _h.Feed, new OtherFeed("TEST_V"));
        var routes = new RouteRegistry([TwoStage, new OtherRoute()]);

        var ex = Assert.Throws<InvalidOperationException>(() => new SigningEngine(
            new FakeUnitOfWorkFactory(Db), _h.Incoming, _h.Files, registry, routes, _h.Options, ReplicaA));

        Assert.Contains("source view 'test_v' is already read by feed", ex.Message);
    }

    [Fact]
    public async Task Write_back_stage_runs_on_the_feed_of_the_route()
    {
        var feed = new OtherFeed("other_v");
        _h.Handlers.Add(typeof(OtherFeed), feed);
        _h.Registry = new RouteRegistry([TwoStage, new OtherRoute()]);
        _h.Incoming.Add("doc-1", "other", sourceView: "other_v");
        Handler.OnExecute = _ => new StageOutcome.Done();
        await _h.Engine.DiscoverAsync(CancellationToken.None);
        var id = Db.RouteByDoc("doc-1").Id;

        for (var i = 0; i < 10 && Db.Routes[id].Status == RouteStatus.Active; i++)
        {
            await _h.StepAdvancedAsync(id);
        }

        var stage = Assert.Single(feed.Executed);
        Assert.Equal("write-back", stage.StageKey);
        Assert.Equal(new FeedWriteBackSettings("sign"), stage.Settings);
        Assert.Empty(_h.Feed.Executed);
        Assert.Equal(RouteStatus.Completed, Db.Routes[id].Status);
    }

    private sealed class OtherFeed(string view) : FakeFeedBase(view);

    /// <summary>Маршрут другой вьюхи: этап "sign", затем запись результата лентой <see cref="OtherFeed"/>.</summary>
    private sealed class OtherRoute : SigningRoute<OtherFeed>
    {
        public override string Code => "other";

        public override IReadOnlyList<RouteVersion> Versions { get; } =
            [new(1, new ScriptedStage("sign", null, null), new WriteBack())];

        private sealed class WriteBack : WriteBackStage
        {
            public override string Key => "write-back";

            protected override string SignatureStage => "sign";
        }
    }

    [Fact]
    public void Engine_does_not_start_when_a_handler_rejects_stage_settings()
    {
        Handler.Validate = settings => settings is "x-settings" ? ["unsupported settings"] : [];

        var ex = Assert.Throws<InvalidOperationException>(() => _h.Engine);

        Assert.Contains("stage 'x': unsupported settings.", ex.Message);
    }
}
