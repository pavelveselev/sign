namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>Каталоги, по которым проходит файл документа при подписании через каталоги.</summary>
public sealed class FileSigningOptions
{
    public const string SectionName = "FileSigning";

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

    /// <summary>Максимальное время одной файловой операции. Должно быть меньше <c>Engine:LeaseDuration</c>.</summary>
    public TimeSpan IoTimeout { get; set; } = TimeSpan.FromMinutes(1);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var directories = new (string Name, string Value)[]
        {
            (nameof(SourceDirectory), SourceDirectory),
            (nameof(SigningDirectory), SigningDirectory),
            (nameof(SignedDirectory), SignedDirectory),
            (nameof(FinalDirectory), FinalDirectory),
        };
        foreach (var (name, value) in directories)
        {
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
            {
                errors.Add($"{name} must be an absolute path, got '{value}'.");
            }
        }

        var distinct = directories
            .Where(d => !string.IsNullOrWhiteSpace(d.Value) && Path.IsPathFullyQualified(d.Value))
            .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.Value)))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Count();
        if (errors.Count == 0 && distinct != directories.Length)
        {
            errors.Add("Source, signing, signed and final directories must be different.");
        }

        if (string.IsNullOrWhiteSpace(SignatureSuffix) || SignatureSuffix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errors.Add($"{nameof(SignatureSuffix)} must be a non-empty file name suffix, got '{SignatureSuffix}'.");
        }

        if (IoTimeout <= TimeSpan.Zero)
        {
            errors.Add($"{nameof(IoTimeout)} must be positive.");
        }

        return errors;
    }
}
