using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace Invest.Sign.Router.Infrastructure.Smb;

/// <summary>Параметры подключения к общему ресурсу SMB.</summary>
/// <param name="Server">Имя или адрес сервера (порт 445, SMB2/3).</param>
/// <param name="Share">Имя общего ресурса.</param>
/// <param name="Domain">Домен учётной записи; пустая строка — локальная учётная запись сервера.</param>
/// <param name="UserName">Имя пользователя; пустая строка — анонимный вход.</param>
/// <param name="Password">Пароль.</param>
/// <param name="ResponseTimeout">Сколько ждать ответа сервера на один запрос.</param>
public sealed record SmbConnection(
    string Server, string Share, string Domain, string UserName, string Password, TimeSpan ResponseTimeout)
{
    // Пароль не должен попадать в логи через ToString записи.
    public override string ToString() => $@"\\{Server}\{Share} ({(Domain.Length > 0 ? Domain + @"\" : "")}{UserName})";
}

/// <summary>
/// Файловые операции на одном общем ресурсе SMB. Пути — относительно корня ресурса, разделитель <c>\</c>
/// (см. <see cref="SmbPath"/>). Ошибки протокола — <see cref="SmbException"/>; отсутствующий файл, где он нужен, —
/// <see cref="FileNotFoundException"/>.
/// </summary>
public interface ISmbClient : IDisposable
{
    /// <summary>Есть ли файл (не каталог) по пути.</summary>
    bool FileExists(string path);

    /// <summary>
    /// Файл дописан: его удаётся открыть на чтение без совместного доступа. <c>false</c> — файл ещё открыт другим
    /// процессом.
    /// </summary>
    bool IsFileComplete(string path);

    /// <summary>Создаёт каталог со всеми недостающими родительскими; существующий каталог не ошибка.</summary>
    void CreateDirectory(string path);

    /// <summary>Переименовывает (перемещает) файл в пределах ресурса.</summary>
    /// <exception cref="FileNotFoundException">Исходного файла нет.</exception>
    /// <exception cref="IOException">Целевой файл существует, а <paramref name="overwrite"/> = <c>false</c>.</exception>
    void MoveFile(string source, string target, bool overwrite);

    /// <summary>Читает файл целиком.</summary>
    /// <exception cref="FileNotFoundException">Файла нет.</exception>
    byte[] ReadAllBytes(string path);
}

/// <summary>
/// Клиент SMB на SMBLibrary: подключается к серверу, входит и подключает общий ресурс при создании
/// (<see cref="Connect"/>), отключается при <see cref="Dispose"/>. Вся работа с SMBLibrary — только здесь.
/// </summary>
/// <remarks>
/// Не потокобезопасен: экземпляр рассчитан на одну последовательность операций (один шаг этапа). SMBLibrary
/// синхронна; зависание каждого запроса ограничено <see cref="SmbConnection.ResponseTimeout"/>.
/// </remarks>
public sealed class SmbClient : ISmbClient
{
    private const ShareAccess AnyShare = ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete;
    private const CreateOptions FileOptions = CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT;

    private readonly SMB2Client _client;
    private readonly ISMBFileStore _store;
    private readonly string _name;
    private bool _disposed;

    private SmbClient(SMB2Client client, ISMBFileStore store, string name)
    {
        _client = client;
        _store = store;
        _name = name;
    }

    /// <summary>Подключается к ресурсу.</summary>
    /// <exception cref="SmbException">Сервер недоступен, вход отклонён или ресурс не подключился.</exception>
    public static SmbClient Connect(SmbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var name = $@"\\{connection.Server}\{connection.Share}";
        var client = new SMB2Client((int)Math.Ceiling(connection.ResponseTimeout.TotalMilliseconds));
        try
        {
            if (!client.Connect(connection.Server, SMBTransportType.DirectTCPTransport))
            {
                throw new SmbException($"Cannot connect to SMB server '{connection.Server}'.");
            }

            var status = client.Login(connection.Domain, connection.UserName, connection.Password);
            if (status != NTStatus.STATUS_SUCCESS)
            {
                throw new SmbException(
                    $"Login to SMB server '{connection.Server}' as '{connection.UserName}' failed.", status);
            }

            var store = client.TreeConnect(connection.Share, out status);
            if (status != NTStatus.STATUS_SUCCESS || store is null)
            {
                client.Logoff();
                throw new SmbException($"Cannot connect to SMB share '{name}'.", status);
            }

            return new SmbClient(client, store, name);
        }
        catch
        {
            client.Disconnect();
            throw;
        }
    }

    public bool FileExists(string path)
    {
        // Открытие только на чтение атрибутов не конфликтует с чужими открытиями файла.
        var status = _store.CreateFile(
            out var handle, out _, path,
            (AccessMask)FileAccessMask.FILE_READ_ATTRIBUTES | AccessMask.SYNCHRONIZE,
            FileAttributes.Normal, AnyShare, CreateDisposition.FILE_OPEN, FileOptions, null);
        if (status == NTStatus.STATUS_SUCCESS)
        {
            _store.CloseFile(handle);
            return true;
        }

        return IsNotFound(status) ? false : throw Error("check file", path, status);
    }

    public bool IsFileComplete(string path)
    {
        var status = _store.CreateFile(
            out var handle, out _, path, AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
            FileAttributes.Normal, ShareAccess.None, CreateDisposition.FILE_OPEN, FileOptions, null);
        if (status == NTStatus.STATUS_SUCCESS)
        {
            _store.CloseFile(handle);
            return true;
        }

        return status == NTStatus.STATUS_SHARING_VIOLATION ? false : throw Error("open file", path, status);
    }

    public void CreateDirectory(string path)
    {
        var current = "";
        foreach (var segment in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = SmbPath.Combine(current, segment);
            var status = _store.CreateFile(
                out var handle, out _, current,
                (AccessMask)DirectoryAccessMask.FILE_LIST_DIRECTORY | AccessMask.SYNCHRONIZE,
                FileAttributes.Directory, ShareAccess.Read | ShareAccess.Write, CreateDisposition.FILE_OPEN_IF,
                CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT, null);
            if (status != NTStatus.STATUS_SUCCESS)
            {
                throw Error("create directory", current, status);
            }

            _store.CloseFile(handle);
        }
    }

    public void MoveFile(string source, string target, bool overwrite)
    {
        var status = _store.CreateFile(
            out var handle, out _, source, AccessMask.DELETE | AccessMask.SYNCHRONIZE,
            FileAttributes.Normal, AnyShare, CreateDisposition.FILE_OPEN, FileOptions, null);
        if (status != NTStatus.STATUS_SUCCESS)
        {
            throw Error("open file for move", source, status);
        }

        try
        {
            // В SMB2 новое имя задаётся от корня ресурса, поэтому так же переносится и в другой каталог.
            status = _store.SetFileInformation(
                handle, new FileRenameInformationType2 { FileName = target, ReplaceIfExists = overwrite });
            if (status != NTStatus.STATUS_SUCCESS)
            {
                throw status == NTStatus.STATUS_OBJECT_NAME_COLLISION
                    ? new IOException($"Cannot move '{source}' on '{_name}': file '{target}' already exists.")
                    : Error($"move file to '{target}'", source, status);
            }
        }
        finally
        {
            _store.CloseFile(handle);
        }
    }

    public byte[] ReadAllBytes(string path)
    {
        var status = _store.CreateFile(
            out var handle, out _, path, AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
            FileAttributes.Normal, ShareAccess.Read, CreateDisposition.FILE_OPEN, FileOptions, null);
        if (status != NTStatus.STATUS_SUCCESS)
        {
            throw Error("open file", path, status);
        }

        try
        {
            using var buffer = new MemoryStream();
            var chunk = (int)_client.MaxReadSize;
            while (true)
            {
                status = _store.ReadFile(out var data, handle, buffer.Length, chunk);
                if (status == NTStatus.STATUS_END_OF_FILE || (status == NTStatus.STATUS_SUCCESS && data.Length == 0))
                {
                    return buffer.ToArray();
                }

                if (status != NTStatus.STATUS_SUCCESS)
                {
                    throw Error("read file", path, status);
                }

                buffer.Write(data);
            }
        }
        finally
        {
            _store.CloseFile(handle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _store.Disconnect();
            _client.Logoff();
        }
        catch (Exception)
        {
            // Соединение уже могло оборваться: освобождать на сервере нечего, сокет закроет Disconnect.
        }
        finally
        {
            _client.Disconnect();
        }
    }

    private static bool IsNotFound(NTStatus status) =>
        status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND
            or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND
            or NTStatus.STATUS_NO_SUCH_FILE;

    private Exception Error(string operation, string path, NTStatus status) =>
        IsNotFound(status)
            ? new FileNotFoundException($"File '{path}' is not found on '{_name}'.", path)
            : new SmbException($"Cannot {operation} '{path}' on '{_name}'.", status);
}

/// <summary>Операция SMB завершилась ошибкой; техническая ошибка, которую движок повторяет.</summary>
public sealed class SmbException : IOException
{
    public SmbException(string message)
        : base(message)
    {
    }

    public SmbException(string message, NTStatus status)
        : base($"{message} Status: {status}.")
    {
        Status = status;
    }

    /// <summary>Код ответа сервера; null — ошибка до ответа (например, нет соединения).</summary>
    public NTStatus? Status { get; }
}
