using System.Text.Json;

namespace NuGetResolver.Storage;

/// <summary>
/// Повреждение одной записи кеша (ТЗ §9.3): битый JSON, не та схема, невалидное значение. Ловится на уровне файла:
/// запись читается как отсутствующая с причиной <c>Corrupted</c>, остальные записи не затрагиваются.
/// </summary>
internal sealed class CacheRecordFormatException : Exception
{
    public CacheRecordFormatException(string message)
        : base(message)
    {
    }

    public CacheRecordFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// JSON записей кеша: детерминированная запись (фиксированный порядок полей, отступы) и строгое чтение —
/// тип каждого поля, обязательность, никаких неизвестных и повторяющихся полей. Формат знает только Storage.
/// </summary>
internal static class CacheJson
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
    };

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = true };

    /// <summary>Сериализует запись в байты UTF-8; одно и то же значение всегда даёт одни и те же байты.</summary>
    public static byte[] Serialize(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Читает JSON-объект и передаёт его <paramref name="read"/>; любая проблема формата —
    /// <see cref="CacheRecordFormatException"/> с описанием места.
    /// </summary>
    public static T ReadObject<T>(ReadOnlyMemory<byte> bytes, Func<CacheObject, T> read)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new CacheRecordFormatException($"ожидается JSON-объект, получено {Describe(document.RootElement.ValueKind)}");
            }

            return read(new CacheObject(document.RootElement));
        }
        catch (JsonException exception)
        {
            throw new CacheRecordFormatException($"некорректный JSON: {exception.Message}", exception);
        }
    }

    /// <summary>Читает объект из уже разобранного значения.</summary>
    internal static CacheObject Object(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new CacheRecordFormatException($"ожидается объект, получено {Describe(element.ValueKind)}");
        }

        return new CacheObject(element);
    }

    internal static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Array => "массив",
        JsonValueKind.String => "строка",
        JsonValueKind.Number => "число",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => "JSON-объект",
    };

    /// <summary>Целое число из элемента.</summary>
    internal static int Int32(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            throw new CacheRecordFormatException($"ожидается целое число, получено {Describe(element.ValueKind)}");
        }

        return value;
    }

    /// <summary>Строка из элемента.</summary>
    internal static string String(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new CacheRecordFormatException($"ожидается строка, получено {Describe(element.ValueKind)}");
        }

        return element.GetString()!;
    }

    /// <summary>Строка элемента — имя члена перечисления в точном регистре.</summary>
    internal static TEnum EnumValue<TEnum>(JsonElement element)
        where TEnum : struct, Enum
    {
        var text = String(element);
        if (!System.Enum.TryParse<TEnum>(text, ignoreCase: false, out var value) || !System.Enum.IsDefined(value))
        {
            throw new CacheRecordFormatException($"ожидается одно из: {string.Join(", ", System.Enum.GetNames<TEnum>())}, получено «{text}»");
        }

        return value;
    }

    /// <summary>Дата и время ISO-8601 из элемента.</summary>
    internal static DateTimeOffset DateTimeOffsetValue(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String || !element.TryGetDateTimeOffset(out var value))
        {
            throw new CacheRecordFormatException($"ожидается дата и время ISO-8601, получено {Describe(element.ValueKind)}");
        }

        return value;
    }

}

/// <summary>
/// Строгое чтение полей одного JSON-объекта записи кеша. Каждое поле читается не более одного раза; после чтения
/// всех ожидаемых полей вызывается <see cref="Seal"/>, который отвергает непрочитанные (неизвестные) поля.
/// </summary>
internal sealed class CacheObject
{
    private readonly Dictionary<string, JsonElement> _properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    internal CacheObject(JsonElement element)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!_properties.TryAdd(property.Name, property.Value.Clone()))
            {
                throw new CacheRecordFormatException($"поле «{property.Name}» встречается более одного раза");
            }
        }
    }

    /// <summary>Есть ли поле (и не прочитано ли оно ещё).</summary>
    public bool Has(string name) => _properties.ContainsKey(name);

    /// <summary>Обязательное поле.</summary>
    public JsonElement Require(string name) =>
        Take(name) ?? throw new CacheRecordFormatException($"нет обязательного поля «{name}»");

    /// <summary>Необязательное поле или <see langword="null"/>.</summary>
    public JsonElement? Take(string name)
    {
        _read.Add(name);
        return _properties.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>Обязательная строка.</summary>
    public string RequireString(string name) => CacheJson.String(Require(name));

    /// <summary>Строка либо <see langword="null"/> (поля нет или оно null).</summary>
    public string? OptionalString(string name) => Take(name) is { } value && value.ValueKind != JsonValueKind.Null
        ? CacheJson.String(value)
        : null;

    /// <summary>Обязательное целое число.</summary>
    public int RequireInt32(string name) => CacheJson.Int32(Require(name));

    /// <summary>Целое число либо <see langword="null"/>.</summary>
    public int? OptionalInt32(string name) => Take(name) is { } value && value.ValueKind != JsonValueKind.Null
        ? CacheJson.Int32(value)
        : null;

    /// <summary>Обязательное логическое значение.</summary>
    public bool RequireBoolean(string name) => Require(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        var other => throw new CacheRecordFormatException($"поле «{name}»: ожидается логическое значение, получено {CacheJson.Describe(other)}"),
    };

    /// <summary>Обязательная дата и время ISO-8601.</summary>
    public DateTimeOffset RequireDateTimeOffset(string name) => CacheJson.DateTimeOffsetValue(Require(name));

    /// <summary>Дата и время либо <see langword="null"/>.</summary>
    public DateTimeOffset? OptionalDateTimeOffset(string name) =>
        Take(name) is { } value && value.ValueKind != JsonValueKind.Null ? CacheJson.DateTimeOffsetValue(value) : null;

    /// <summary>Обязательное значение перечисления по точному имени.</summary>
    public TEnum RequireEnum<TEnum>(string name)
        where TEnum : struct, Enum => CacheJson.EnumValue<TEnum>(Require(name));

    /// <summary>Обязательный вложенный объект.</summary>
    public CacheObject RequireObject(string name) => CacheJson.Object(Require(name));

    /// <summary>Обязательный массив.</summary>
    public JsonElement RequireArray(string name)
    {
        var value = Require(name);
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new CacheRecordFormatException($"поле «{name}»: ожидается массив, получено {CacheJson.Describe(value.ValueKind)}");
        }

        return value;
    }

    /// <summary>Отвергает поля, которые не были прочитаны.</summary>
    public void Seal()
    {
        foreach (var name in _properties.Keys)
        {
            if (!_read.Contains(name))
            {
                throw new CacheRecordFormatException($"неизвестное поле «{name}»");
            }
        }
    }
}
