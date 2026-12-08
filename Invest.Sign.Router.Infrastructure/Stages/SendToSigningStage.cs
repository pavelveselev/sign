using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Этап-действие: передаёт файл документа на подписание (<see cref="SendToSigningStageHandler"/>) и сразу завершается.
/// Результата ждёт отдельный этап — <see cref="WaitSignedStage"/>. Каталоги — секция <c>FileSigning</c>.
/// </summary>
public abstract class SendToSigningStage : RouteStage<SendToSigningStageHandler>
{
    /// <summary>
    /// Атрибут документа (ключ JSON <c>attributes</c> — дополнительная колонка вьюхи) с именем файла; null — поле
    /// <see cref="Core.Model.DocumentContext.FileName"/> (базовая колонка <c>file_name</c>).
    /// </summary>
    protected virtual string? FileNameAttribute => null;

    public sealed override object? Settings => new FileSigningStageSettings(FileNameAttribute);
}

/// <summary>
/// Перемещает файл документа в <see cref="FileSigningOptions.SigningDirectory"/>: по полному пути из атрибута или,
/// если в атрибуте только имя, из <see cref="FileSigningOptions.SourceDirectory"/>.
/// </summary>
/// <remarks>
/// Идемпотентен: если файл уже на подписании, подписан или перенесён в финальный каталог, этап просто завершается.
/// Отсутствие исходного файла — техническая ошибка с повтором (файл мог ещё не доехать); после
/// <c>Engine:MaxAttempts</c> маршрут завершается с <c>ATTEMPTS_EXHAUSTED</c>. Некорректное имя файла — бизнес-ошибка.
/// </remarks>
public sealed class SendToSigningStageHandler : IStageHandler
{
    private readonly string _source;
    private readonly string _signing;
    private readonly string _signed;
    private readonly string _final;
    private readonly TimeSpan _timeout;

    public SendToSigningStageHandler(FileSigningOptions options)
    {
        FileSigningSupport.EnsureValid(options);
        _source = Path.GetFullPath(options.SourceDirectory);
        _signing = Path.GetFullPath(options.SigningDirectory);
        _signed = Path.GetFullPath(options.SignedDirectory);
        _final = Path.GetFullPath(options.FinalDirectory);
        _timeout = options.IoTimeout;
    }

    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        if (!FileSigningSupport.TryGetFile(stage, out var fileName, out var sourcePath, out var failure))
        {
            return failure;
        }

        await FileSigningSupport.RunAsync(stage, _timeout, () =>
        {
            var inSigning = Path.Combine(_signing, fileName);
            if (File.Exists(inSigning)
                || File.Exists(Path.Combine(_signed, fileName))
                || File.Exists(Path.Combine(_final, fileName)))
            {
                // Файл уже передан на подписание (повтор шага) или уже подписан.
                return;
            }

            var source = sourcePath ?? Path.Combine(_source, fileName);
            if (!File.Exists(source))
            {
                throw new FileNotFoundException(
                    sourcePath is null
                        ? $"Document file '{fileName}' is not found in the source directory."
                        : $"Document file '{sourcePath}' is not found.",
                    source);
            }

            Directory.CreateDirectory(_signing);
            File.Move(source, inSigning, overwrite: false);
        }, cancellationToken);

        return new StageOutcome.Done(Data: FileSigningSupport.Data(fileName));
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) => FileSigningSupport.ValidateSettings(settings);
}
