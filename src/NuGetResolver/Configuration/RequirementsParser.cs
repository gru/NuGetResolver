using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Configuration;

/// <summary>
/// Строгий парсер <c>requirements.json</c> (ТЗ §4.1–4.2): единственное место, знающее формат ввода.
/// Приводит текст JSON к доменным <see cref="Requirements"/>, не дублируя семантику модели.
/// </summary>
/// <remarks>
/// <para>Вход — текст JSON строкой или байтами UTF-8; чтение файла — тонкая обёртка <see cref="RequirementsFile"/>.
/// Выход — <see cref="RequirementsParseResult"/>: либо требования, либо непустой список <see cref="InputError"/>
/// со статусом <see cref="SearchStatus.InvalidInput"/>, путём в JSON (<c>$.packages["PackageA"]</c>) и, где
/// позиция известна, номером строки и колонки. Ошибки ввода исключениями не передаются.</para>
/// <para>Строгость: отклоняются некорректный JSON (включая комментарии и висячие запятые), неизвестные поля,
/// повторяющиеся ключи в любом объекте, неверные типы значений, отсутствующие обязательные поля, пустой
/// <c>packages</c>, неизвестный режим <c>optimization</c>, невалидные TFM, ID и диапазоны, floating ranges кроме
/// «*», а также явно запрошенные prerelease-версии при запрещающей политике — точная версия или диапазон, в котором
/// нет ни одной стабильной версии.</para>
/// <para>Семантика версий, диапазонов, TFM и ID — целиком доменная модель (<see cref="PackageVersionRange.Parse"/>,
/// <see cref="TargetFrameworks.ParseInput"/>, <see cref="PackageId.Create"/>, <see cref="Requirements"/>): парсер
/// передаёт ей строки и превращает её <see cref="FormatException"/> в ошибки ввода. Поэтому будущий DSL будет
/// приводиться к той же модели, а <c>Domain</c> ничего не знает о JSON.</para>
/// </remarks>
public static class RequirementsParser
{
    private const string RootPath = "$";
    private const string TargetFrameworkKey = "targetFramework";
    private const string PackagesKey = "packages";
    private const string ConstraintsKey = "constraints";
    private const string OptimizationKey = "optimization";
    private const string OptimizationMinimal = "minimal";
    private const string OptimizationLatest = "latest";
    private const string AllowPrereleaseKey = "allowPrerelease";
    private const string IdentifierCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_";

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Разбирает текст <c>requirements.json</c>. Никогда не бросает на некорректном вводе: строка с неполными
    /// суррогатными парами UTF-16 — <see cref="InputErrorCode.InvalidEncoding"/> с позицией первого сбойного
    /// символа (при перекодировке в UTF-8 они молча превратились бы в U+FFFD, и пакет с «исправленным» ID просто
    /// не нашёлся бы в feed).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> — <see langword="null"/>.</exception>
    public static RequirementsParseResult Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        if (IndexOfIllFormedUtf16(json) is { } index)
        {
            var (line, column) = LocateInText(json, index);
            return RequirementsParseResult.Failed(
            [
                new InputError(
                    InputErrorCode.InvalidEncoding,
                    "Строка содержит неполную суррогатную пару UTF-16: такой текст нельзя перекодировать в UTF-8 " +
                    "без замены символов. Передайте requirements.json байтами UTF-8 или исправьте строку.",
                    path: null,
                    line,
                    column),
            ]);
        }

        return Parse(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Разбирает <c>requirements.json</c> в UTF-8 (BOM допускается). Никогда не бросает на некорректном вводе:
    /// невалидный UTF-8 — <see cref="InputErrorCode.InvalidEncoding"/>, остальное — соответствующие коды.
    /// </summary>
    public static RequirementsParseResult Parse(ReadOnlyMemory<byte> utf8Json)
    {
        var state = new ParserState(utf8Json);
        if (!state.IsWellFormedUtf8())
        {
            // Utf8JsonReader на невалидном UTF-8 бросает InvalidOperationException — проверяем кодировку заранее.
            state.Add(
                InputErrorCode.InvalidEncoding,
                "Вход не является корректным текстом UTF-8: найдена недопустимая последовательность байтов. " +
                "Сохраните requirements.json в кодировке UTF-8.",
                path: null,
                offset: null);
            return RequirementsParseResult.Failed(state.ExportErrors());
        }

        try
        {
            var reader = new Utf8JsonReader(state.Data.Span, new JsonReaderOptions
            {
                // Оба значения — строгие по умолчанию; заданы явно, чтобы формат не зависел от версий библиотеки.
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
            state.ReadDocument(ref reader);
        }
        catch (JsonException exception)
        {
            state.ReportMalformedJson(exception);
        }

        return state.Complete();
    }

    /// <summary>Индекс первого невалидного code unit UTF-16: старший суррогат без младшего или младший без старшего.</summary>
    private static int? IndexOfIllFormedUtf16(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return i;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>
    /// Причина синтаксической ошибки на русском языке по сообщению System.Text.Json.
    /// </summary>
    /// <remarks>
    /// System.Text.Json не локализуется, а его тексты содержат бессмысленный для пользователя инструмента совет
    /// «Change the reader options» — строгие опции чтения заданы намеренно. Маркеры — устойчивые части сообщений
    /// .NET 8; незнакомое сообщение не теряется и передаётся как технические подробности.
    /// </remarks>
    private static string DescribeSyntaxProblem(string libraryMessage)
    {
        if (libraryMessage.Contains("trailing comma", StringComparison.OrdinalIgnoreCase))
        {
            return "перед закрывающей скобкой стоит лишняя запятая";
        }

        if (libraryMessage.Contains("after a single JSON value", StringComparison.OrdinalIgnoreCase))
        {
            return "после корневого значения найдено лишнее содержимое";
        }

        if (libraryMessage.Contains("Expected depth to be zero", StringComparison.OrdinalIgnoreCase))
        {
            return "не закрыт объект или массив";
        }

        if (libraryMessage.Contains("is invalid after a property name", StringComparison.OrdinalIgnoreCase))
        {
            return "после имени свойства пропущено двоеточие";
        }

        if (libraryMessage.Contains("is an invalid start of a value", StringComparison.OrdinalIgnoreCase))
        {
            // '/' в этой позиции — начало комментария: при запрещённых комментариях библиотека сообщает о нём
            // именно так; для остальных символов подсказка про комментарии была бы не к месту.
            return libraryMessage.Contains("'/'", StringComparison.Ordinal)
                ? "значение начинается с комментария (комментарии не допускаются)"
                : "значение начинается с недопустимого символа";
        }

        if (libraryMessage.Contains("is invalid after a value", StringComparison.OrdinalIgnoreCase))
        {
            return "после значения ожидается запятая или закрывающая скобка";
        }

        if (libraryMessage.Contains("is an invalid start of a property name", StringComparison.OrdinalIgnoreCase))
        {
            return "имя свойства должно начинаться с кавычки";
        }

        if (libraryMessage.Contains("Expected end of string", StringComparison.OrdinalIgnoreCase))
        {
            return "строка не закрыта до конца документа";
        }

        if (libraryMessage.Contains("is not a hex digit following", StringComparison.OrdinalIgnoreCase))
        {
            return "после \\u ожидаются четыре шестнадцатеричные цифры";
        }

        if (libraryMessage.Contains("invalid within a JSON string", StringComparison.OrdinalIgnoreCase))
        {
            return "внутри строки есть неэкранированный символ (например, перевод строки)";
        }

        if (libraryMessage.Contains("invalid JSON literal", StringComparison.OrdinalIgnoreCase))
        {
            return "некорректный литерал: допустимы только true, false и null";
        }

        if (libraryMessage.Contains("invalid escap", StringComparison.OrdinalIgnoreCase))
        {
            return "недопустимая escape-последовательность в строке";
        }

        // Документ оборвался сразу после числа (нет запятой, закрывающей скобки и конца данных). Другое сообщение
        // с тем же началом («Expected 'E' or 'e'») — это именно неверная запись числа, поэтому порядок важен.
        if (libraryMessage.Contains("is an invalid end of a number. Expected a delimiter", StringComparison.OrdinalIgnoreCase))
        {
            return "документ обрывается: после числа нет запятой или закрывающей скобки";
        }

        if (libraryMessage.Contains("of a number", StringComparison.OrdinalIgnoreCase))
        {
            return "некорректно записано число";
        }

        if (libraryMessage.Contains("Invalid leading zero", StringComparison.OrdinalIgnoreCase))
        {
            return "в числе не допускается ведущий ноль";
        }

        if (libraryMessage.Contains("immediately after a decimal point", StringComparison.OrdinalIgnoreCase))
        {
            return "после десятичной точки в числе нет цифры";
        }

        if (libraryMessage.Contains("immediately after a sign character", StringComparison.OrdinalIgnoreCase))
        {
            return "после знака числа нет цифры";
        }

        if (libraryMessage.Contains("is invalid within a number", StringComparison.OrdinalIgnoreCase))
        {
            return "число записано некорректно";
        }

        if (libraryMessage.Contains("without a matching open", StringComparison.OrdinalIgnoreCase))
        {
            return "закрывающая скобка без соответствующей открывающей";
        }

        if (libraryMessage.Contains("is an invalid UTF-8 byte", StringComparison.OrdinalIgnoreCase))
        {
            return "строка содержит байт, недопустимый в UTF-8";
        }

        return string.Empty;
    }

    /// <summary>
    /// Описание неполной суррогатной пары по байтам самого токена: называет, какой именно суррогат остался без пары.
    /// Текст исключения платформы эти случаи различает, но парсить его ненадёжно.
    /// </summary>
    private static string DescribeSurrogateProblem(ReadOnlySpan<byte> token)
    {
        const string HighRange = "\\uD800–\\uDBFF";
        const string LowRange = "\\uDC00–\\uDFFF";

        ushort? pendingHigh = null;
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] != (byte)'\\')
            {
                // Буквальный символ после старшего суррогата — пара не завершена.
                if (pendingHigh is not null && token[i] != (byte)'"')
                {
                    break;
                }

                continue;
            }

            if (i + 1 >= token.Length)
            {
                break;
            }

            if (token[i + 1] != (byte)'u')
            {
                // Иная escape-последовательность после старшего суррогата — пара не завершена.
                i++;
                if (pendingHigh is not null)
                {
                    break;
                }

                continue;
            }

            if (i + 6 > token.Length || !TryReadHex4(token[(i + 2)..], out var code))
            {
                // Неполная или не-шестнадцатеричная escape-последовательность — это уже JsonException ридера.
                break;
            }

            i += 5;
            if (code is >= 0xD800 and <= 0xDBFF)
            {
                if (pendingHigh is not null)
                {
                    break;
                }

                pendingHigh = code;
            }
            else if (code is >= 0xDC00 and <= 0xDFFF)
            {
                if (pendingHigh is null)
                {
                    return "Некорректный JSON: escape-последовательность младшего суррогата " +
                        $"\\u{code:X4} ({LowRange}) не имеет предшествующего старшего ({HighRange}) — " +
                        "неполная суррогатная пара UTF-16.";
                }

                pendingHigh = null;
            }
            else if (pendingHigh is not null)
            {
                break;
            }
        }

        if (pendingHigh is { } high)
        {
            return "Некорректный JSON: escape-последовательность старшего суррогата " +
                $"\\u{high:X4} ({HighRange}) не сопровождается младшим ({LowRange}) — неполная суррогатная пара UTF-16.";
        }

        return "Некорректный JSON: строка содержит неполную суррогатную пару UTF-16.";
    }

    private static bool TryReadHex4(ReadOnlySpan<byte> bytes, out ushort value)
    {
        value = 0;
        if (bytes.Length < 4)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            var b = bytes[i];
            int digit;
            if (b is >= (byte)'0' and <= (byte)'9')
            {
                digit = b - (byte)'0';
            }
            else if (b is >= (byte)'a' and <= (byte)'f')
            {
                digit = b - (byte)'a' + 10;
            }
            else if (b is >= (byte)'A' and <= (byte)'F')
            {
                digit = b - (byte)'A' + 10;
            }
            else
            {
                return false;
            }

            value = (ushort)((value << 4) | digit);
        }

        return true;
    }

    /// <summary>
    /// Строка и колонка (с единицы) символа с индексом <paramref name="index"/> в тексте — те же правила, что у
    /// <c>Locate</c>: ведущий U+FEFF парсер считает BOM, а не символом документа, поэтому колонка не учитывает его.
    /// </summary>
    private static (int Line, int Column) LocateInText(string text, int index)
    {
        var line = 1;
        var lineStart = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
        for (var i = lineStart; i < index; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n')))
            {
                line++;
                lineStart = i + 1;
            }
        }

        return (line, 1 + index - lineStart);
    }

    /// <summary>Признак «простой идентификатор» — для читаемого пути <c>$.field</c> вместо <c>$["field"]</c>.</summary>
    private static bool IsIdentifier(string name) =>
        name.Length > 0
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.AsSpan(1).IndexOfAnyExcept(IdentifierCharacters) < 0;

    private static string PropertyPath(string parentPath, string name) =>
        parentPath == RootPath && IsIdentifier(name) ? $"{RootPath}.{name}" : IndexerPath(parentPath, name);

    /// <summary>Путь вида <c>$.packages["Serilog"]</c> с экранированием ключа (в том числе невидимых символов).</summary>
    private static string IndexerPath(string parentPath, string name) => $"{parentPath}[{DiagnosticText.Quote(name)}]";

    private static string Describe(JsonTokenType tokenType) => tokenType switch
    {
        JsonTokenType.StartObject => "объект",
        JsonTokenType.StartArray => "массив",
        JsonTokenType.String => "строка",
        JsonTokenType.Number => "число",
        JsonTokenType.True => "логическое значение true",
        JsonTokenType.False => "логическое значение false",
        JsonTokenType.Null => "null",
        _ => tokenType.ToString(),
    };

    private static string DescribePosition((int Line, int Column) position) =>
        $"строка {position.Line}, колонка {position.Column}";

    private static string SectionName(RequirementsSection section) =>
        section == RequirementsSection.Packages ? PackagesKey : ConstraintsKey;

    /// <summary>
    /// Вызывает строковую фабрику модели и превращает её <see cref="FormatException"/> в текст причины.
    /// </summary>
    private static bool TryParseStrict<T>(
        Func<string?, T> parse,
        string text,
        [NotNullWhen(true)] out T? value,
        [NotNullWhen(false)] out string? error)
        where T : class
    {
        try
        {
            value = parse(text);
            error = null;
            return true;
        }
        catch (FormatException exception)
        {
            value = null;
            error = exception.Message;
            return false;
        }
    }

    /// <summary>Обрезает технический суффикс System.Text.Json (« LineNumber: N | BytePositionInLine: M.»).</summary>
    private static string WithoutPositionSuffix(string message)
    {
        const string marker = " LineNumber: ";
        var index = message.LastIndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? message : message[..index];
    }

    private static bool IsWhiteSpaceOnly(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b is not ((byte)0x20 or (byte)0x09 or (byte)0x0A or (byte)0x0D))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Начало ли это границы строки на позиции <paramref name="index"/>: LF, одиночный CR, либо CR в составе CRLF.
    /// JSON (RFC 8259) допускает все три вида переводов строки; CRLF считается одной границей.
    /// </summary>
    private static bool IsLineBreak(ReadOnlySpan<byte> text, int index) =>
        text[index] == (byte)'\n'
        || (text[index] == (byte)'\r' && (index + 1 >= text.Length || text[index + 1] != (byte)'\n'));

    /// <summary>Сигнал прервать разбор: ридер упёрся в конец ввода или строку нельзя прочитать.</summary>
    private sealed class InvalidJsonTextException(string message) : Exception(message);

    private readonly record struct PendingError(
        int Sequence,
        InputErrorCode Code,
        string Message,
        string? Path,
        int? Line,
        int? Column);

    private sealed class SectionEntry(string name, string path, long nameOffset)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public long NameOffset { get; } = nameOffset;
        public long ValueOffset { get; set; }
        public string RangeText { get; set; } = string.Empty;
        public PackageId? Id { get; set; }
        public PackageVersionRange? Range { get; set; }
    }

    /// <summary>Состояние одного разбора: накопленные ошибки, собранные поля и способ превратить offset в строку/колонку.</summary>
    private sealed class ParserState(ReadOnlyMemory<byte> buffer)
    {
        private readonly List<PendingError> _errors = [];
        private readonly Dictionary<string, long> _rootProperties = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SectionEntry> _packages = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SectionEntry> _constraints = new(StringComparer.OrdinalIgnoreCase);
        private readonly int _baseOffset = buffer.Span.StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;

        private string _path = RootPath;
        private long _offset;
        private NuGetFramework? _targetFramework;
        private OptimizationStrategy _optimization = OptimizationStrategy.Minimal;
        private PrereleasePolicy _prerelease = PrereleasePolicy.Disallowed;
        private bool _rootObjectRead;
        private bool _packagesRead;
        private int _packageCount;

        /// <summary>Данные после BOM — то, что получает ридер.</summary>
        public ReadOnlyMemory<byte> Data => _baseOffset == 0 ? buffer : buffer[_baseOffset..];

        public bool IsWellFormedUtf8() => Utf8.IsValid(Data.Span);

        public void ReadDocument(ref Utf8JsonReader reader)
        {
            try
            {
                ReadRoot(ref reader);
            }
            catch (InvalidJsonTextException exception)
            {
                Add(InputErrorCode.MalformedJson, exception.Message, _path, _offset);
            }
        }

        public void ReportMalformedJson(JsonException exception)
        {
            var offset = exception.LineNumber is { } line
                ? GetLineStartOffset(line) + (exception.BytePositionInLine ?? 0)
                : _offset;
            var libraryMessage = WithoutPositionSuffix(exception.Message);
            var cause = DescribeSyntaxProblem(libraryMessage);
            var message = cause.Length > 0
                ? $"Некорректный JSON: {cause}."
                : $"Некорректный JSON: документ нарушает синтаксис JSON (технические подробности: {DiagnosticText.Escape(libraryMessage)}).";
            Add(InputErrorCode.MalformedJson, message, _path, offset);
        }

        private void ReadRoot(ref Utf8JsonReader reader)
        {
            if (IsWhiteSpaceOnly(Data.Span))
            {
                Add(
                    InputErrorCode.MalformedJson,
                    "Документ пуст или содержит только пробельные символы: ожидается JSON-объект с полями " +
                    "targetFramework и packages.",
                    RootPath,
                    null);
                return;
            }

            ReadNext(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                Add(
                    InputErrorCode.UnexpectedJsonType,
                    $"Корень документа должен быть JSON-объектом с полями targetFramework и packages, " +
                    $"получено: {Describe(reader.TokenType)}.",
                    RootPath,
                    reader.TokenStartIndex);
                return;
            }

            _rootObjectRead = true;
            ReadRootObject(ref reader);

            // Лишнее содержимое после корня Utf8JsonReader обычно сам превращает в JsonException; это защита.
            if (reader.Read())
            {
                Add(InputErrorCode.MalformedJson, "После корневого объекта найдено лишнее содержимое.", RootPath, reader.TokenStartIndex);
            }
        }

        private void ReadRootObject(ref Utf8JsonReader reader)
        {
            ReadNext(ref reader);
            while (reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = ReadString(ref reader);
                var nameOffset = reader.TokenStartIndex;
                var propertyPath = PropertyPath(RootPath, name);

                if (_rootProperties.TryAdd(name, nameOffset))
                {
                    _path = propertyPath;
                    ReadRootProperty(ref reader, name, propertyPath);
                }
                else
                {
                    var first = Locate(_rootProperties[name]);
                    Add(
                        InputErrorCode.DuplicateJsonProperty,
                        $"Ключ {DiagnosticText.Quote(name)} повторяется в корневом объекте (первое вхождение — {DescribePosition(first)}); " +
                        "повторяющиеся ключи не допускаются.",
                        propertyPath,
                        nameOffset);
                    SkipPropertyValue(ref reader);
                }

                _path = RootPath;
                ReadNext(ref reader);
            }
        }

        private void ReadRootProperty(ref Utf8JsonReader reader, string name, string path)
        {
            switch (name)
            {
                case TargetFrameworkKey:
                    if (TryReadString(ref reader, "Поле \"targetFramework\" должно быть строкой — целевым TFM (например, \"net8.0\")", out var text))
                    {
                        // Политика ввода, а не только разбор NuGet: «net10» NuGet читает как .NET Framework 1.0.
                        if (TryParseStrict(TargetFrameworks.ParseInput, text, out var framework, out var reason))
                        {
                            _targetFramework = framework;
                        }
                        else
                        {
                            Add(InputErrorCode.InvalidTargetFramework, $"Поле \"targetFramework\": {reason}", path, reader.TokenStartIndex);
                        }
                    }

                    break;

                case PackagesKey:
                case ConstraintsKey:
                    ReadSectionProperty(ref reader, name, path);
                    break;

                case OptimizationKey:
                    if (TryReadString(ref reader, "Поле \"optimization\" должно быть строкой — \"minimal\" или \"latest\"", out var mode))
                    {
                        switch (mode)
                        {
                            case OptimizationMinimal:
                                _optimization = OptimizationStrategy.Minimal;
                                break;
                            case OptimizationLatest:
                                _optimization = OptimizationStrategy.Latest;
                                break;
                            default:
                                Add(
                                    InputErrorCode.UnknownOptimizationMode,
                                    $"Неизвестный режим optimization: {DiagnosticText.Quote(mode)}; допустимы только \"{OptimizationMinimal}\" и \"{OptimizationLatest}\".",
                                    path,
                                    reader.TokenStartIndex);
                                break;
                        }
                    }

                    break;

                case AllowPrereleaseKey:
                    if (TryReadBoolean(ref reader, "Поле \"allowPrerelease\" должно быть true или false", out var allowed))
                    {
                        _prerelease = allowed ? PrereleasePolicy.Allowed : PrereleasePolicy.Disallowed;
                    }

                    break;

                default:
                    Add(
                        InputErrorCode.UnknownProperty,
                        $"Неизвестное поле {DiagnosticText.Quote(name)}; допустимы только targetFramework, packages, constraints, " +
                        "optimization, allowPrerelease.",
                        path,
                        reader.TokenStartIndex);
                    SkipPropertyValue(ref reader);
                    break;
            }
        }

        private void ReadSectionProperty(ref Utf8JsonReader reader, string key, string path)
        {
            ReadNext(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                Add(
                    InputErrorCode.UnexpectedJsonType,
                    $"Поле \"{key}\" должно быть объектом \"ID пакета\": \"диапазон версий\", получено: {Describe(reader.TokenType)}.",
                    path,
                    reader.TokenStartIndex);
                SkipCompositeValue(ref reader);
                return;
            }

            ReadSection(ref reader, key, path);
            if (key == PackagesKey)
            {
                _packagesRead = true;
            }
        }

        private void ReadSection(ref Utf8JsonReader reader, string key, string path)
        {
            var entries = key == PackagesKey ? _packages : _constraints;
            var names = new Dictionary<string, long>(StringComparer.Ordinal);

            ReadNext(ref reader);
            while (reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = ReadString(ref reader);
                var nameOffset = reader.TokenStartIndex;
                var entryPath = IndexerPath(path, name);
                _path = entryPath;
                if (key == PackagesKey)
                {
                    _packageCount++;
                }

                if (!names.TryAdd(name, nameOffset))
                {
                    var first = Locate(names[name]);
                    Add(
                        InputErrorCode.DuplicateJsonProperty,
                        $"Ключ {DiagnosticText.Quote(name)} повторяется в секции \"{key}\" (первое вхождение — {DescribePosition(first)}); " +
                        "повторяющиеся ключи не допускаются.",
                        entryPath,
                        nameOffset);
                    SkipPropertyValue(ref reader);
                }
                else if (entries.TryGetValue(name, out var firstEntry))
                {
                    Add(
                        InputErrorCode.DuplicatePackageId,
                        $"Дубликат ID после нормализации регистра: {DiagnosticText.Quote(name)} повторяет {DiagnosticText.Quote(firstEntry.Name)} из той же секции " +
                        $"\"{key}\" (первое вхождение — {firstEntry.Path}, {DescribePosition(Locate(firstEntry.NameOffset))}).",
                        entryPath,
                        nameOffset);
                    SkipPropertyValue(ref reader);
                }
                else
                {
                    ReadEntry(ref reader, key, entries, new SectionEntry(name, entryPath, nameOffset));
                }

                _path = path;
                ReadNext(ref reader);
            }
        }

        private void ReadEntry(
            ref Utf8JsonReader reader,
            string key,
            Dictionary<string, SectionEntry> entries,
            SectionEntry entry)
        {
            // Регистрируем запись до проверок, чтобы дубликат находился и тогда, когда первое вхождение невалидно.
            entries.Add(entry.Name, entry);

            if (TryParseStrict(PackageId.Create, entry.Name, out var id, out var idReason))
            {
                entry.Id = id;
            }
            else
            {
                Add(
                    InputErrorCode.InvalidPackageId,
                    $"Недопустимый ID пакета в секции \"{key}\": {idReason}",
                    entry.Path,
                    entry.NameOffset);
            }

            ReadNext(ref reader);
            if (reader.TokenType != JsonTokenType.String)
            {
                Add(
                    InputErrorCode.UnexpectedJsonType,
                    $"Значение {DiagnosticText.Quote(entry.Name)} в секции \"{key}\" должно быть строкой-диапазоном версий " +
                    $"(например, \"[2.10.0,)\" или \"*\"), получено: {Describe(reader.TokenType)}.",
                    entry.Path,
                    reader.TokenStartIndex);
                SkipCompositeValue(ref reader);
                return;
            }

            var text = ReadString(ref reader);
            entry.ValueOffset = reader.TokenStartIndex;
            entry.RangeText = text;
            if (TryParseStrict(PackageVersionRange.Parse, text, out var range, out var rangeReason))
            {
                entry.Range = range;
            }
            else
            {
                Add(
                    InputErrorCode.InvalidVersionRange,
                    $"Недопустимый диапазон версий в секции \"{key}\": {rangeReason}",
                    entry.Path,
                    entry.ValueOffset);
            }
        }

        public RequirementsParseResult Complete()
        {
            // Обязательные поля проверяются, только если разбор дошёл до корневого объекта и не был прерван
            // некорректным JSON: иначе «отсутствует поле» было бы следствием, а не причиной.
            if (_rootObjectRead && !HasError(InputErrorCode.MalformedJson))
            {
                AddMissingFieldErrors();
            }

            if (_errors.Count > 0)
            {
                return RequirementsParseResult.Failed(ExportErrors());
            }

            // Ошибок нет — все записи распарсены, а инварианты модели выполнены.
            var requirements = BuildRequirements();

            // ТЗ §4.1: явно запрошенные prerelease-версии при запрещающей политике диагностируются, а не пропускаются.
            foreach (var violation in requirements.GetExplicitPrereleaseViolations())
            {
                var section = ((ConstraintSource.FromRequirements)violation.Source).Section;
                var entries = section == RequirementsSection.Packages ? _packages : _constraints;
                var entry = entries[violation.TargetId.Value];
                var message = violation.Range.ExactVersion is { IsPrerelease: true }
                    ? $"Точно запрошена prerelease-версия {DiagnosticText.Quote(entry.RangeText)} в секции \"{SectionName(section)}\" " +
                        "при запрещающей политике prerelease (allowPrerelease: false). Разрешите allowPrerelease: true " +
                        "или укажите стабильную версию."
                    : $"Диапазон версий {DiagnosticText.Quote(entry.RangeText)} в секции \"{SectionName(section)}\" не содержит " +
                        "ни одной стабильной версии, а политика запрещает prerelease (allowPrerelease: false). Разрешите " +
                        "allowPrerelease: true или укажите диапазон со стабильными версиями.";
                Add(InputErrorCode.PrereleaseNotAllowed, message, entry.Path, entry.ValueOffset);
            }

            return _errors.Count > 0 ? RequirementsParseResult.Failed(ExportErrors()) : RequirementsParseResult.Succeeded(requirements);
        }

        private void AddMissingFieldErrors()
        {
            if (!_rootProperties.ContainsKey(TargetFrameworkKey))
            {
                Add(
                    InputErrorCode.MissingRequiredProperty,
                    "Отсутствует обязательное поле \"targetFramework\" (целевой TFM, например \"net8.0\").",
                    PropertyPath(RootPath, TargetFrameworkKey),
                    null);
            }

            if (!_rootProperties.ContainsKey(PackagesKey))
            {
                Add(
                    InputErrorCode.MissingRequiredProperty,
                    "Отсутствует обязательное поле \"packages\" (объект \"ID пакета\": \"диапазон версий\").",
                    PropertyPath(RootPath, PackagesKey),
                    null);
            }
            else if (_packagesRead && _packageCount == 0)
            {
                Add(
                    InputErrorCode.EmptyPackages,
                    "Секция \"packages\" пуста: нужен хотя бы один обязательный пакет (root).",
                    PropertyPath(RootPath, PackagesKey),
                    null);
            }
        }

        private bool HasError(InputErrorCode code) => _errors.Exists(e => e.Code == code);

        private Requirements BuildRequirements()
        {
            var roots = new List<RootRequirement>(_packages.Count);
            foreach (var entry in _packages.Values)
            {
                var constraintRange = _constraints.TryGetValue(entry.Name, out var constraint) ? constraint.Range : null;
                roots.Add(new RootRequirement(entry.Id!, entry.Range!, constraintRange));
            }

            var constraintOnly = new List<ConditionalConstraint>(_constraints.Count);
            foreach (var entry in _constraints.Values)
            {
                if (!_packages.ContainsKey(entry.Name))
                {
                    constraintOnly.Add(new ConditionalConstraint(entry.Id!, entry.Range!));
                }
            }

            return new Requirements(_targetFramework!, roots, constraintOnly, _optimization, _prerelease);
        }

        public IReadOnlyList<InputError> ExportErrors()
        {
            var sorted = new List<PendingError>(_errors);
            sorted.Sort(static (left, right) => Compare(left, right));
            return [.. sorted.Select(static e => new InputError(e.Code, e.Message, e.Path, e.Line, e.Column))];
        }

        private static int Compare(PendingError left, PendingError right)
        {
            if (left.Line is { } leftLine && right.Line is { } rightLine)
            {
                var byLine = leftLine.CompareTo(rightLine);
                if (byLine != 0)
                {
                    return byLine;
                }

                var byColumn = (left.Column ?? 0).CompareTo(right.Column ?? 0);
                if (byColumn != 0)
                {
                    return byColumn;
                }
            }
            else if (left.Line is not null)
            {
                return -1;
            }
            else if (right.Line is not null)
            {
                return 1;
            }

            return left.Sequence.CompareTo(right.Sequence);
        }

        internal void Add(InputErrorCode code, string message, string? path, long? offset)
        {
            int? line = null;
            int? column = null;
            if (offset is { } value)
            {
                (line, column) = Locate(value);
            }

            _errors.Add(new PendingError(_errors.Count, code, message, path, line, column));
        }

        private void ReadNext(ref Utf8JsonReader reader)
        {
            _offset = reader.BytesConsumed;
            if (!reader.Read())
            {
                throw new InvalidJsonTextException("Неожиданный конец документа: JSON не завершён.");
            }
        }

        private string ReadString(ref Utf8JsonReader reader)
        {
            _offset = reader.TokenStartIndex;
            try
            {
                return reader.GetString()!;
            }
            catch (InvalidOperationException)
            {
                // GetString бросает InvalidOperationException (не JsonException), когда escape-последовательность
                // задаёт неполную суррогатную пару UTF-16; невалидный UTF-8 отсечён заранее проверкой кодировки.
                var token = Data.Span[(int)reader.TokenStartIndex..(int)reader.BytesConsumed];
                throw new InvalidJsonTextException(DescribeSurrogateProblem(token));
            }
        }

        private bool TryReadString(ref Utf8JsonReader reader, string expectation, [NotNullWhen(true)] out string? value)
        {
            ReadNext(ref reader);
            if (reader.TokenType != JsonTokenType.String)
            {
                value = null;
                Add(
                    InputErrorCode.UnexpectedJsonType,
                    $"{expectation}, получено: {Describe(reader.TokenType)}.",
                    _path,
                    reader.TokenStartIndex);
                SkipCompositeValue(ref reader);
                return false;
            }

            value = ReadString(ref reader);
            return true;
        }

        private bool TryReadBoolean(ref Utf8JsonReader reader, string expectation, out bool value)
        {
            ReadNext(ref reader);
            switch (reader.TokenType)
            {
                case JsonTokenType.True:
                    value = true;
                    return true;
                case JsonTokenType.False:
                    value = false;
                    return true;
                default:
                    value = false;
                    Add(
                        InputErrorCode.UnexpectedJsonType,
                        $"{expectation}, получено: {Describe(reader.TokenType)}.",
                        _path,
                        reader.TokenStartIndex);
                    SkipCompositeValue(ref reader);
                    return false;
            }
        }

        /// <summary>Ридер стоит на имени свойства: читает и пропускает значение, не разбирая его.</summary>
        private void SkipPropertyValue(ref Utf8JsonReader reader)
        {
            ReadNext(ref reader);
            SkipCompositeValue(ref reader);
        }

        /// <summary>Если ридер стоит на начале объекта или массива — доходит до его конца (ридер — на закрывающем токене).</summary>
        private static void SkipCompositeValue(ref Utf8JsonReader reader)
        {
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }
        }

        /// <summary>
        /// Строка и колонка (с единицы; колонка — в символах Unicode) для байтового offset'а от начала данных.
        /// Границы строк — LF, CRLF и одиночный CR (все три допустимы в JSON). BOM не является символом документа:
        /// колонка первой строки считается от конца BOM, иначе все позиции первой строки сдвигались бы на единицу.
        /// </summary>
        private (int Line, int Column) Locate(long offset)
        {
            var span = buffer.Span;
            var absolute = (int)Math.Clamp(_baseOffset + offset, 0, span.Length);
            var line = 1;
            var lineStart = _baseOffset;
            for (var i = _baseOffset; i < absolute; i++)
            {
                if (IsLineBreak(span, i))
                {
                    line++;
                    lineStart = i + 1;
                }
            }

            // В UTF-8 байты 0x0A и 0x0D встречаются только как переводы строки, поэтому границы строк ищутся по байтам,
            // а колонка считается по символам — чтобы не-ASCII-текст не сдвигал её.
            return (line, 1 + Encoding.UTF8.GetCharCount(span[lineStart..absolute]));
        }

        /// <summary>
        /// Offset начала строки с номером <paramref name="zeroBasedLine"/> так, как считает строки сам
        /// <see cref="Utf8JsonReader"/> — только по LF (одиночный CR он границей не считает). Результат — offset
        /// ошибочного байта, который <see cref="Locate"/> затем пересчитывает в настоящую строку и колонку.
        /// </summary>
        private long GetLineStartOffset(long zeroBasedLine)
        {
            if (zeroBasedLine <= 0)
            {
                return 0;
            }

            var span = buffer.Span;
            var current = 0L;
            for (var i = _baseOffset; i < span.Length; i++)
            {
                if (span[i] == (byte)'\n' && ++current == zeroBasedLine)
                {
                    return i + 1 - _baseOffset;
                }
            }

            return span.Length - _baseOffset;
        }
    }
}
