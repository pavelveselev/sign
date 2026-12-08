using Invest.Sign.Router.Core.Routing;
using Invest.Sign.Router.Feeds;
using Invest.Sign.Router.Infrastructure.Stages;

namespace Invest.Sign.Router.Routes;

/// <summary>
/// Путь документа через каталоги: строка вьюхи <see cref="IncomingDocumentFeed"/> с <c>doc_type = 'document'</c> →
/// файл <c>file_name</c> из <c>FileSigning:SourceDirectory</c> в <c>SigningDirectory</c> →
/// ожидание файла и подписи в <c>SignedDirectory</c> → перенос в <c>FinalDirectory</c>, подпись в Postgres →
/// статус и подпись в Oracle процедурой вьюхи.
/// </summary>
/// <remarks>
/// <c>document</c> — заглушка для реального <c>doc_type</c> (открытый вопрос 9). Изменение этапов при наличии
/// документов в работе — новая версия в <see cref="Versions"/>; старая версия остаётся, пока по ней есть документы.
/// </remarks>
public sealed class DocumentRoute : SigningRoute<IncomingDocumentFeed>
{
    public override string Code => "document";

    public override IReadOnlyList<RouteVersion> Versions { get; } =
    [
        new(1, new SendStage(), new WaitStage()),
        new(2, new SendStage(), new WaitStage(), new WriteBack()),
    ];

    /// <summary>Передача файла на подписание; имя файла — колонка <c>file_name</c> вьюхи.</summary>
    private sealed class SendStage : SendToSigningStage
    {
        public override string Key => "send-to-signing";
    }

    /// <summary>Ожидание подписанного файла и подписи.</summary>
    private sealed class WaitStage : WaitSignedStage
    {
        public override string Key => "wait-signed";

        public override TimeSpan? Timeout => TimeSpan.FromDays(7);
    }

    /// <summary>Статус <c>SIGNED</c> и подпись — в Oracle, процедурой вьюхи (<see cref="IncomingDocumentFeed"/>).</summary>
    private sealed class WriteBack : WriteBackStage
    {
        public override string Key => "write-back";

        protected override string SignatureStage => "wait-signed";
    }
}
