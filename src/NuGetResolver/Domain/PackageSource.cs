using System.Diagnostics.CodeAnalysis;

namespace NuGetResolver.Domain;

/// <summary>
/// Источник пакетов (feed), отождествляемый с политикой источников snapshot (ТЗ §3, §4.3, §9.2).
/// </summary>
/// <remarks>
/// <para><see cref="Name"/> — ключ источника в конфигурации (атрибут <c>key</c> source в NuGet.Config) в исходном
/// виде: например «nuget.org», «internal», «Microsoft Visual Studio Offline Packages». Он нужен для отчёта
/// и для передачи политики источников в restore-проверку, поэтому модель сохраняет его без изменений.
/// Имя не является сегментом пути: безопасные имена файлов кеша строит Storage.</para>
/// <para><see cref="Url"/> — адрес service index без секретов: только http/https, без учётных данных в URL,
/// без query и fragment (туда чаще всего попадают токены). URL с секретом модель не пропустит в кеш и отчёт.</para>
/// </remarks>
public sealed record PackageSource
{
    /// <summary>Создаёт источник.</summary>
    /// <exception cref="ArgumentException">Недопустимое имя или адрес.</exception>
    public PackageSource(string name, Uri url)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException(
                $"Ключ источника должен быть непустой строкой без управляющих символов и без пробелов по краям, " +
                $"получено: \"{name}\".", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(url);
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException($"Адрес источника \"{url}\" должен начинаться с http:// или https://.", nameof(url));
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            throw new ArgumentException("Адрес источника не должен содержать учётные данные.", nameof(url));
        }

        if (!string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
        {
            throw new ArgumentException(
                "Адрес источника не должен содержать query или fragment (туда попадают токены доступа).", nameof(url));
        }

        Name = name;
        Url = url;
    }

    /// <summary>Создаёт источник из строки адреса.</summary>
    /// <exception cref="ArgumentException">Недопустимое имя или адрес.</exception>
    public PackageSource(string name, string url)
        : this(name, ParseUrl(name, url))
    {
    }

    /// <summary>Ключ источника из конфигурации — имя в отчёте и политике источников.</summary>
    public string Name { get; }

    /// <summary>Адрес service index без секретов.</summary>
    public Uri Url { get; }

    /// <summary>
    /// Признак допустимого ключа источника: непустой, без управляющих символов, без пробелов по краям
    /// (пробелы внутри допустимы).
    /// </summary>
    public static bool IsValidName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Name;

    private static Uri ParseUrl(string name, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            throw new ArgumentException($"\"{url}\" — не является абсолютным адресом источника \"{name}\".", nameof(url));
        }

        return parsed;
    }
}

/// <summary>
/// Безопасный идентификатор контекста доступа, к которому привязаны результаты проверки скачиваемости
/// (ТЗ §9.4, п. 7–8): не секрет и не производная секрета.
/// </summary>
/// <remarks>
/// Offline-режим использует только результаты своего контекста; результат другого контекста — недостаток данных,
/// а не доступность. Смена credentials означает новый идентификатор.
/// </remarks>
public sealed record AccessContext
{
    /// <summary>Контекст без учётных данных (публичные feeds).</summary>
    public static AccessContext Anonymous { get; } = new("anonymous");

    private AccessContext(string id)
    {
        Id = id;
    }

    /// <summary>Идентификатор контекста — непустая строка без пробельных символов.</summary>
    public string Id { get; }

    /// <summary>
    /// Создаёт контекст доступа. Идентификатор должен быть непустой строкой без пробельных символов
    /// (например, «anonymous» или «user:alice»); это не путь, поэтому остальные символы не ограничены.
    /// </summary>
    /// <exception cref="FormatException">Пустой идентификатор или содержащий пробельные символы.</exception>
    public static AccessContext Create(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || ContainsWhiteSpace(id))
        {
            throw new FormatException(
                $"Идентификатор контекста доступа должен быть непустой строкой без пробельных символов, получено: \"{id}\".");
        }

        return new AccessContext(id!);
    }

    private static bool ContainsWhiteSpace(string value)
    {
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }
}
