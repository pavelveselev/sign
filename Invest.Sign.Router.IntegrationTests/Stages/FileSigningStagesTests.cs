using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.Infrastructure.Stages;

namespace Invest.Sign.Router.IntegrationTests.Stages;

/// <summary>Тесты файловой системы; Docker не нужен. Каждый тест работает в собственном временном каталоге.</summary>
public sealed class FileSigningStagesTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "sgn-filesign-" + Guid.NewGuid().ToString("N"));
    private readonly FileSigningOptions _options;
    private readonly SendToSigningStageHandler _send;
    private readonly WaitSignedStageHandler _wait;

    public FileSigningStagesTests()
    {
        _options = new FileSigningOptions
        {
            SourceDirectory = Path.Combine(_base, "source"),
            SigningDirectory = Path.Combine(_base, "signing"),
            SignedDirectory = Path.Combine(_base, "signed"),
            FinalDirectory = Path.Combine(_base, "final"),
        };
        Directory.CreateDirectory(_options.SourceDirectory);
        Directory.CreateDirectory(_options.SignedDirectory);
        _send = new SendToSigningStageHandler(_options);
        _wait = new WaitSignedStageHandler(_options);
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    [Fact]
    public async Task Send_moves_file_from_source_to_signing_directory()
    {
        Write(_options.SourceDirectory, "doc.pdf", "content");

        var outcome = await _send.ExecuteAsync(Stage(), default);

        Assert.IsType<StageOutcome.Done>(outcome);
        Assert.False(File.Exists(Path.Combine(_options.SourceDirectory, "doc.pdf")));
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(_options.SigningDirectory, "doc.pdf")));
    }

    [Fact]
    public async Task Repeated_send_after_move_is_a_no_op()
    {
        Write(_options.SourceDirectory, "doc.pdf", "content");
        await _send.ExecuteAsync(Stage(), default);

        var outcome = await _send.ExecuteAsync(Stage(), default);

        Assert.IsType<StageOutcome.Done>(outcome);
        Assert.True(File.Exists(Path.Combine(_options.SigningDirectory, "doc.pdf")));
    }

    [Fact]
    public async Task Send_without_source_file_is_a_technical_error()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => _send.ExecuteAsync(Stage(), default));
    }

    [Fact]
    public async Task Send_takes_file_by_full_path_from_file_name()
    {
        var elsewhere = Path.Combine(_base, "elsewhere");
        Write(elsewhere, "doc.pdf", "content");
        Write(_options.SourceDirectory, "doc.pdf", "other");
        var done = Assert.IsType<StageOutcome.Done>(
            await _send.ExecuteAsync(Stage(Path.Combine(elsewhere, "doc.pdf")), default));

        Assert.Equal("""{"fileName":"doc.pdf"}""", done.Data);
        Assert.False(File.Exists(Path.Combine(elsewhere, "doc.pdf")));
        Assert.True(File.Exists(Path.Combine(_options.SourceDirectory, "doc.pdf")));
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(_options.SigningDirectory, "doc.pdf")));
    }

    [Fact]
    public async Task Send_with_missing_file_at_full_path_is_a_technical_error()
    {
        Write(_options.SourceDirectory, "doc.pdf", "content");
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => _send.ExecuteAsync(Stage(Path.Combine(_base, "elsewhere", "doc.pdf")), default));
    }

    [Fact]
    public async Task Wait_with_full_path_uses_the_file_name()
    {
        Write(_options.SignedDirectory, "doc.pdf", "signed");
        Write(_options.SignedDirectory, "doc.pdf.sig", "signature");
        Assert.IsType<StageOutcome.Done>(await _wait.ExecuteAsync(Stage(Path.Combine(_base, "x", "doc.pdf")), default));
        Assert.True(File.Exists(Path.Combine(_options.FinalDirectory, "doc.pdf")));
    }

    [Theory]
    [InlineData("../doc.pdf")]
    [InlineData("sub/doc.pdf")]
    [InlineData(@"\\my.share.com\path\")]
    [InlineData("..")]
    [InlineData(null)]
    public async Task Invalid_or_missing_file_name_fails_the_stage(string? fileName)
    {
        Assert.IsType<StageOutcome.Failed>(await _send.ExecuteAsync(Stage(fileName), default));
        Assert.IsType<StageOutcome.Failed>(await _wait.ExecuteAsync(Stage(fileName), default));
    }

    [Fact]
    public async Task File_name_can_come_from_an_attribute_instead_of_the_file_name_field()
    {
        Write(_options.SourceDirectory, "scan.pdf", "content");
        var settings = new FileSigningStageSettings("scan_file");

        var done = Assert.IsType<StageOutcome.Done>(
            await _send.ExecuteAsync(Stage("doc.pdf", """{"scan_file":"scan.pdf"}""", settings), default));

        Assert.Equal("""{"fileName":"scan.pdf"}""", done.Data);
        Assert.IsType<StageOutcome.Failed>(await _send.ExecuteAsync(Stage("doc.pdf", null, settings), default));
    }

    [Fact]
    public async Task Wait_waits_until_both_file_and_signature_appear()
    {
        Write(_options.SignedDirectory, "doc.pdf", "signed");

        Assert.IsType<StageOutcome.Waiting>(await _wait.ExecuteAsync(Stage(), default));
        Assert.True(File.Exists(Path.Combine(_options.SignedDirectory, "doc.pdf")));
    }

    [Fact]
    public async Task Wait_moves_file_and_signature_to_final_directory_and_returns_signature()
    {
        Write(_options.SignedDirectory, "doc.pdf", "signed");
        Write(_options.SignedDirectory, "doc.pdf.sig", "signature");

        var outcome = await _wait.ExecuteAsync(Stage(), default);

        var done = Assert.IsType<StageOutcome.Done>(outcome);
        Assert.Equal("doc.pdf.sig", done.File!.FileRef);
        Assert.Equal("signature"u8.ToArray(), done.File.Content);
        Assert.Empty(Directory.GetFiles(_options.SignedDirectory));
        Assert.Equal("signed", await File.ReadAllTextAsync(Path.Combine(_options.FinalDirectory, "doc.pdf")));
        Assert.True(File.Exists(Path.Combine(_options.FinalDirectory, "doc.pdf.sig")));
    }

    [Fact]
    public async Task Wait_after_partial_move_completes_the_move()
    {
        Write(_options.FinalDirectory, "doc.pdf", "signed");
        Write(_options.SignedDirectory, "doc.pdf.sig", "signature");

        var done = Assert.IsType<StageOutcome.Done>(await _wait.ExecuteAsync(Stage(), default));

        Assert.Equal("signature"u8.ToArray(), done.File!.Content);
        Assert.Empty(Directory.GetFiles(_options.SignedDirectory));
    }

    [Fact]
    public async Task Wait_does_not_touch_a_file_that_is_still_being_written()
    {
        Write(_options.SignedDirectory, "doc.pdf", "signed");
        await using var writer = new FileStream(
            Path.Combine(_options.SignedDirectory, "doc.pdf.sig"), FileMode.Create, FileAccess.Write, FileShare.None);

        Assert.IsType<StageOutcome.Waiting>(await _wait.ExecuteAsync(Stage(), default));
        Assert.True(File.Exists(Path.Combine(_options.SignedDirectory, "doc.pdf")));
    }

    [Fact]
    public void Options_require_distinct_absolute_directories()
    {
        var options = new FileSigningOptions
        {
            SourceDirectory = _options.SourceDirectory,
            SigningDirectory = _options.SourceDirectory,
            SignedDirectory = "relative",
            FinalDirectory = _options.FinalDirectory,
        };

        Assert.Contains(options.Validate(), e => e.StartsWith("SignedDirectory must be an absolute path"));
        options.SignedDirectory = _options.SignedDirectory;
        Assert.Contains("Source, signing, signed and final directories must be different.", options.Validate());
    }

    private static StageContext Stage(
        string? fileName = "doc.pdf", string? attributes = null, FileSigningStageSettings? settings = null) =>
        new(1, 2, "sign", "req-1",
            new DocumentContext("doc-1", "document", attributes, null, fileName),
            settings ?? new FileSigningStageSettings(),
            null);

    private static void Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, name), content);
    }
}
