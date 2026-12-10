using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;
using Invest.Sign.Router.Infrastructure.Smb;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Этап ожидания: ждёт подписанный файл и подпись на общем ресурсе SMB (<see cref="SmbWaitSignedStageHandler"/>),
/// переносит их в финальный каталог и сохраняет подпись в базе. Ресурс и каталоги — секция <c>SmbSigning</c>.
/// </summary>
public abstract class SmbWaitSignedStage : RouteStage<SmbWaitSignedStageHandler>
{
    /// <summary>Сколько ждать подписанный файл. У этапа ожидания срок обязателен.</summary>
    public abstract override TimeSpan? Timeout { get; }

    /// <summary>
    /// Атрибут документа (ключ JSON <c>attributes</c> — дополнительная колонка вьюхи) с именем файла; null — поле
    /// <see cref="Core.Model.DocumentContext.FileName"/> (базовая колонка <c>file_name</c>).
    /// </summary>
    protected virtual string? FileNameAttribute => null;

    public sealed override object? Settings => new FileSigningStageSettings(FileNameAttribute);
}

/// <summary>
/// Ждёт, пока ПО подписания положит файл и подпись (<c>{имя}{SignatureSuffix}</c>) в
/// <see cref="SmbSigningOptions.SignedDirectory"/> на ресурсе SMB, затем перемещает оба в
/// <see cref="SmbSigningOptions.FinalDirectory"/> и возвращает подпись движку, который сохраняет её в базе. Аналог
/// <see cref="WaitSignedStageHandler"/> для SMB; работа с ресурсом — <see cref="ISmbClient"/>.
/// </summary>
/// <remarks>
/// Каждый шаг открывает своё подключение к ресурсу. Идемпотентен: если файл и подпись перенесены лишь частично, повтор
/// доносит остальное. Файл, ещё открытый ПО подписания, не трогается: этап продолжает ждать. По истечении срока этапа
/// файлы не перемещаются: решение о них остаётся за оператором.
/// </remarks>
public sealed class SmbWaitSignedStageHandler : IStageHandler
{
    private readonly SmbSigningSettings _settings;
    private readonly Func<ISmbClient> _connect;

    public SmbWaitSignedStageHandler(SmbSigningOptions options)
        : this(options, () => SmbClient.Connect(options.ToConnection()))
    {
    }

    /// <summary>Точка подмены для тестов: заменяет подключение к реальному ресурсу.</summary>
    internal SmbWaitSignedStageHandler(SmbSigningOptions options, Func<ISmbClient> connect)
    {
        _settings = new SmbSigningSettings(options);
        _connect = connect;
    }

    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        // Путь к файлу из атрибута не нужен: подписанный файл лежит в каталогах подписания под своим именем.
        if (!_settings.TryGetFile(stage, out var fileName, out _, out var failure))
        {
            return failure;
        }

        var signatureName = fileName + _settings.Suffix;
        byte[]? signature = null;
        await FileSigningSupport.RunAsync(stage, _settings.Timeout, () =>
        {
            using var smb = _connect();
            var pending = new List<string>();
            foreach (var name in new[] { fileName, signatureName })
            {
                var signed = SmbPath.Combine(_settings.Signed, name);
                if (smb.FileExists(signed))
                {
                    if (!smb.IsFileComplete(signed))
                    {
                        return;
                    }

                    pending.Add(name);
                }
                else if (!smb.FileExists(SmbPath.Combine(_settings.Final, name)))
                {
                    // Файл или подпись ещё не появились.
                    return;
                }
            }

            smb.CreateDirectory(_settings.Final);
            foreach (var name in pending)
            {
                // Перезапись: в финальном каталоге может остаться копия, положенная вручную или прерванным шагом.
                smb.MoveFile(SmbPath.Combine(_settings.Signed, name), SmbPath.Combine(_settings.Final, name), overwrite: true);
            }

            signature = smb.ReadAllBytes(SmbPath.Combine(_settings.Final, signatureName));
        }, cancellationToken);

        return signature is null
            ? new StageOutcome.Waiting()
            : new StageOutcome.Done(
                Data: FileSigningSupport.Data(fileName), File: new StageFile(signatureName, Content: signature));
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) => FileSigningSupport.ValidateSettings(settings);
}
