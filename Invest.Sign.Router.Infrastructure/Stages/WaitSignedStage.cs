using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Этап ожидания: ждёт подписанный файл и подпись (<see cref="WaitSignedStageHandler"/>), переносит их в финальный
/// каталог и сохраняет подпись в базе. Каталоги — секция <c>FileSigning</c>.
/// </summary>
public abstract class WaitSignedStage : RouteStage<WaitSignedStageHandler>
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
/// <see cref="FileSigningOptions.SignedDirectory"/>, затем перемещает оба в
/// <see cref="FileSigningOptions.FinalDirectory"/> и возвращает подпись движку, который сохраняет её в базе.
/// </summary>
/// <remarks>
/// Идемпотентен: если файл и подпись перенесены лишь частично, повтор доносит остальное. Файл, ещё открытый на запись
/// ПО подписания, не трогается: этап продолжает ждать. По истечении срока этапа файлы не перемещаются: решение о них
/// остаётся за оператором.
/// </remarks>
public sealed class WaitSignedStageHandler : IStageHandler
{
    private const int BufferSize = 81920;

    private readonly string _signed;
    private readonly string _final;
    private readonly string _suffix;
    private readonly TimeSpan _timeout;

    public WaitSignedStageHandler(FileSigningOptions options)
    {
        FileSigningSupport.EnsureValid(options);
        _signed = Path.GetFullPath(options.SignedDirectory);
        _final = Path.GetFullPath(options.FinalDirectory);
        _suffix = options.SignatureSuffix;
        _timeout = options.IoTimeout;
    }

    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        if (!FileSigningSupport.TryGetFile(stage, out var fileName, out _, out var failure))
        {
            return failure;
        }

        var signatureName = fileName + _suffix;
        byte[]? signature = null;
        await FileSigningSupport.RunAsync(stage, _timeout, () =>
        {
            var names = new[] { fileName, signatureName };
            var pending = new List<string>();
            foreach (var name in names)
            {
                if (File.Exists(Path.Combine(_signed, name)))
                {
                    if (!IsComplete(Path.Combine(_signed, name)))
                    {
                        return;
                    }

                    pending.Add(name);
                }
                else if (!File.Exists(Path.Combine(_final, name)))
                {
                    // Файл или подпись ещё не появились.
                    return;
                }
            }

            Directory.CreateDirectory(_final);
            foreach (var name in pending)
            {
                // Перезапись: в финальном каталоге может остаться копия от прерванного перемещения между томами.
                File.Move(Path.Combine(_signed, name), Path.Combine(_final, name), overwrite: true);
            }

            signature = File.ReadAllBytes(Path.Combine(_final, signatureName));
        }, cancellationToken);

        return signature is null
            ? new StageOutcome.Waiting()
            : new StageOutcome.Done(
                Data: FileSigningSupport.Data(fileName), File: new StageFile(signatureName, Content: signature));
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) => FileSigningSupport.ValidateSettings(settings);

    /// <summary>Файл дописан: его удаётся открыть монопольно.</summary>
    private static bool IsComplete(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, BufferSize);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
