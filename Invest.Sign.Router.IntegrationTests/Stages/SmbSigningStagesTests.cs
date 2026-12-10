using System.Text;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.Infrastructure.Smb;
using Invest.Sign.Router.Infrastructure.Stages;

namespace Invest.Sign.Router.IntegrationTests.Stages;

/// <summary>Логика этапов подписания через SMB на ресурсе в памяти; сервер SMB не нужен.</summary>
public sealed class SmbSigningStagesTests
{
    private readonly InMemorySmb _smb = new();
    private readonly SmbSigningOptions _options = new()
    {
        Server = "files.local",
        Share = "docs",
        SourceDirectory = "in/source",
        SigningDirectory = @"\in\signing\",
        SignedDirectory = @"out\signed",
        FinalDirectory = @"out\final",
    };

    private readonly SmbSendToSigningStageHandler _send;
    private readonly SmbWaitSignedStageHandler _wait;

    public SmbSigningStagesTests()
    {
        _send = new SmbSendToSigningStageHandler(_options, _smb.Connect);
        _wait = new SmbWaitSignedStageHandler(_options, _smb.Connect);
    }

    [Fact]
    public async Task Send_moves_file_from_source_to_signing_directory()
    {
        _smb.Write(@"in\source\doc.pdf", "content");

        var done = Assert.IsType<StageOutcome.Done>(await _send.ExecuteAsync(Stage(), default));

        Assert.Equal("""{"fileName":"doc.pdf"}""", done.Data);
        Assert.False(_smb.Exists(@"in\source\doc.pdf"));
        Assert.Equal("content", _smb.Read(@"in\signing\doc.pdf"));
        Assert.Equal(0, _smb.OpenConnections);
    }

    [Fact]
    public async Task Repeated_send_after_move_is_a_no_op()
    {
        _smb.Write(@"in\source\doc.pdf", "content");
        await _send.ExecuteAsync(Stage(), default);

        Assert.IsType<StageOutcome.Done>(await _send.ExecuteAsync(Stage(), default));
        Assert.True(_smb.Exists(@"in\signing\doc.pdf"));
    }

    [Fact]
    public async Task Send_without_source_file_is_a_technical_error()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => _send.ExecuteAsync(Stage(), default));
        Assert.Equal(0, _smb.OpenConnections);
    }

    [Theory]
    [InlineData(@"\\files.local\docs\elsewhere\doc.pdf")]
    [InlineData("//FILES.LOCAL/Docs/elsewhere/doc.pdf")]
    public async Task Send_takes_file_by_unc_path_on_the_same_share(string path)
    {
        _smb.Write(@"elsewhere\doc.pdf", "content");
        _smb.Write(@"in\source\doc.pdf", "other");

        Assert.IsType<StageOutcome.Done>(await _send.ExecuteAsync(Stage(path), default));

        Assert.False(_smb.Exists(@"elsewhere\doc.pdf"));
        Assert.True(_smb.Exists(@"in\source\doc.pdf"));
        Assert.Equal("content", _smb.Read(@"in\signing\doc.pdf"));
    }

    [Theory]
    [InlineData(@"\\other\docs\doc.pdf")]
    [InlineData(@"\\files.local\other\doc.pdf")]
    [InlineData(@"C:\docs\doc.pdf")]
    [InlineData("sub/doc.pdf")]
    [InlineData(@"\\files.local\docs\")]
    [InlineData("doc?.pdf")]
    [InlineData("..")]
    [InlineData(null)]
    public async Task Invalid_file_name_or_foreign_path_fails_the_stage(string? fileName)
    {
        Assert.IsType<StageOutcome.Failed>(await _send.ExecuteAsync(Stage(fileName), default));
        Assert.IsType<StageOutcome.Failed>(await _wait.ExecuteAsync(Stage(fileName), default));
    }

    [Fact]
    public async Task Wait_waits_until_both_file_and_signature_appear()
    {
        _smb.Write(@"out\signed\doc.pdf", "signed");

        Assert.IsType<StageOutcome.Waiting>(await _wait.ExecuteAsync(Stage(), default));
        Assert.True(_smb.Exists(@"out\signed\doc.pdf"));
    }

    [Fact]
    public async Task Wait_moves_file_and_signature_to_final_directory_and_returns_signature()
    {
        _smb.Write(@"out\signed\doc.pdf", "signed");
        _smb.Write(@"out\signed\doc.pdf.sig", "signature");

        var done = Assert.IsType<StageOutcome.Done>(await _wait.ExecuteAsync(Stage(), default));

        Assert.Equal("doc.pdf.sig", done.File!.FileRef);
        Assert.Equal("signature"u8.ToArray(), done.File.Content);
        Assert.False(_smb.Exists(@"out\signed\doc.pdf"));
        Assert.Equal("signed", _smb.Read(@"out\final\doc.pdf"));
        Assert.True(_smb.Exists(@"out\final\doc.pdf.sig"));
    }

    [Fact]
    public async Task Wait_after_partial_move_completes_the_move()
    {
        _smb.Write(@"out\final\doc.pdf", "signed");
        _smb.Write(@"out\signed\doc.pdf.sig", "signature");

        var done = Assert.IsType<StageOutcome.Done>(await _wait.ExecuteAsync(Stage(), default));

        Assert.Equal("signature"u8.ToArray(), done.File!.Content);
        Assert.False(_smb.Exists(@"out\signed\doc.pdf.sig"));
    }

    [Fact]
    public async Task Wait_does_not_touch_a_file_that_is_still_being_written()
    {
        _smb.Write(@"out\signed\doc.pdf", "signed");
        _smb.Write(@"out\signed\doc.pdf.sig", "signature", locked: true);

        Assert.IsType<StageOutcome.Waiting>(await _wait.ExecuteAsync(Stage(), default));
        Assert.True(_smb.Exists(@"out\signed\doc.pdf"));
    }

    [Fact]
    public void Options_require_server_share_and_distinct_directories()
    {
        var options = new SmbSigningOptions
        {
            Server = "",
            Share = @"a\b",
            SourceDirectory = "in",
            SigningDirectory = "IN/",
            SignedDirectory = "..",
            FinalDirectory = "final",
        };

        var errors = options.Validate();
        Assert.Contains(errors, e => e.StartsWith("Server must be"));
        Assert.Contains(errors, e => e.StartsWith("Share must be"));
        Assert.Contains(errors, e => e.StartsWith("SignedDirectory must be"));

        options.Server = "files.local";
        options.Share = "docs";
        options.SignedDirectory = "signed";
        Assert.Equal(["Source, signing, signed and final directories must be different."], options.Validate());
    }

    [Fact]
    public void Connection_description_does_not_contain_the_password()
    {
        var connection = new SmbConnection("files.local", "docs", "CORP", "svc", "secret", TimeSpan.FromSeconds(5));
        Assert.DoesNotContain("secret", connection.ToString());
    }

    private static StageContext Stage(string? fileName = "doc.pdf") =>
        new(1, 2, "sign", "req-1",
            new DocumentContext("doc-1", "document", null, null, fileName),
            new FileSigningStageSettings(),
            null);

    /// <summary>Ресурс SMB в памяти: файлы по путям внутри ресурса, каталоги не моделируются.</summary>
    private sealed class InMemorySmb
    {
        private readonly Dictionary<string, (byte[] Content, bool Locked)> _files = new(SmbPath.Comparer);

        public int OpenConnections { get; private set; }

        public ISmbClient Connect()
        {
            OpenConnections++;
            return new Client(this);
        }

        public void Write(string path, string content, bool locked = false) =>
            _files[path] = (Encoding.UTF8.GetBytes(content), locked);

        public bool Exists(string path) => _files.ContainsKey(path);

        public string Read(string path) => Encoding.UTF8.GetString(_files[path].Content);

        private sealed class Client(InMemorySmb share) : ISmbClient
        {
            private readonly Dictionary<string, (byte[] Content, bool Locked)> _files = share._files;

            public bool FileExists(string path) => _files.ContainsKey(path);

            public bool IsFileComplete(string path) => !Get(path).Locked;

            public void CreateDirectory(string path)
            {
            }

            public void MoveFile(string source, string target, bool overwrite)
            {
                var file = Get(source);
                if (!overwrite && _files.ContainsKey(target))
                {
                    throw new IOException($"File '{target}' already exists.");
                }

                _files[target] = file;
                _files.Remove(source);
            }

            public byte[] ReadAllBytes(string path) => Get(path).Content;

            public void Dispose() => share.OpenConnections--;

            private (byte[] Content, bool Locked) Get(string path) =>
                _files.TryGetValue(path, out var file) ? file : throw new FileNotFoundException(path, path);
        }
    }
}
