using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;

namespace Invest.Sign.Router.Tests.Discovery;

public class WatermarkIncomingDocumentSourceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeFeed _feed = new("view_a");
    private readonly FakeKnown _known = new();

    [Fact]
    public async Task Without_known_documents_reads_the_whole_feed_from_the_start()
    {
        _feed.Add("a", T0);
        _feed.Add("b", T0.AddMinutes(1));

        var result = await Source(TimeSpan.FromDays(1)).GetNewAsync(10, default);

        Assert.Equal(["a", "b"], result.Select(d => d.DocId));
        Assert.Null(Assert.Single(_feed.Calls).Since);
    }

    [Fact]
    public async Task Reads_from_watermark_minus_lookback_and_skips_known_documents()
    {
        _feed.Add("old", T0.AddDays(-5));
        _feed.Add("late", T0.AddHours(-2));   // стал виден позже, чем "known"
        _feed.Add("known", T0);
        _feed.Add("new", T0.AddMinutes(1));
        _known.Add("view_a", "old", T0.AddDays(-5));
        _known.Add("view_a", "known", T0);

        var result = await Source(TimeSpan.FromHours(3)).GetNewAsync(10, default);

        Assert.Equal(["late", "new"], result.Select(d => d.DocId));
        Assert.Equal(T0.AddHours(-3), _feed.Calls[0].Since);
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
        Assert.Equal(T0, _feed.Calls[0].Since);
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
    public async Task Pages_through_known_documents_until_the_limit_is_filled()
    {
        for (var i = 0; i < 7; i++)
        {
            var id = $"k{i}";
            _feed.Add(id, T0.AddSeconds(i));
            _known.Add("view_a", id, T0.AddSeconds(i));
        }

        // Одинаковое время: позиция в ленте различает строки по doc_id.
        _feed.Add("n1", T0.AddSeconds(10));
        _feed.Add("n2", T0.AddSeconds(10));
        _feed.Add("n3", T0.AddSeconds(10));

        var result = await Source(TimeSpan.FromDays(1)).GetNewAsync(2, default);

        Assert.Equal(["n1", "n2"], result.Select(d => d.DocId));
        Assert.True(_feed.Calls.Count > 1);
    }

    [Fact]
    public async Task Page_boundary_between_types_with_the_same_time_and_id_loses_nothing()
    {
        // Время и идентификатор одинаковые: позиция в ленте различает строки по типу.
        _feed.Add("1", T0, "a");
        _feed.Add("1", T0, "b");
        _feed.Add("1", T0, "c");
        _known.Add("view_a", "1", T0, "a");

        var result = await Source(TimeSpan.FromDays(1)).GetNewAsync(1, default);

        Assert.Equal("b", Assert.Single(result).DocType);
        Assert.Equal(new FeedPosition(T0, "a", "1"), _feed.Calls[1].After);
    }

    [Fact]
    public async Task Stops_when_the_feed_is_exhausted()
    {
        _feed.Add("k", T0);
        _known.Add("view_a", "k", T0);

        var result = await Source(TimeSpan.Zero).GetNewAsync(1, default);

        Assert.Empty(result);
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

    private WatermarkIncomingDocumentSource Source(TimeSpan lookback) => new(_feed, _known, lookback);

    private MultiViewIncomingDocumentSource Multi(params FakeFeed[] feeds) =>
        new(feeds.Select(f => new WatermarkIncomingDocumentSource(f, _known, TimeSpan.FromDays(1))));

    private sealed class FakeFeed(string view) : IIncomingDocumentFeed
    {
        private readonly List<IncomingDocument> _rows = [];

        public string SourceView => view;

        public Exception? Error { get; init; }

        public List<(DateTimeOffset? Since, FeedPosition? After)> Calls { get; } = [];

        public void Add(string docId, DateTimeOffset createdAt, string docType = "document") =>
            _rows.Add(new IncomingDocument(view, docId, docType, null, null, null, createdAt));

        public Task<IReadOnlyList<IncomingDocument>> ReadAsync(
            DateTimeOffset? since, FeedPosition? after, int limit, CancellationToken cancellationToken)
        {
            if (Error is not null)
            {
                throw Error;
            }

            Calls.Add((since, after));
            IReadOnlyList<IncomingDocument> page = _rows
                .Where(r => since is null || r.CreatedAt >= since)
                .Where(r => after is null || Compare(r, after) > 0)
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.DocType, StringComparer.Ordinal)
                .ThenBy(r => r.DocId, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
            return Task.FromResult(page);
        }

        private static int Compare(IncomingDocument row, FeedPosition after)
        {
            var result = row.CreatedAt.CompareTo(after.CreatedAt);
            if (result == 0)
            {
                result = string.CompareOrdinal(row.DocType, after.DocType);
            }

            return result == 0 ? string.CompareOrdinal(row.DocId, after.DocId) : result;
        }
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
