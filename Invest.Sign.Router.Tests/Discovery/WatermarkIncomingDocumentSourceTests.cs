using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;

namespace Invest.Sign.Router.Tests.Discovery;

public class WatermarkIncomingDocumentSourceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeFeed _feed = new("view_a");
    private readonly FakeKnown _known = new();

    [Fact]
    public async Task Without_known_documents_takes_every_row_read()
    {
        _feed.Add("a", T0);
        _feed.Add("b", T0.AddMinutes(1));

        var result = await Source(TimeSpan.FromDays(1)).GetNewAsync(10, default);

        Assert.Equal(["a", "b"], result.Select(d => d.DocId));
        Assert.Equal([10], _feed.Limits);
    }

    [Fact]
    public async Task Skips_rows_older_than_watermark_minus_lookback_and_known_documents()
    {
        _feed.Add("old", T0.AddDays(-5));     // старше водяного знака минус окно
        _feed.Add("late", T0.AddHours(-2));   // стал виден позже, чем "known", но в окне
        _feed.Add("known", T0);
        _feed.Add("new", T0.AddMinutes(1));
        _known.Add("view_a", "known", T0);

        var result = await Source(TimeSpan.FromHours(3)).GetNewAsync(10, default);

        Assert.Equal(["late", "new"], result.Select(d => d.DocId));
    }

    [Fact]
    public async Task Watermark_is_taken_from_the_documents_of_its_own_view()
    {
        // Другая вьюха ушла далеко вперёд: её водяной знак не должен отрезать документы этой вьюхи.
        _known.Add("view_b", "elsewhere", T0.AddDays(30));
        _known.Add("view_a", "known", T0);
        _feed.Add("known", T0);
        _feed.Add("new", T0.AddMinutes(1));

        var result = await Source(TimeSpan.Zero).GetNewAsync(10, default);

        Assert.Equal(["new"], result.Select(d => d.DocId));
    }

    [Fact]
    public async Task Same_id_of_another_type_is_a_different_document()
    {
        _feed.Add("1", T0, "contract");
        _feed.Add("1", T0, "invoice");
        _known.Add("view_a", "1", T0, "contract");

        var result = await Source(TimeSpan.FromDays(1)).GetNewAsync(10, default);

        Assert.Equal(new DocumentKey("invoice", "1"), Assert.Single(result).Key);
    }

    [Fact]
    public async Task Reads_the_feed_once_per_call()
    {
        for (var i = 0; i < 3; i++)
        {
            _feed.Add($"k{i}", T0.AddSeconds(i));
            _known.Add("view_a", $"k{i}", T0.AddSeconds(i));
        }

        _feed.Add("n1", T0.AddSeconds(10));

        // Известные строки заняли весь лимит: новые придут, когда вьюха перестанет отдавать известные.
        var result = await Source(TimeSpan.FromDays(1)).GetNewAsync(3, default);

        Assert.Empty(result);
        Assert.Equal([3], _feed.Limits);
    }

    [Fact]
    public async Task Takes_only_the_document_types_of_its_routes()
    {
        _feed.Add("1", T0, "contract");
        _feed.Add("2", T0, "other");
        _feed.Add("3", T0, "invoice");

        var result = await new WatermarkIncomingDocumentSource(_feed, ["invoice", "contract", "invoice"], _known, TimeSpan.Zero)
            .GetNewAsync(10, default);

        Assert.Equal(["1", "3"], result.Select(d => d.DocId));
    }

    [Fact]
    public void Source_without_document_types_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new WatermarkIncomingDocumentSource(_feed, [], _known, TimeSpan.Zero));
    }

    // ---- Несколько вьюх. ----

    [Fact]
    public async Task Views_share_the_limit_in_turns()
    {
        var a = new FakeFeed("view_a");
        var b = new FakeFeed("view_b");
        for (var i = 0; i < 5; i++)
        {
            a.Add($"a{i}", T0.AddSeconds(i));
        }

        b.Add("b0", T0.AddDays(1));
        b.Add("b1", T0.AddDays(1).AddSeconds(1));

        var batch = await Multi(a, b).GetNewAsync(4, default);

        // Загруженная вьюха не вытесняет вторую; каждая отдаёт начало своей выборки.
        Assert.Equal(["a0", "b0", "a1", "b1"], batch.Documents.Select(d => d.DocId));
        Assert.Equal(["view_a", "view_b", "view_a", "view_b"], batch.Documents.Select(d => d.SourceView));
        Assert.Empty(batch.Failures);
    }

    [Fact]
    public async Task Unused_view_quota_goes_to_the_other_views()
    {
        var a = new FakeFeed("view_a");
        var b = new FakeFeed("view_b");
        for (var i = 0; i < 5; i++)
        {
            a.Add($"a{i}", T0.AddSeconds(i));
        }

        var batch = await Multi(a, b).GetNewAsync(3, default);

        Assert.Equal(["a0", "a1", "a2"], batch.Documents.Select(d => d.DocId));
    }

    [Fact]
    public async Task Failing_view_does_not_stop_the_others()
    {
        var a = new FakeFeed("view_a");
        var b = new FakeFeed("view_b") { Error = new IOException("view_b is unavailable") };
        a.Add("a0", T0);

        var batch = await Multi(a, b).GetNewAsync(10, default);

        Assert.Equal("a0", Assert.Single(batch.Documents).DocId);
        var failure = Assert.Single(batch.Failures);
        Assert.Equal("view_b", failure.Source);
        Assert.IsType<IOException>(failure.Error);
    }

    [Fact]
    public void View_read_by_two_sources_is_rejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => Multi(new FakeFeed("view_a"), new FakeFeed("VIEW_A")));

        Assert.Contains("view_a", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] DocTypes = ["document", "contract", "invoice", "a", "b", "c"];

    private WatermarkIncomingDocumentSource Source(TimeSpan lookback) => new(_feed, DocTypes, _known, lookback);

    private MultiViewIncomingDocumentSource Multi(params FakeFeed[] feeds) =>
        new(feeds.Select(f => new WatermarkIncomingDocumentSource(f, DocTypes, _known, TimeSpan.FromDays(1))));

    private sealed class FakeFeed(string view) : IIncomingDocFeed
    {
        private readonly List<IncomingDocument> _rows = [];

        public string SourceView => view;

        public Exception? Error { get; init; }

        public List<int> Limits { get; } = [];

        public void Add(string docId, DateTimeOffset createdAt, string docType = "document") =>
            _rows.Add(new IncomingDocument(view, docId, docType, null, null, null, createdAt));

        public Task<IReadOnlyList<IncomingDocument>> ReadAsync(int limit, CancellationToken cancellationToken)
        {
            if (Error is not null)
            {
                throw Error;
            }

            Limits.Add(limit);
            IReadOnlyList<IncomingDocument> page = _rows
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.DocType, StringComparer.Ordinal)
                .ThenBy(r => r.DocId, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
            return Task.FromResult(page);
        }

        public Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeKnown : IKnownDocuments
    {
        private readonly List<(string View, DocumentKey Key, DateTimeOffset CreatedAt)> _known = [];

        public void Add(string view, string docId, DateTimeOffset createdAt, string docType = "document") =>
            _known.Add((view, new DocumentKey(docType, docId), createdAt));

        public Task<DateTimeOffset?> GetWatermarkAsync(string sourceView, CancellationToken cancellationToken)
        {
            var own = _known.Where(k => k.View == sourceView).ToList();
            return Task.FromResult(own.Count == 0 ? (DateTimeOffset?)null : own.Max(k => k.CreatedAt));
        }

        public Task<IReadOnlySet<DocumentKey>> FindKnownAsync(
            IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<DocumentKey>>(keys.Where(k => _known.Any(x => x.Key == k)).ToHashSet());
    }
}
