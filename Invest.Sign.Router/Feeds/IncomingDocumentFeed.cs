using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.OracleDb;

namespace Invest.Sign.Router.Feeds;

/// <summary>
/// Вьюха <c>sign_incoming_document_v</c>: только базовые колонки; результат — процедурой
/// <c>sign_document_set_signed</c>.
/// </summary>
public sealed class IncomingDocumentFeed(OracleOptions options, IStoredSignatures signatures)
    : OracleIncomingDocFeed(options, signatures)
{
    protected override string View => "sign_incoming_document_v";

    protected override string Procedure => "sign_document_set_signed";
}
