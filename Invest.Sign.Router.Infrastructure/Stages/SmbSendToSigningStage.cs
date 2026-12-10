using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;
using Invest.Sign.Router.Infrastructure.Smb;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Этап-действие: передаёт файл документа на подписание через общий ресурс SMB
/// (<see cref="SmbSendToSigningStageHandler"/>) и сразу завершается. Результата ждёт отдельный этап —
/// <see cref="SmbWaitSignedStage"/>. Ресурс и каталоги — секция <c>SmbSigning</c>.
/// </summary>
public abstract class SmbSendToSigningStage : RouteStage<SmbSendToSigningStageHandler>
{
    /// <summary>
    /// Атрибут документа (ключ JSON <c>attributes</c> — дополнительная колонка вьюхи) с именем файла; null — поле
    /// <see cref="Core.Model.DocumentContext.FileName"/> (базовая колонка <c>file_name</c>). Значение — только имя
    /// (файл ищется в <see cref="SmbSigningOptions.SourceDirectory"/>) или UNC-путь на том же ресурсе.
    /// </summary>
    protected virtual string? FileNameAttribute => null;

    public sealed override object? Settings => new FileSigningStageSettings(FileNameAttribute);
}

/// <summary>
/// Перемещает файл документа на ресурсе SMB в <see cref="SmbSigningOptions.SigningDirectory"/>: по UNC-пути из атрибута
/// или, если в атрибуте только имя, из <see cref="SmbSigningOptions.SourceDirectory"/>. Аналог
/// <see cref="SendToSigningStageHandler"/> для SMB; работа с ресурсом — <see cref="ISmbClient"/>.
/// </summary>
/// <remarks>
/// Каждый шаг открывает своё подключение к ресурсу. Идемпотентен: если файл уже на подписании, подписан или перенесён в
/// финальный каталог, этап просто завершается. Отсутствие исходного файла и ошибки SMB — технические ошибки с повтором;
/// после <c>Engine:MaxAttempts</c> маршрут завершается с <c>ATTEMPTS_EXHAUSTED</c>. Некорректное имя файла или путь на
/// другой ресурс — бизнес-ошибка.
/// </remarks>
public sealed class SmbSendToSigningStageHandler : IStageHandler
{
    private readonly SmbSigningSettings _settings;
    private readonly Func<ISmbClient> _connect;

    public SmbSendToSigningStageHandler(SmbSigningOptions options)
        : this(options, () => SmbClient.Connect(options.ToConnection()))
    {
    }

    /// <summary>Точка подмены для тестов: заменяет подключение к реальному ресурсу.</summary>
    internal SmbSendToSigningStageHandler(SmbSigningOptions options, Func<ISmbClient> connect)
    {
        _settings = new SmbSigningSettings(options);
        _connect = connect;
    }

    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        if (!_settings.TryGetFile(stage, out var fileName, out var sourcePath, out var failure))
        {
            return failure;
        }

        await FileSigningSupport.RunAsync(stage, _settings.Timeout, () =>
        {
            using var smb = _connect();
            var inSigning = SmbPath.Combine(_settings.Signing, fileName);
            if (smb.FileExists(inSigning)
                || smb.FileExists(SmbPath.Combine(_settings.Signed, fileName))
                || smb.FileExists(SmbPath.Combine(_settings.Final, fileName)))
            {
                // Файл уже передан на подписание (повтор шага) или уже подписан.
                return;
            }

            var source = sourcePath ?? SmbPath.Combine(_settings.Source, fileName);
            if (!smb.FileExists(source))
            {
                throw new FileNotFoundException(
                    sourcePath is null
                        ? $"Document file '{fileName}' is not found in the source directory."
                        : $"Document file '{source}' is not found.",
                    source);
            }

            smb.CreateDirectory(_settings.Signing);
            smb.MoveFile(source, inSigning, overwrite: false);
        }, cancellationToken);

        return new StageOutcome.Done(Data: FileSigningSupport.Data(fileName));
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) => FileSigningSupport.ValidateSettings(settings);
}
