using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;

namespace NuGetResolver.Collector;

/// <summary>
/// Настройки одного сбора (задача 4, этап 3; ТЗ §9, §12: пути, источники, учётные данные, попытки, таймауты, предел
/// параллелизма и срок актуальности проверки настраиваемы). Неизменяемое значение: всё, что проверяется, проверяется
/// в конструкторе — до любого обращения к сети и кешу.
/// </summary>
/// <remarks>
/// <para>Источники — только явные, в порядке приоритета (<see cref="SourcePriorityPolicy.ExplicitPriority"/>): с большим
/// приоритетом считается источник, объявленный раньше.</para>
/// <para>Контекст доступа (<see cref="AccessContext"/>) — безопасный идентификатор, к которому привязаны результаты
/// проверки скачиваемости (ТЗ §9.4 п. 7): без учётных данных это <see cref="AccessContext.Anonymous"/>, вместе с
/// учётными данными — только явный идентификатор от вызывающего кода. Он не выводится из секрета (в том числе хешем):
/// смена учётных данных — это смена идентификатора, и прежние результаты проверки перестают считаться своими.</para>
/// <para>Секреты в настройках хранятся только в <see cref="Credentials"/>; их значение заголовка строит
/// <see cref="RequestAuthenticator"/> и только для доверенного https-origin.</para>
/// </remarks>
public sealed class CollectorOptions
{
    /// <summary>Предел одновременных HTTP-запросов по умолчанию.</summary>
    public const int DefaultMaxParallelism = 4;

    /// <summary>Предел раундов «собрать недостающее и пересчитать» по умолчанию.</summary>
    public const int DefaultMaxRounds = 10;

    /// <summary>Срок актуальности результата проверки скачиваемости по умолчанию: 24 часа (ТЗ §9.4 п. 7).</summary>
    public static readonly TimeSpan DefaultAvailabilityTtl = TimeSpan.FromHours(24);

    /// <summary>Предел времени всего сбора по умолчанию: 10 минут.</summary>
    public static readonly TimeSpan DefaultOverallTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Срок жизни метаданных версии по умолчанию: 24 часа (ТЗ §9.3: политика refresh учитывает возможность
    /// изменения метаданных или содержимого на приватных feeds).</summary>
    public static readonly TimeSpan DefaultMetadataTtl = TimeSpan.FromHours(24);

    private readonly IReadOnlyList<SourceConfig> _sources;

    /// <summary>
    /// Создаёт настройки сбора.
    /// </summary>
    /// <param name="cachePath">Каталог файлового кеша; создаётся при необходимости.</param>
    /// <param name="sources">Источники в порядке приоритета; хотя бы один.</param>
    /// <param name="transport">Транспорт — единственный канал в сеть.</param>
    /// <param name="credentials">Общая пара учётных данных для всех закрытых feeds или <see langword="null"/> (публичные feeds).</param>
    /// <param name="accessContext">Контекст доступа: без учётных данных — <see langword="null"/> (anonymous), вместе с ними — обязательный явный идентификатор.</param>
    /// <param name="retryPolicy">Политика повторов; по умолчанию — рекомендуемые значения ТЗ §9.6 на тех же часах <paramref name="now"/>.</param>
    /// <param name="availabilityTtl">Срок актуальности результата проверки скачиваемости; по умолчанию 24 часа.</param>
    /// <param name="maxParallelism">Предел одновременных HTTP-запросов; по умолчанию 4.</param>
    /// <param name="overallTimeout">Предел времени всего сбора; по умолчанию 10 минут, <see cref="Timeout.InfiniteTimeSpan"/> — без предела.</param>
    /// <param name="maxRounds">Предел раундов «собрать недостающее и пересчитать»; по умолчанию 10, 0 — только обход от roots.</param>
    /// <param name="now">Часы: время проверок, записей кеша и предела времени; по умолчанию системные.</param>
    /// <param name="searchOptions">Настройки промежуточных и итогового поисков или <see langword="null"/> — настройки Solver'а по умолчанию.</param>
    /// <param name="metadataTtl">Срок жизни метаданных версии (ТЗ §9.3, §9.4 п. 7: отдельно от срока актуальности проверки):
    /// по истечении метаданные запрашиваются заново; по умолчанию 24 часа, <see cref="Timeout.InfiniteTimeSpan"/> — без
    /// срока, <see cref="TimeSpan.Zero"/> — перепроверять при каждом collect.</param>
    /// <param name="logSink">Приёмник строк журнала обменов с повторами (ТЗ §9.6) или <see langword="null"/> — журнал
    /// собирается только в отчёт. Вызывается из параллельных задач сбора по одному за раз, в порядке наступления;
    /// исключение приёмника поглощается — строка остаётся в отчёте, сбор продолжается, из <c>Collect</c> оно не выходит.</param>
    /// <exception cref="ArgumentNullException"><paramref name="sources"/> или <paramref name="transport"/> равен null.</exception>
    /// <exception cref="ArgumentException">
    /// Пустой путь кеша, нет источников, источник недопустим или два источника дают один ключ кеша, учётные данные
    /// заданы без явного идентификатора контекста доступа (или идентификатор задан без учётных данных), закрытый
    /// источник использует http при заданных учётных данных.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">Отрицательный срок, предел параллелизма меньше 1, неположительный предел времени или отрицательный предел раундов.</exception>
    public CollectorOptions(
        string cachePath,
        IReadOnlyList<SourceConfig> sources,
        ITransport transport,
        Credentials? credentials = null,
        AccessContext? accessContext = null,
        RetryPolicy? retryPolicy = null,
        TimeSpan? availabilityTtl = null,
        int maxParallelism = DefaultMaxParallelism,
        TimeSpan? overallTimeout = null,
        int maxRounds = DefaultMaxRounds,
        Func<DateTimeOffset>? now = null,
        SearchOptions? searchOptions = null,
        TimeSpan? metadataTtl = null,
        Action<CollectLogEntry>? logSink = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cachePath);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(transport);

        var clock = now ?? (static () => DateTimeOffset.UtcNow);

        // Учётные данные и контекст доступа согласованы: идентификатор не выводится из секрета и не подменяет anonymous.
        var effectiveContext = ResolveAccessContext(credentials, accessContext);

        if (sources.Count == 0)
        {
            throw new ArgumentException("Нужен хотя бы один источник пакетов.", nameof(sources));
        }

        var packageSources = new List<PackageSource>(sources.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (source is null)
            {
                throw new ArgumentException("Список источников содержит null.", nameof(sources));
            }

            // Имя источника — не секрет: оно попадает в манифест и отчёты.
            if (!PackageSource.IsValidName(source.Name))
            {
                throw new ArgumentException(
                    $"Ключ источника должен быть непустой строкой без управляющих символов и без пробелов по краям, получено: «{source.Name}».",
                    nameof(sources));
            }

            var url = ValidateUrl(source, nameof(sources));
            var packageSource = new PackageSource(source.Name, url);
            if (!keys.Add(NuGetResolver.Storage.CachePath.SourceKey(packageSource.Name)))
            {
                throw new ArgumentException(
                    $"Источник «{packageSource.Name}» встречается в списке более одного раза либо отличается от другого только регистром: " +
                    "их данные лежали бы в одном каталоге кеша.",
                    nameof(sources));
            }

            // По http секрет не передаётся: это ошибка конфигурации, а не запрос без заголовка.
            if (source.Authenticated && credentials is not null && url.Scheme == Uri.UriSchemeHttp)
            {
                throw new ArgumentException(
                    $"Аутентифицированный источник «{packageSource.Name}» должен использовать https — по незащищённому адресу учётные данные не передаются: {SafeUrl.Of(url)}.",
                    nameof(sources));
            }

            packageSources.Add(packageSource);
        }

        if (availabilityTtl is { } ttl && ttl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(availabilityTtl), ttl, "Срок актуальности не может быть отрицательным.");
        }

        if (metadataTtl is { } metadata && metadata < TimeSpan.Zero && metadata != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(metadataTtl), metadata, "Срок жизни метаданных не может быть отрицательным.");
        }

        if (maxParallelism < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxParallelism), maxParallelism, "Предел параллелизма должен быть не меньше 1.");
        }

        var timeout = overallTimeout ?? DefaultOverallTimeout;
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(overallTimeout), timeout, "Предел времени должен быть положительным.");
        }

        if (maxRounds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRounds), maxRounds, "Предел раундов не может быть отрицательным.");
        }

        CachePath = cachePath;
        _sources = [.. sources];
        PackageSources = [.. packageSources];
        Transport = transport;
        Credentials = credentials;
        AccessContext = effectiveContext;
        RetryPolicy = retryPolicy ?? new RetryPolicy(now: clock);
        AvailabilityTtl = availabilityTtl ?? DefaultAvailabilityTtl;
        MaxParallelism = maxParallelism;
        OverallTimeout = timeout;
        MaxRounds = maxRounds;
        Now = clock;
        SearchOptions = searchOptions;
        MetadataTtl = metadataTtl ?? DefaultMetadataTtl;
        LogSink = logSink;
    }

    /// <summary>Каталог файлового кеша — как задан вызывающим кодом.</summary>
    public string CachePath { get; }

    /// <summary>Источники в порядке приоритета, в порядке объявления.</summary>
    public IReadOnlyList<SourceConfig> Sources => _sources;

    /// <summary>Источники как доменные <see cref="PackageSource"/>, в порядке приоритета.</summary>
    internal IReadOnlyList<PackageSource> PackageSources { get; }

    /// <summary>Политика выбора источника: источники заданы явно, их порядок и есть приоритет.</summary>
    public SourcePriorityPolicy SourcePriority => SourcePriorityPolicy.ExplicitPriority;

    /// <summary>Транспорт — единственный канал в сеть.</summary>
    public ITransport Transport { get; }

    /// <summary>Общая пара учётных данных для всех закрытых feeds или <see langword="null"/>.</summary>
    public Credentials? Credentials { get; }

    /// <summary>Контекст доступа запуска: <see cref="AccessContext.Anonymous"/> без учётных данных либо явный идентификатор.</summary>
    public AccessContext AccessContext { get; }

    /// <summary>Политика повторов временных ошибок.</summary>
    public RetryPolicy RetryPolicy { get; }

    /// <summary>Срок актуальности результата проверки скачиваемости — отдельно от метаданных.</summary>
    public TimeSpan AvailabilityTtl { get; }

    /// <summary>Предел одновременных HTTP-запросов.</summary>
    public int MaxParallelism { get; }

    /// <summary>Предел времени всего сбора.</summary>
    public TimeSpan OverallTimeout { get; }

    /// <summary>Предел раундов «собрать недостающее и пересчитать».</summary>
    public int MaxRounds { get; }

    /// <summary>Часы: время проверок, записей кеша и предела времени.</summary>
    public Func<DateTimeOffset> Now { get; }

    /// <summary>Настройки промежуточных и итогового поисков или <see langword="null"/> — настройки Solver'а по умолчанию.</summary>
    public SearchOptions? SearchOptions { get; }

    /// <summary>
    /// Срок жизни метаданных версии — отдельно от срока актуальности проверки (ТЗ §9.3: «политика refresh учитывает
    /// возможность изменения метаданных или содержимого на приватных feeds»). Метаданные, полученные раньше чем на
    /// этот срок, collect запрашивает заново; <see cref="Timeout.InfiniteTimeSpan"/> — без срока.
    /// </summary>
    public TimeSpan MetadataTtl { get; }

    /// <summary>Приёмник строк журнала обменов с повторами (ТЗ §9.6) или <see langword="null"/> — журнал собирается только в отчёт.
    /// Исключение приёмника поглощается: диагностический наблюдатель не прерывает сбор данных.</summary>
    public Action<CollectLogEntry>? LogSink { get; }

    /// <summary>
    /// Политика чтения кеша этого запуска — та же, с которой Collector открывает snapshot в раундах и в итоге.
    /// Ей пользуется offline-режим (ТЗ §9.4 п. 8: offline видит ровно то, что зафиксировано в snapshot в том же
    /// контексте доступа и с тем же сроком актуальности).
    /// </summary>
    public SnapshotPolicy CreateSnapshotPolicy() =>
        new(AccessContext, AvailabilityTtl, Now(), SourcePriorityPolicy.ExplicitPriority);

    /// <summary>
    /// Контекст доступа по правилу ТЗ §9.4 п. 7: без учётных данных — anonymous, вместе с ними — только явный
    /// идентификатор. Сообщения об ошибке не содержат ни секрета, ни его частей.
    /// </summary>
    private static AccessContext ResolveAccessContext(Credentials? credentials, AccessContext? accessContext)
    {
        if (credentials is null)
        {
            return accessContext is null || accessContext.Equals(AccessContext.Anonymous)
                ? AccessContext.Anonymous
                : throw new ArgumentException(
                    "Без учётных данных контекст доступа — anonymous: идентификатор задаётся только вместе с учётными данными.",
                    nameof(accessContext));
        }

        if (accessContext is null || accessContext.Equals(AccessContext.Anonymous))
        {
            throw new ArgumentException(
                "Заданы учётные данные: нужен явный идентификатор контекста доступа (AccessContext.Create), не «anonymous». " +
                "Идентификатор не выводится из секрета — при смене учётных данных задайте новый.",
                nameof(accessContext));
        }

        return accessContext;
    }

    // Адрес источника проверяется в порядке, при котором сообщение об ошибке никогда не повторяет адрес: в нём могли
    // бы оказаться учётные данные или токен из query. Доменный PackageSource проверяет то же самое, но его сообщения
    // адрес цитируют.
    private static Uri ValidateUrl(SourceConfig source, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(source.Url);
        var url = source.Url;
        if (!url.IsAbsoluteUri)
        {
            throw new ArgumentException(
                $"Адрес источника «{source.Name}» должен быть абсолютным (например, https://api.nuget.org/v3/index.json).",
                parameterName);
        }

        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException(
                $"Адрес источника «{source.Name}» должен использовать http:// или https://, получена схема «{url.Scheme}».",
                parameterName);
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            throw new ArgumentException(
                $"Адрес источника «{source.Name}» не должен содержать учётные данные: пароль и токен задаются отдельно от адреса.",
                parameterName);
        }

        if (!string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
        {
            throw new ArgumentException(
                $"Адрес источника «{source.Name}» не должен содержать query или fragment (туда попадают токены доступа).",
                parameterName);
        }

        return url;
    }
}
