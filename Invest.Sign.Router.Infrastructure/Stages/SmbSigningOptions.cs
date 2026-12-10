using Invest.Sign.Router.Infrastructure.Smb;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Общий ресурс SMB и каталоги на нём, по которым проходит файл документа при подписании через SMB. Каталоги — пути
/// относительно корня ресурса (<c>in\signing</c>); разделители <c>\</c> и <c>/</c> равноправны.
/// </summary>
public sealed class SmbSigningOptions
{
    public const string SectionName = "SmbSigning";

    /// <summary>Имя или адрес сервера SMB (порт 445).</summary>
    public string Server { get; set; } = "";

    /// <summary>Имя общего ресурса на сервере.</summary>
    public string Share { get; set; } = "";

    /// <summary>Домен учётной записи; пусто — локальная учётная запись сервера.</summary>
    public string Domain { get; set; } = "";

    /// <summary>Имя пользователя; пусто — анонимный вход.</summary>
    public string UserName { get; set; } = "";

    /// <summary>Пароль. Не храните в репозитории.</summary>
    public string Password { get; set; } = "";

    /// <summary>Откуда берётся файл документа по имени из вьюхи входящих документов.</summary>
    public string SourceDirectory { get; set; } = "";

    /// <summary>Куда файл перемещается на подписание; этот каталог читает ПО подписания.</summary>
    public string SigningDirectory { get; set; } = "";

    /// <summary>Куда ПО подписания кладёт подписанный файл и файл подписи.</summary>
    public string SignedDirectory { get; set; } = "";

    /// <summary>Куда сервис перемещает подписанный файл и подпись по завершении.</summary>
    public string FinalDirectory { get; set; } = "";

    /// <summary>Суффикс файла подписи: подпись файла <c>doc.pdf</c> — <c>doc.pdf.sig</c>.</summary>
    public string SignatureSuffix { get; set; } = ".sig";

    /// <summary>Сколько ждать ответа сервера на один запрос SMB.</summary>
    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Максимальное время операций одного шага, включая подключение. Должно быть меньше <c>Engine:LeaseDuration</c>.
    /// </summary>
    public TimeSpan IoTimeout { get; set; } = TimeSpan.FromMinutes(1);

    public SmbConnection ToConnection() => new(Server, Share, Domain, UserName, Password, ResponseTimeout);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Server) || Server.IndexOfAny(['/', '\\']) >= 0)
        {
            errors.Add($"{nameof(Server)} must be a host name or an address, got '{Server}'.");
        }

        if (!SmbPath.IsValidName(Share))
        {
            errors.Add($"{nameof(Share)} must be a share name, got '{Share}'.");
        }

        var directories = new (string Name, string Value)[]
        {
            (nameof(SourceDirectory), SourceDirectory),
            (nameof(SigningDirectory), SigningDirectory),
            (nameof(SignedDirectory), SignedDirectory),
            (nameof(FinalDirectory), FinalDirectory),
        };
        foreach (var (name, value) in directories)
        {
            if (SmbPath.Normalize(value) is null)
            {
                errors.Add($"{name} must be a non-empty path inside the share, got '{value}'.");
            }
        }

        if (errors.Count == 0
            && directories.Select(d => SmbPath.Normalize(d.Value)).Distinct(SmbPath.Comparer).Count() != directories.Length)
        {
            errors.Add("Source, signing, signed and final directories must be different.");
        }

        if (string.IsNullOrWhiteSpace(SignatureSuffix) || SmbPath.Normalize(SignatureSuffix) != SignatureSuffix)
        {
            errors.Add($"{nameof(SignatureSuffix)} must be a non-empty file name suffix, got '{SignatureSuffix}'.");
        }

        if (ResponseTimeout <= TimeSpan.Zero || ResponseTimeout.TotalMilliseconds > int.MaxValue)
        {
            errors.Add($"{nameof(ResponseTimeout)} must be positive.");
        }

        if (IoTimeout <= TimeSpan.Zero)
        {
            errors.Add($"{nameof(IoTimeout)} must be positive.");
        }

        return errors;
    }
}
