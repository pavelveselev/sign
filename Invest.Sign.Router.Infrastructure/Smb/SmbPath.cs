namespace Invest.Sign.Router.Infrastructure.Smb;

/// <summary>
/// Пути внутри общего ресурса SMB: относительно корня ресурса, разделитель <c>\</c>, без начального и конечного
/// разделителя. Не зависят от ОС, на которой запущен сервис.
/// </summary>
public static class SmbPath
{
    private static readonly char[] InvalidChars = ['"', '*', ':', '<', '>', '?', '|', '/', '\\'];

    /// <summary>Сравнение путей: имена на ресурсах SMB, как правило, нечувствительны к регистру.</summary>
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Приводит путь каталога внутри ресурса к виду <c>a\b</c>: принимает оба вида разделителей, убирает начальные,
    /// конечные и повторные. <c>null</c> — путь пустой или содержит недопустимый сегмент (<c>.</c>, <c>..</c>, запрещённые
    /// символы).
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (path is null)
        {
            return null;
        }

        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && segments.All(IsValidName) ? string.Join('\\', segments) : null;
    }

    /// <summary>Допустимое имя файла или каталога SMB.</summary>
    public static bool IsValidName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not "." and not ".."
        && !name.EndsWith(' ')
        && !name.EndsWith('.')
        && name.IndexOfAny(InvalidChars) < 0
        && !name.Any(char.IsControl);

    public static string Combine(string directory, string name) => directory.Length == 0 ? name : directory + @"\" + name;

    /// <summary>
    /// Разбирает путь UNC (<c>\\server\share\dir\file</c>, допускается и <c>/</c>) на этом сервере и ресурсе в путь
    /// внутри ресурса.
    /// </summary>
    /// <returns><c>false</c> и причина в <paramref name="error"/>, если путь не UNC или ведёт на другой сервер или ресурс.</returns>
    public static bool TryGetSharePath(string uncPath, string server, string share, out string path, out string error)
    {
        path = "";
        error = "";
        var normalized = uncPath.Replace('/', '\\');
        if (!normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            error = $"Document file name '{uncPath}' must be a plain file name or a UNC path (\\\\server\\share\\...).";
            return false;
        }

        var parts = normalized[2..].Split('\\', 3);
        if (parts.Length < 3
            || !Comparer.Equals(parts[0], server)
            || !Comparer.Equals(parts[1], share))
        {
            error = $@"Document file '{uncPath}' is not on the share \\{server}\{share}.";
            return false;
        }

        var relative = Normalize(parts[2]);
        if (relative is null)
        {
            error = $"Document file name '{uncPath}' is not a valid path to a file.";
            return false;
        }

        path = relative;
        return true;
    }
}
