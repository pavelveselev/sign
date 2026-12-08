using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;

namespace Invest.Sign.Router.Tests.Fakes;

/// <summary>
/// Лента для тестов маршрутов: строк не отдаёт (входящие документы в тестах движка приходят из
/// <see cref="FakeIncomingDocumentSource"/>), запись результата запоминает и завершает этап.
/// </summary>
public abstract class FakeFeedBase(string view) : IIncomingDocFeed
{
    public string SourceView => view;

    public List<StageContext> Executed { get; } = [];

    public Task<IReadOnlyList<IncomingDocument>> ReadAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<IncomingDocument>>([]);

    public Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        Executed.Add(stage);
        return Task.FromResult<StageOutcome>(new StageOutcome.Done());
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) =>
        settings is FeedWriteBackSettings ? [] : [$"expected {nameof(FeedWriteBackSettings)}"];
}

/// <summary>Лента вьюхи <see cref="TestRoute.View"/>, из которой берут документы тестовые маршруты.</summary>
public sealed class TestFeed(string view = TestRoute.View) : FakeFeedBase(view);
