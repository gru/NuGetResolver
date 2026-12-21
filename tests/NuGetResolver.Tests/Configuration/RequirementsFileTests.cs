using System.Globalization;
using System.Text;
using NuGet.Frameworks;
using NuGetResolver.Configuration;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Configuration;

/// <summary>
/// Файловая обёртка над парсером: читает байты и передаёт их <see cref="RequirementsParser"/>, превращая
/// ошибку чтения файла в <see cref="InputErrorCode.FileReadError"/> (ТЗ §12: ошибка входного файла — InvalidInput).
/// </summary>
public sealed class RequirementsFileTests
{
    private const string Valid = "{\r\n  \"targetFramework\": \"net8.0\",\r\n  \"packages\": { \"PackageA\": \"*\" }\r\n}";

    [Fact]
    public void Load_reads_a_real_file_with_bom_and_crlf_line_endings()
    {
        WithTempFile(Encoding.UTF8.Preamble.ToArray().Concat(Encoding.UTF8.GetBytes(Valid)).ToArray(), path =>
        {
            var result = RequirementsFile.Load(path);

            Assert.True(result.IsSuccess, result.ToString());
            Assert.Equal(NuGetFramework.Parse("net8.0"), result.Requirements!.TargetFramework);
            Assert.Equal("PackageA", Assert.Single(result.Requirements.Roots).Id.Value);
        });
    }

    [Fact]
    public void Load_reports_the_same_json_errors_as_the_parser()
    {
        var text = "{\n  \"targetFramework\": \"net8.0\",\n  \"packages\": { \"PackageA\": \"1.*\" }\n}";

        WithTempFile(Encoding.UTF8.GetBytes(text), path =>
        {
            var fromFile = RequirementsFile.Load(path);
            var fromText = RequirementsParser.Parse(text);

            Assert.Equal(fromText.Errors, fromFile.Errors);
            Assert.Equal(InputErrorCode.InvalidVersionRange, Assert.Single(fromFile.Errors).Code);
            Assert.False(fromFile.IsSuccess);
        });
    }

    [Fact]
    public void Load_reports_invalid_encoding()
    {
        WithTempFile([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Valid)], path =>
        {
            var result = RequirementsFile.Load(path);

            var error = Assert.Single(result.Errors);

            Assert.Equal(InputErrorCode.InvalidEncoding, error.Code);
        });
    }

    [Fact]
    public void Missing_file_is_a_file_read_error_with_InvalidInput_status()
    {
        var path = Path.Combine(Path.GetTempPath(), "nuget-resolver-tests", Guid.NewGuid().ToString("N"), "missing.json");

        var result = RequirementsFile.Load(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Requirements);

        var error = Assert.Single(result.Errors);

        Assert.Equal(SearchStatus.InvalidInput, error.Status);
        Assert.Equal(InputErrorCode.FileReadError, error.Code);
        Assert.Null(error.Path);
        Assert.Null(error.LineNumber);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains("не найден", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Directory_instead_of_a_file_is_a_file_read_error()
    {
        WithTempDirectory(path =>
        {
            var result = RequirementsFile.Load(path);

            Assert.False(result.IsSuccess);
            Assert.Equal(InputErrorCode.FileReadError, Assert.Single(result.Errors).Code);
        });
    }

    // Путь и текст исключения — внешний ввод: невидимые символы в них экранируются, как и в сообщениях парсера.
    [Fact]
    public void File_read_error_escapes_invisible_characters_of_the_path()
    {
        var result = RequirementsFile.Load("a\0b\u001b[31m\u200B");

        var error = Assert.Single(result.Errors);

        Assert.Equal(InputErrorCode.FileReadError, error.Code);
        Assert.Contains("\"a\\u0000b\\u001b[31m\\u200b\"", error.Message, StringComparison.Ordinal);
        AssertNoInvisibleCharacters(error.Message);
    }

    // Текст исключения ввода-вывода тоже экранируется: в него попадает путь, а значит и ESC, если он есть в имени.
    [Fact]
    public void Io_error_detail_is_escaped()
    {
        if (OperatingSystem.IsWindows())
        {
            // Создание символической ссылки в Windows требует привилегии; сценарий воспроизводится на Unix.
            return;
        }

        WithTempDirectory(directory =>
        {
            var nested = Path.Combine(directory, "loop-\u001b[31m");
            Directory.CreateDirectory(nested);
            var link = Path.Combine(nested, "loop");
            File.CreateSymbolicLink(link, link);

            var result = RequirementsFile.Load(link);

            Assert.False(result.IsSuccess);
            var error = Assert.Single(result.Errors);

            Assert.Equal(InputErrorCode.FileReadError, error.Code);
            Assert.Contains("ошибка ввода-вывода", error.Message, StringComparison.Ordinal);
            Assert.Contains("\\u001b[31m", error.Message, StringComparison.Ordinal);
            AssertNoInvisibleCharacters(error.Message);
        });
    }

    private static void AssertNoInvisibleCharacters(string text) => Assert.All(
        text,
        character => Assert.False(
            char.IsControl(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format,
            $"Сырой невидимый символ U+{(int)character:X4}: {text}"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_path_is_a_programmer_error(string? path)
    {
        // null даёт ArgumentNullException, пустая строка — ArgumentException; оба — ошибки программиста, не ввода.
        Assert.ThrowsAny<ArgumentException>(() => RequirementsFile.Load(path!));
    }

    private static void WithTempDirectory(Action<string> action)
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuget-resolver-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            action(directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WithTempFile(byte[] content, Action<string> action)
    {
        WithTempDirectory(directory =>
        {
            var path = Path.Combine(directory, "requirements.json");
            File.WriteAllBytes(path, content);
            action(path);
        });
    }
}
