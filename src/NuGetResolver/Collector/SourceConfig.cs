using NuGetResolver.Domain;

namespace NuGetResolver.Collector;

/// <summary>
/// Источник пакетов в настройках Collector'а (задача 4, этап 3; ТЗ §4.3–4.4): ключ NuGet.Config, адрес service index
/// и признак аутентификации. Только явные источники: список задаёт вызывающий код в порядке приоритета (решение 1
/// задачи 4), <c>NuGet.Config</c> не читается.
/// </summary>
/// <param name="Name">Ключ источника — как в NuGet.Config, без изменений; он никогда не становится сегментом пути.</param>
/// <param name="Url">Адрес service index V3: абсолютный http(s)-адрес без учётных данных, query и fragment.</param>
/// <param name="Authenticated">
/// Источник закрытый: его https-origin доверенный явно, и общие учётные данные уходят с первым же запросом.
/// <see langword="false"/> — публичный источник либо источник, к которому учётные данные применяются только после
/// ответа 401.
/// </param>
/// <remarks>
/// Запись проверяется при создании <see cref="CollectorOptions"/>: там же адрес превращается в доменный
/// <see cref="PackageSource"/>, и недопустимый источник отвергается до любого обращения к сети и кешу.
/// </remarks>
public sealed record SourceConfig(string Name, Uri Url, bool Authenticated)
{
    /// <summary>Адрес service index nuget.org.</summary>
    public const string NuGetOrgUrl = "https://api.nuget.org/v3/index.json";

    /// <summary>
    /// Публичный feed nuget.org — единственный источник по умолчанию для вызывающего кода, которому нужен публичный
    /// feed (решение 1 задачи 4): адрес не дублируется в вызывающем коде.
    /// </summary>
    public static SourceConfig NuGetOrg { get; } = new("nuget.org", new Uri(NuGetOrgUrl), Authenticated: false);

    /// <summary>Доменный источник: имя и адрес без секретов.</summary>
    /// <exception cref="ArgumentException">Недопустимое имя или адрес.</exception>
    public PackageSource ToSource() => new(Name, Url);

    /// <summary>Имя и безопасный адрес (без userinfo, query и fragment) — для отчётов.</summary>
    public override string ToString() => Url is null ? Name ?? string.Empty : $"{Name} ({SafeUrl.Of(Url)})";
}
