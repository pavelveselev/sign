using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Model;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>Настройки этапов подписания через каталоги.</summary>
/// <param name="FileNameAttribute">
/// Откуда взять файл документа: null — поле <see cref="DocumentContext.FileName"/> (базовая колонка вьюхи
/// <c>file_name</c>), иначе — атрибут документа с этим именем. Значение — либо только имя (файл ищется в
/// <see cref="FileSigningOptions.SourceDirectory"/>), либо полный путь, например <c>\\share\path\doc.pdf</c> (файл
/// берётся по этому пути). В каталогах подписания файл лежит под своим именем.
/// </param>
public sealed record FileSigningStageSettings(string? FileNameAttribute = null);

/// <summary>Общее для этапов подписания через каталоги: имя файла документа, тайм-аут операций, проверка настроек.</summary>
internal static class FileSigningSupport
{
    public static void EnsureValid(FileSigningOptions options)
    {
        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid file signing options: {string.Join(" ", errors)}", nameof(options));
        }
    }

    public static IReadOnlyList<string> ValidateSettings(object? settings) => settings switch
    {
        FileSigningStageSettings { FileNameAttribute: { } a } when string.IsNullOrWhiteSpace(a) =>
            ["file name attribute must be null or not empty"],
        FileSigningStageSettings => [],
        _ => [$"expected {nameof(FileSigningStageSettings)}, got {settings?.GetType().Name ?? "null"}"],
    };

    /// <summary>
    /// Файл документа из атрибута: <paramref name="fileName"/> — имя файла без каталогов (под ним файл лежит в каталогах
    /// подписания), <paramref name="sourcePath"/> — полный путь из атрибута или <c>null</c>, если в атрибуте только имя
    /// и файл надо искать в <see cref="FileSigningOptions.SourceDirectory"/>. Относительный путь с каталогами — ошибка.
    /// </summary>
    public static bool TryGetFile(
        StageContext stage, out string fileName, out string? sourcePath, out StageOutcome failure)
    {
        sourcePath = null;
        if (!TryGetFileName(stage, out fileName, out var value, out failure))
        {
            return false;
        }

        if (value == fileName)
        {
            return true;
        }

        if (!Path.IsPathFullyQualified(value))
        {
            failure = new StageOutcome.Failed(
                $"Document file name '{value}' must be a plain file name or an absolute path to a file.");
            return false;
        }

        sourcePath = Path.GetFullPath(value);
        return true;
    }

    /// <summary>
    /// Имя файла документа: <paramref name="fileName"/> — имя без каталогов, <paramref name="value"/> — значение поля или
    /// атрибута как есть (только имя или путь к файлу).
    /// </summary>
    public static bool TryGetFileName(
        StageContext stage, out string fileName, out string value, out StageOutcome failure)
    {
        var settings = stage.GetSettings<FileSigningStageSettings>();
        fileName = "";
        value = "";
        failure = null!;

        string? raw;
        if (settings.FileNameAttribute is null)
        {
            raw = stage.Document.FileName;
            if (raw is null)
            {
                failure = new StageOutcome.Failed($"Document '{stage.Document.ExternalDocId}' has no file name.");
                return false;
            }
        }
        else
        {
            try
            {
                raw = stage.Document.GetString(settings.FileNameAttribute);
            }
            catch (DocumentAttributeException ex)
            {
                failure = new StageOutcome.Failed(ex.Message);
                return false;
            }
        }

        // Во вьюхе имя может лежать с полным путём (\\share\path\doc.pdf). Разделители обоих видов — независимо от ОС,
        // на которой запущен сервис.
        var name = raw?[(raw.LastIndexOfAny(['/', '\\']) + 1)..];
        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || Path.GetFileName(name) != name)
        {
            failure = new StageOutcome.Failed($"Document file name '{raw}' must be a file name or a path to a file.");
            return false;
        }

        fileName = name;
        value = raw!;
        return true;
    }

    /// <summary>
    /// Выполняет файловые операции с тайм-аутом: зависший вызов сетевой файловой системы не должен держать аренду.
    /// </summary>
    public static async Task RunAsync(
        StageContext stage, TimeSpan timeout, Action action, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(action, cancellationToken).WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"File operations of stage '{stage.StageKey}' did not finish within {timeout}.", ex);
        }
    }

    public static string Data(string fileName) => JsonSerializer.Serialize(new { fileName });
}
