using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Model;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>Настройки этапов подписания через каталоги.</summary>
/// <param name="FileNameAttribute">Атрибут документа с именем файла (только имя, без каталогов).</param>
public sealed record FileSigningStageSettings(string FileNameAttribute = "file_name");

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
        FileSigningStageSettings { FileNameAttribute: var a } when string.IsNullOrWhiteSpace(a) =>
            ["file name attribute must not be empty"],
        FileSigningStageSettings => [],
        _ => [$"expected {nameof(FileSigningStageSettings)}, got {settings?.GetType().Name ?? "null"}"],
    };

    /// <summary>Имя файла из атрибута документа: только имя, без каталогов и относительных сегментов.</summary>
    public static bool TryGetFileName(StageContext stage, out string fileName, out StageOutcome failure)
    {
        var settings = stage.GetSettings<FileSigningStageSettings>();
        fileName = "";
        failure = null!;

        string? value;
        try
        {
            value = stage.Document.GetString(settings.FileNameAttribute);
        }
        catch (DocumentAttributeException ex)
        {
            failure = new StageOutcome.Failed(ex.Message);
            return false;
        }

        if (string.IsNullOrWhiteSpace(value)
            || value is "." or ".."
            || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || value.Contains('/') || value.Contains('\\')
            || Path.GetFileName(value) != value)
        {
            failure = new StageOutcome.Failed($"Document file name '{value}' must be a plain file name.");
            return false;
        }

        fileName = value;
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
