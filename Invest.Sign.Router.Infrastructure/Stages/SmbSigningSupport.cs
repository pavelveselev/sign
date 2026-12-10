using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Infrastructure.Smb;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>Проверенные настройки этапов подписания через SMB: каталоги приведены к виду <see cref="SmbPath"/>.</summary>
internal sealed class SmbSigningSettings
{
    public SmbSigningSettings(SmbSigningOptions options)
    {
        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid SMB signing options: {string.Join(" ", errors)}", nameof(options));
        }

        Server = options.Server;
        Share = options.Share;
        Source = SmbPath.Normalize(options.SourceDirectory)!;
        Signing = SmbPath.Normalize(options.SigningDirectory)!;
        Signed = SmbPath.Normalize(options.SignedDirectory)!;
        Final = SmbPath.Normalize(options.FinalDirectory)!;
        Suffix = options.SignatureSuffix;
        Timeout = options.IoTimeout;
    }

    public string Server { get; }
    public string Share { get; }
    public string Source { get; }
    public string Signing { get; }
    public string Signed { get; }
    public string Final { get; }
    public string Suffix { get; }
    public TimeSpan Timeout { get; }

    /// <summary>
    /// Файл документа из поля или атрибута: <paramref name="fileName"/> — имя без каталогов, <paramref name="sourcePath"/>
    /// — путь внутри ресурса из UNC-пути атрибута или <c>null</c>, если в атрибуте только имя. UNC-путь на другой
    /// сервер или ресурс, как и локальный путь, — ошибка.
    /// </summary>
    public bool TryGetFile(StageContext stage, out string fileName, out string? sourcePath, out StageOutcome failure)
    {
        sourcePath = null;
        if (!FileSigningSupport.TryGetFileName(stage, out fileName, out var value, out failure))
        {
            return false;
        }

        if (!SmbPath.IsValidName(fileName))
        {
            failure = new StageOutcome.Failed($"Document file name '{value}' is not a valid SMB file name.");
            return false;
        }

        if (value == fileName)
        {
            return true;
        }

        if (!SmbPath.TryGetSharePath(value, Server, Share, out var path, out var error))
        {
            failure = new StageOutcome.Failed(error);
            return false;
        }

        sourcePath = path;
        return true;
    }
}
