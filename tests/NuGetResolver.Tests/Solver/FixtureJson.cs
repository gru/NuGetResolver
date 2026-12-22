using System.Globalization;
using System.Text.Json;
using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Значения JSON фикстуры с проверкой типа: любая ошибка — <see cref="FixtureException"/> с путём к месту.
/// </summary>
internal static class FixtureJson
{
    /// <summary>Вызывает фабрику Domain и превращает её исключение в ошибку фикстуры с путём к месту.</summary>
    public static T At<T>(string fixtureName, string path, Func<T> factory, string? prefix = null)
    {
        try
        {
            return factory();
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException)
        {
            var reason = prefix is null ? exception.Message : $"{prefix}: {exception.Message}";
            throw new FixtureException(fixtureName, path, reason, exception);
        }
    }

    public static JsonElement[] Array(JsonElement element, string path, string fixtureName)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new FixtureException(fixtureName, path, $"ожидается массив, получено {Describe(element)}.");
        }

        return [.. element.EnumerateArray()];
    }

    public static string String(JsonElement element, string path, string fixtureName)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FixtureException(fixtureName, path, $"ожидается строка, получено {Describe(element)}.");
        }

        return element.GetString()!;
    }

    public static string NonBlankString(JsonElement element, string path, string fixtureName)
    {
        var text = String(element, path, fixtureName);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FixtureException(fixtureName, path, "строка пуста или состоит из пробельных символов.");
        }

        return text;
    }

    public static bool Bool(JsonElement element, string path, string fixtureName)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return element.GetBoolean();
        }

        throw new FixtureException(fixtureName, path, $"ожидается логическое значение, получено {Describe(element)}.");
    }

    public static int NonNegativeInt(JsonElement element, string path, string fixtureName)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) && value >= 0)
        {
            return value;
        }

        throw new FixtureException(fixtureName, path, $"ожидается неотрицательное целое, получено {Describe(element)}.");
    }

    public static DateTimeOffset DateTime(JsonElement element, string path, string fixtureName)
    {
        var text = String(element, path, fixtureName);
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
        {
            throw new FixtureException(
                fixtureName, path, $"\"{text}\" — не является датой и временем ISO 8601 (например, 2026-01-01T10:00:00Z).");
        }

        return value;
    }

    /// <summary>Разбираает значение перечисления по точному имени.</summary>
    public static TEnum ParseEnum<TEnum>(string text, string path, string fixtureName, string field)
        where TEnum : struct, Enum
    {
        if (!TryParse<TEnum>(text, out var value))
        {
            throw new FixtureException(
                fixtureName,
                path,
                $"поле «{field}»: \"{text}\" — неизвестное значение; допустимы: {string.Join(", ", System.Enum.GetNames<TEnum>())}.");
        }

        return value;
    }

    public static TEnum ParseEnum<TEnum>(JsonElement element, string path, string fixtureName, string field)
        where TEnum : struct, Enum =>
        ParseEnum<TEnum>(String(element, path, fixtureName), path, fixtureName, field);

    private static bool TryParse<TEnum>(string text, out TEnum value)
        where TEnum : struct, Enum
    {
        if (System.Enum.TryParse(text, ignoreCase: false, out value) && System.Enum.IsDefined(value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Путь к полю объекта.</summary>
    public static string Field(string path, string name) => $"{path}.{name}";

    /// <summary>Путь к ключу объекта-словаря.</summary>
    public static string Key(string path, string key) => $"{path}[{JsonSerializer.Serialize(key)}]";

    /// <summary>Путь к элементу массива.</summary>
    public static string Index(string path, int index) => $"{path}[{index}]";

    public static string Describe(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => "объект",
            JsonValueKind.Array => "массив",
            JsonValueKind.String => $"строка \"{element.GetString()}\"",
            JsonValueKind.Number => $"число {element.GetRawText()}",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => element.ValueKind.ToString(),
        };
}

/// <summary>
/// Объект JSON фикстуры с проверкой структуры: повторяющиеся ключи отклоняются при чтении, известные поля
/// читаются явно (<see cref="Require"/>, <see cref="Optional"/>), объекты-словари забираются целиком
/// (<see cref="TakeMap"/>), а <see cref="Seal"/> отклоняет всё, что не было прочитано.
/// </summary>
internal sealed class StrictObject
{
    private readonly string _fixtureName;
    private readonly Dictionary<string, JsonElement> _properties;
    private readonly HashSet<string> _unread;

    private StrictObject(string fixtureName, string path, Dictionary<string, JsonElement> properties)
    {
        _fixtureName = fixtureName;
        Path = path;
        _properties = properties;
        _unread = [.. properties.Keys];
    }

    /// <summary>Путь к объекту в документе.</summary>
    public string Path { get; }

    /// <summary>Читает объект JSON; повторяющийся ключ — ошибка.</summary>
    public static StrictObject From(JsonElement element, string path, string fixtureName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FixtureException(fixtureName, path, $"ожидается объект, получено {FixtureJson.Describe(element)}.");
        }

        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
            {
                throw new FixtureException(
                    fixtureName, FixtureJson.Key(path, property.Name), $"ключ «{property.Name}» встречается в объекте более одного раза.");
            }
        }

        return new StrictObject(fixtureName, path, properties);
    }

    /// <summary>Читает обязательное поле.</summary>
    public JsonElement Require(string name)
    {
        if (!_properties.TryGetValue(name, out var value))
        {
            throw new FixtureException(_fixtureName, FixtureJson.Field(Path, name), $"обязательное поле «{name}» отсутствует.");
        }

        _unread.Remove(name);
        return value;
    }

    /// <summary>Читает необязательное поле; <see langword="null"/>, если его нет.</summary>
    public JsonElement? Optional(string name)
    {
        if (!_properties.TryGetValue(name, out var value))
        {
            return null;
        }

        _unread.Remove(name);
        return value;
    }

    /// <summary>Забирает все оставшиеся ключи как словарь (пакеты, источники пакета, версии, группы, зависимости).</summary>
    public IReadOnlyList<KeyValuePair<string, JsonElement>> TakeMap()
    {
        var map = _properties.Where(property => _unread.Contains(property.Key)).ToArray();
        _unread.Clear();
        return map;
    }

    /// <summary>Отклоняет всё, что не было прочитано.</summary>
    public void Seal()
    {
        if (_unread.Count == 0)
        {
            return;
        }

        var names = string.Join(", ", _unread.Order(StringComparer.Ordinal).Select(static name => $"«{name}»"));
        throw new FixtureException(_fixtureName, Path, $"неизвестное поле: {names}.");
    }
}
