using System.Text.RegularExpressions;

namespace Invest.Sign.Router.Core.Routing;

/// <summary>
/// Ограничения длины идентификаторов в определениях маршрутов. Должны соответствовать столбцам
/// <c>route_code</c>, <c>stage_key</c> и <c>source_view</c> таблицы <c>sign_document</c>.
/// </summary>
public static class RouteLimits
{
    public const int MaxCodeLength = 100;
    public const int MaxStageKeyLength = 100;
    public const int MaxSourceViewLength = 128;
}

/// <summary>
/// Идентификатор базы данных без кавычек (схема, вьюха): буква, затем буквы, цифры, <c>_</c>, <c>$</c>, <c>#</c>,
/// не длиннее 128 символов. Такие имена подставляются прямо в текст SQL, поэтому ограничены безопасным набором.
/// </summary>
public static partial class DatabaseIdentifier
{
    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_$#]{0,127}$")]
    private static partial Regex Pattern();
}
