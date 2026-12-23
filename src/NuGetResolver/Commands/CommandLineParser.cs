using System.Globalization;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;

namespace NuGetResolver.Commands;

/// <summary>Команда CLI (ТЗ §12).</summary>
public enum CliCommand
{
    /// <summary>Получить или обновить метаданные и проверки скачиваемости в кеше.</summary>
    Collect = 0,

    /// <summary>Найти центральные версии по кешу и записать <c>Directory.Packages.props</c>.</summary>
    Resolve = 1,

    /// <summary>Осмотреть кеш без сети (<c>cache verify</c>): целостность, содержимое, недостающее для требований.</summary>
    Cache = 2,
}

/// <summary>Режим <c>resolve</c>: только локальный кеш либо сбор данных с последующим чтением кеша.</summary>
public enum ResolveMode
{
    /// <summary>Только кеш: ни одного обращения к feeds.</summary>
    Offline = 0,

    /// <summary>Сначала <c>collect</c>, затем то же, что <see cref="Offline"/>, с теми же опциями.</summary>
    Refresh = 1,
}

/// <summary>Результат разбора командной строки: справка, ошибка использования или готовый вызов команды.</summary>
public abstract record CommandLine;

/// <summary>Запрошена справка (<c>--help</c>, <c>-h</c>, <c>help</c>).</summary>
public sealed record CommandLineHelp : CommandLine;

/// <summary>Ошибка использования: неверная команда, опция или их сочетание — код выхода <see cref="ExitCodes.InvalidInput"/>.</summary>
public sealed record CommandLineError(IReadOnlyList<string> Errors) : CommandLine;

/// <summary>Готовый вызов команды.</summary>
/// <param name="Command">Команда.</param>
/// <param name="RequirementsPath">Файл требований — полный путь; <see langword="null"/> только у <c>cache verify</c> без файла.</param>
/// <param name="Mode">Режим <c>resolve</c>; для остальных команд — <see langword="null"/>.</param>
/// <param name="ModeImplicit">Режим не указан и взят <see cref="ResolveMode.Offline"/> — команда печатает подсказку.</param>
/// <param name="Options">Опции с заполненными значениями по умолчанию.</param>
public sealed record CommandLineInvocation(
    CliCommand Command,
    string? RequirementsPath,
    ResolveMode? Mode,
    bool ModeImplicit,
    CliOptions Options) : CommandLine;

/// <summary>
/// Опции командной строки после разбора (задача 7): значения по умолчанию взяты из констант библиотеки, пути
/// приведены к полным. Секреты хранятся только в <see cref="Credentials"/>, чья запись в строку их скрывает.
/// </summary>
public sealed record CliOptions
{
    /// <summary>Каталог кеша в текущем каталоге по умолчанию.</summary>
    public const string DefaultCacheDirectory = ".nuget-resolver";

    /// <summary>Имя каталога кеша внутри <see cref="DefaultCacheDirectory"/>.</summary>
    public const string CacheDirectoryName = "cache";

    /// <summary>Имя файла результата по умолчанию в текущем каталоге.</summary>
    public const string DefaultOutputFileName = "Directory.Packages.props";

    /// <summary>
    /// Предел времени итогового поиска по умолчанию: 60 секунд. Предел числа состояний ограничивает число
    /// вычислений, а не их длительность, поэтому для настоящих графов нужен ещё и предел времени.
    /// </summary>
    public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromSeconds(60);

    /// <summary>Полный путь каталога кеша.</summary>
    public string CachePath { get; init; } = Path.GetFullPath(Path.Combine(DefaultCacheDirectory, CacheDirectoryName));

    /// <summary>Полный путь файла результата <c>Directory.Packages.props</c>.</summary>
    public string OutputPath { get; init; } = Path.GetFullPath(DefaultOutputFileName);

    /// <summary>Полный путь JSON-отчёта или <see langword="null"/> — отчёт не пишется.</summary>
    public string? ReportPath { get; init; }

    /// <summary>Источники в порядке приоритета; по умолчанию один nuget.org.</summary>
    public IReadOnlyList<SourceConfig> Sources { get; init; } = [SourceConfig.NuGetOrg];

    /// <summary>Общая пара учётных данных для закрытых feeds или <see langword="null"/>.</summary>
    public Credentials? Credentials { get; init; }

    /// <summary>Контекст доступа, к которому привязаны результаты проверки скачиваемости.</summary>
    public AccessContext AccessContext { get; init; } = AccessContext.Anonymous;

    /// <summary>Пароль задан опцией <c>--password</c>, а не переменной окружения — команда печатает предупреждение.</summary>
    public bool PasswordOnCommandLine { get; init; }

    /// <summary>Срок актуальности результата проверки скачиваемости.</summary>
    public TimeSpan AvailabilityTtl { get; init; } = CollectorOptions.DefaultAvailabilityTtl;

    /// <summary>Попыток HTTP-запроса всего — исходная и повторы.</summary>
    public int MaxAttempts { get; init; } = RetryPolicy.DefaultMaxAttempts;

    /// <summary>Таймаут одного HTTP-запроса.</summary>
    public TimeSpan RequestTimeout { get; init; } = HttpClientTransport.DefaultRequestTimeout;

    /// <summary>Предел одновременных HTTP-запросов.</summary>
    public int Parallelism { get; init; } = CollectorOptions.DefaultMaxParallelism;

    /// <summary>Предел времени всего сбора.</summary>
    public TimeSpan OverallTimeout { get; init; } = CollectorOptions.DefaultOverallTimeout;

    /// <summary>Стратегия, перекрывающая <c>requirements.json</c>, или <see langword="null"/> — стратегия из файла.</summary>
    public OptimizationStrategy? Strategy { get; init; }

    /// <summary>Предел состояний поиска на один вызов.</summary>
    public int MaxStates { get; init; } = SearchOptions.DefaultMaxStates;

    /// <summary>Предел времени итогового поиска.</summary>
    public TimeSpan TimeLimit { get; init; } = DefaultTimeLimit;
}

/// <summary>
/// Разбор командной строки (задача 7; ТЗ §12). Строгий, как и парсер <c>requirements.json</c>: неизвестная опция,
/// повтор одиночной опции, опция не своего режима и невалидное значение — ошибка с кодом
/// <see cref="ExitCodes.InvalidInput"/>, а не молчаливое значение по умолчанию.
/// </summary>
/// <remarks>
/// <para>Сообщения об ошибке никогда не повторяют адрес источника и значение <c>--access-context</c>: там мог бы
/// оказаться секрет, указанный не в своё место. Значения прочих опций цитируются — по ним пользователь находит опечатку.</para>
/// <para>Учётные данные берутся из опций, а если опции нет — из переменных окружения; каждое значение перекрывается
/// отдельно.</para>
/// </remarks>
public static class CommandLineParser
{
    /// <summary>Переменная окружения с именем пользователя.</summary>
    public const string UsernameVariable = "NUGET_RESOLVER_USERNAME";

    /// <summary>Переменная окружения с паролем — предпочтительный способ его задания.</summary>
    public const string PasswordVariable = "NUGET_RESOLVER_PASSWORD";

    /// <summary>Переменная окружения с идентификатором контекста доступа.</summary>
    public const string AccessContextVariable = "NUGET_RESOLVER_ACCESS_CONTEXT";

    private const string CollectHint = "collect и resolve --refresh";

    private const string ResolveHint = "resolve";

    private const string SearchHint = "resolve и cache verify";

    // Опции, действующие только в сетевых командах; настройки поиска — общие для resolve и cache verify; действующие
    // только в resolve; многократные.
    private static readonly string[] NetworkOptions = ["source", "auth", "username", "password", "max-attempts", "request-timeout", "parallelism", "overall-timeout"];

    private static readonly string[] SearchOptionNames = ["strategy", "max-states", "time-limit"];

    private static readonly string[] OutputOptionNames = ["output", "report"];

    private static readonly string[] SharedOptions = ["cache", "access-context", "availability-ttl"];

    /// <summary>Справка по командам, опциям и кодам выхода.</summary>
    public static string Usage { get; } =
        """
        nuget-resolver — центральные версии NuGet-пакетов для Directory.Packages.props (CPM и transitive pinning).

        Использование:
          nuget-resolver collect  <requirements.json> [опции сбора]
          nuget-resolver resolve  <requirements.json> [--offline | --refresh] [опции поиска] [опции resolve] [опции сбора]
          nuget-resolver cache verify [<requirements.json>] [опции поиска]

        Команды:
          collect   Получить или обновить в кеше метаданные пакетов и проверки скачиваемости.
          resolve   Найти центральные версии по кешу и записать Directory.Packages.props.
                    --offline  только локальный кеш, без обращений к feeds (по умолчанию, с подсказкой);
                    --refresh  сначала collect, затем то же, что --offline, с теми же опциями.
          cache     Осмотреть кеш без сети; ничего не переписывает и не обращается к feeds.
                    verify     схема, источники, пакеты и версии, доступность, повреждённые файлы; с файлом
                               требований — ещё статус поиска и список недостающего.
          Результат resolve не проверен стандартным NuGet: проверка restore — отдельная команда validate.

        Общие опции:
          --cache <dir>               Каталог кеша (по умолчанию ./.nuget-resolver/cache).
          --access-context <id>       Идентификатор контекста доступа: им помечены результаты проверки
                                      скачиваемости. Обязателен вместе с учётными данными; в --offline им
                                      читают кеш, собранный с учётными данными. Переменная окружения:
                                      NUGET_RESOLVER_ACCESS_CONTEXT.
          --availability-ttl 24h      Срок актуальности проверки скачиваемости.
          -h, --help                  Эта справка.

        Опции сбора (collect и resolve --refresh):
          --source Name=Url           Источник пакетов в порядке приоритета; можно повторять. Без них — nuget.org.
          --auth Name                 Источник закрытый: учётные данные уходят с первым же запросом; можно повторять.
          --username <u>              Общая пара учётных данных для всех закрытых feeds. Переменные окружения:
          --password <p>              NUGET_RESOLVER_USERNAME и NUGET_RESOLVER_PASSWORD; пароль лучше задавать
                                      переменной окружения, а не в командной строке.
          --max-attempts 3            Попыток HTTP-запроса всего.
          --request-timeout 30s       Таймаут одного HTTP-запроса.
          --parallelism 4             Предел одновременных HTTP-запросов.
          --overall-timeout 10m       Предел времени всего сбора.

        Опции поиска (resolve и cache verify):
          --strategy minimal|latest   Стратегия оптимизации — перекрывает requirements.json.
          --max-states 20000          Предел состояний поиска.
          --time-limit 60s            Предел времени итогового поиска (сбор ограничен --overall-timeout).

        Опции resolve:
          --output <props>            Файл результата (по умолчанию ./Directory.Packages.props). Пишется только
                                      когда решение найдено; иначе существующий файл не тронут.
          --report <json>             Машиночитаемый отчёт; пишется и при отсутствии решения.

        Время задаётся числом с единицей: 30s, 10m, 24h.

        Коды выхода:
          0 Optimal (для collect: все источники доступны; для cache verify: кеш цел и недостающего нет)
          1 Feasible                                       2 Unsatisfiable
          3 IncompleteMetadata (для cache verify: с файлом требований данные неполны)
          4 SearchLimitReached                             5 InvalidInput
          6 CollectionFailed (для cache verify: повреждённые файлы или другая схема кеша)
          7 ValidationFailed                               8 непредвиденная ошибка
          130 отмена (Ctrl-C)
        """;

    /// <summary>
    /// Разбирает аргументы командной строки; учётные данные и идентификатор контекста доступа, не заданные опциями,
    /// берутся из переменных окружения процесса.
    /// </summary>
    public static CommandLine Parse(IReadOnlyList<string> args) =>
        Parse(args, static name => Environment.GetEnvironmentVariable(name));

    /// <summary>
    /// Разбирает аргументы командной строки.
    /// </summary>
    /// <param name="args">Аргументы без имени программы.</param>
    /// <param name="environmentVariables">Чтение переменных окружения по имени.</param>
    /// <exception cref="ArgumentNullException">Аргумент — <see langword="null"/>.</exception>
    public static CommandLine Parse(IReadOnlyList<string> args, Func<string, string?> environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(environmentVariables);

        if (args.Count == 0)
        {
            return new CommandLineError(["Команда не указана: ожидается collect, resolve или cache verify."]);
        }

        switch (args[0])
        {
            case null or "":
                return new CommandLineError(["Команда не указана: ожидается collect, resolve или cache verify."]);
            case "-h" or "--help" or "help":
                return new CommandLineHelp();
            case "collect" or "resolve" or "cache":
                break;
            case "validate":
                return new CommandLineError(["Команда «validate» пока не реализована (задача 8)."]);
            case var first when first.StartsWith('-'):
                return new CommandLineError([$"Первой идёт команда (collect, resolve или cache verify), затем опции; получена опция «{first}»."]);
            case var first:
                return new CommandLineError([$"Неизвестная команда «{first}»."]);
        }

        var command = args[0] switch
        {
            "collect" => CliCommand.Collect,
            "cache" => CliCommand.Cache,
            _ => CliCommand.Resolve,
        };

        // У cache единственная подкоманда — verify; аргументы команды идут после неё.
        var firstArgument = 1;
        if (command == CliCommand.Cache)
        {
            switch (args.Count > 1 ? args[1] : null)
            {
                case "-h" or "--help":
                    return new CommandLineHelp();
                case "verify":
                    firstArgument = 2;
                    break;
                case null or "":
                    return new CommandLineError(["Не указана подкоманда cache: ожидается cache verify."]);
                case var verb:
                    return new CommandLineError([$"Неизвестная подкоманда «{verb}» у cache: ожидается cache verify."]);
            }
        }

        var errors = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var sources = new List<string>();
        var authenticated = new List<string>();
        var modes = new List<string>();
        var hasRequirements = false;
        string? requirementsPath = null;

        for (var index = firstArgument; index < args.Count; index++)
        {
            var token = args[index];
            if (token is null)
            {
                errors.Add("Аргументы команды не могут быть пустыми.");
                continue;
            }

            if (token is "-h" or "--help")
            {
                return new CommandLineHelp();
            }

            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                if (token.StartsWith('-'))
                {
                    errors.Add($"Неизвестная опция «{token}»: опции пишутся с двумя дефисами.");
                }
                else if (hasRequirements)
                {
                    errors.Add($"Лишний аргумент «{token}»: файл требований указывается один раз.");
                }
                else
                {
                    hasRequirements = true;
                    requirementsPath = token;
                }

                continue;
            }

            var body = token[2..];
            var separator = body.IndexOf('=');
            var name = separator < 0 ? body : body[..separator];
            var inline = separator < 0 ? null : body[(separator + 1)..];

            if (name is "offline" or "refresh")
            {
                if (inline is not null)
                {
                    errors.Add($"Опция --{name} не принимает значение.");
                }

                if (command != CliCommand.Resolve)
                {
                    errors.Add(NotApplicable(name, ResolveHint));
                }

                if (!modes.Contains(name))
                {
                    modes.Add(name);
                }

                continue;
            }

            if (!IsKnown(name))
            {
                errors.Add(name.Length == 0 ? $"Неизвестная опция «{token}»." : $"Неизвестная опция «--{name}».");
                continue;
            }

            var mode = ModeOf(modes);
            if (!Applies(name, command, mode))
            {
                errors.Add(NotApplicable(name, HintOf(name)));
                continue;
            }

            string value;
            if (inline is not null)
            {
                value = inline;
            }
            else if (index + 1 < args.Count && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++index];
            }
            else
            {
                errors.Add($"Опция --{name} требует значение.");
                continue;
            }

            if (value is null)
            {
                errors.Add($"Значение --{name} не может быть пустым аргументом.");
                continue;
            }

            if (IsMultiValued(name))
            {
                (name == "source" ? sources : authenticated).Add(value);
            }
            else if (!values.TryAdd(name, value))
            {
                errors.Add($"Опция --{name} указана более одного раза.");
            }
        }

        // Файл требований обязателен везде, кроме cache verify без файла — чистого осмотра кеша.
        if (!hasRequirements && command != CliCommand.Cache)
        {
            errors.Add("Не указан файл требований (requirements.json).");
        }

        if (modes.Count > 1)
        {
            errors.Add("--offline и --refresh взаимоисключают друг друга: укажите один режим.");
        }

        // Учётные данные, где бы они ни были заданы: их значение не цитируется в сообщениях об ошибке — пароль могли
        // по ошибке подставить не в ту опцию.
        var secrets = new[]
        {
            values.GetValueOrDefault("password"),
            values.GetValueOrDefault("username"),
            environmentVariables(PasswordVariable),
            environmentVariables(UsernameVariable),
        }.Where(static secret => !string.IsNullOrEmpty(secret)).Select(static secret => secret!).ToArray();

        var modeOf = ModeOf(modes);
        var networked = command == CliCommand.Collect || modeOf == ResolveMode.Refresh;

        // Источники: имя — ключ NuGet.Config как есть, адрес проверяется по правилам CollectorOptions, но сообщение
        // об ошибке называет только имя: в адресе могли оказаться учётные данные или токен.
        var sourceConfigs = new List<SourceConfig>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < sources.Count; index++)
        {
            var specification = sources[index];
            var equalSign = specification.IndexOf('=');
            if (equalSign <= 0 || equalSign == specification.Length - 1)
            {
                errors.Add($"--source задаётся как Name=Url: в значении №{index + 1} нет знака «=», имени или адреса.");
                continue;
            }

            var name = specification[..equalSign];
            if (!PackageSource.IsValidName(name))
            {
                errors.Add($"Имя источника №{index + 1} должно быть непустой строкой без управляющих символов и без пробелов по краям.");
                continue;
            }

            if (!Uri.TryCreate(specification[(equalSign + 1)..], UriKind.Absolute, out var url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add($"Адрес источника «{name}» должен быть абсолютным и начинаться с http:// или https://.");
                continue;
            }

            if (!string.IsNullOrEmpty(url.UserInfo))
            {
                errors.Add($"Адрес источника «{name}» не должен содержать учётные данные: пароль и токен задаются отдельно (--username, --password).");
                continue;
            }

            if (!string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
            {
                errors.Add($"Адрес источника «{name}» не должен содержать query или fragment: туда попадают токены доступа.");
                continue;
            }

            if (!keys.Add(CachePath.SourceKey(name)))
            {
                errors.Add($"Источник «{name}» встречается более одного раза либо отличается от другого только регистром.");
                continue;
            }

            sourceConfigs.Add(new SourceConfig(name, url, Authenticated: false));
        }

        foreach (var name in authenticated)
        {
            var match = sourceConfigs.Find(source => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                errors.Add($"Опция --auth «{name}»: источник с таким именем не задан через --source.");
            }
        }

        // Учётные данные: опция перекрывает переменную окружения по каждому значению отдельно.
        var username = Value("username", UsernameVariable);
        var password = Value("password", PasswordVariable);
        var contextId = Value("access-context", AccessContextVariable);
        Credentials? credentials = null;
        var accessContext = AccessContext.Anonymous;

        if (networked)
        {
            if ((username is null) != (password is null))
            {
                errors.Add("Нужны и username, и password: --username и --password либо NUGET_RESOLVER_USERNAME и NUGET_RESOLVER_PASSWORD.");
            }
            else if (username is not null && password is not null)
            {
                try
                {
                    credentials = new Credentials(username, password);
                }
                catch (ArgumentException exception)
                {
                    errors.Add(exception.Message);
                }

                if (contextId is null)
                {
                    errors.Add(
                        "Заданы учётные данные: нужен явный идентификатор контекста доступа (--access-context или NUGET_RESOLVER_ACCESS_CONTEXT). " +
                        "Он не выводится из секрета: при смене учётных данных задайте новый.");
                }
                else if (contextId == AccessContext.Anonymous.Id)
                {
                    // То же правило, что в CollectorOptions: с учётными данными идентификатор не может быть «anonymous».
                    errors.Add("Идентификатор контекста доступа при учётных данных не может быть «anonymous».");
                }
                else if (password.Length > 0 && contextId.Contains(password, StringComparison.Ordinal))
                {
                    // Идентификатор становится частью путей кеша, а учётные данные в кеше не хранятся.
                    errors.Add("Идентификатор контекста доступа не должен содержать пароль.");
                }
            }
            else if (contextId is not null)
            {
                errors.Add(
                    "Без учётных данных контекст доступа — anonymous: --access-context задаётся вместе с учётными данными. " +
                    "В resolve --offline он, наоборот, читает кеш, собранный с учётными данными.");
            }
        }

        if (contextId is not null)
        {
            try
            {
                accessContext = AccessContext.Create(contextId);
            }
            catch (FormatException)
            {
                errors.Add("Идентификатор контекста доступа (--access-context, NUGET_RESOLVER_ACCESS_CONTEXT) должен быть непустой строкой без пробельных символов.");
            }
        }

        // По http секрет не передаётся — ошибка конфигурации, а не запрос без заголовка (то же правило, что в CollectorOptions).
        foreach (var source in sourceConfigs)
        {
            if (credentials is not null && authenticated.Any(name => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase)) && source.Url.Scheme == Uri.UriSchemeHttp)
            {
                errors.Add($"Аутентифицированный источник «{source.Name}» должен использовать https: по незащищённому адресу учётные данные не передаются.");
            }
        }

        var cachePath = ResolvePath("cache", Path.Combine(CliOptions.DefaultCacheDirectory, CliOptions.CacheDirectoryName));
        var outputPath = ResolvePath("output", CliOptions.DefaultOutputFileName)!;
        var reportPath = command == CliCommand.Resolve && values.ContainsKey("report") ? ResolvePath("report", null) : null;
        var ttl = Duration("availability-ttl", CollectorOptions.DefaultAvailabilityTtl);
        var attempts = Number("max-attempts", RetryPolicy.DefaultMaxAttempts);
        var requestTimeout = Duration("request-timeout", HttpClientTransport.DefaultRequestTimeout);
        var parallelism = Number("parallelism", CollectorOptions.DefaultMaxParallelism);
        var overallTimeout = Duration("overall-timeout", CollectorOptions.DefaultOverallTimeout);
        var maxStates = Number("max-states", SearchOptions.DefaultMaxStates);
        var timeLimit = Duration("time-limit", CliOptions.DefaultTimeLimit);
        OptimizationStrategy? strategy = null;
        if (values.TryGetValue("strategy", out var strategyText))
        {
            switch (strategyText)
            {
                case "minimal":
                    strategy = OptimizationStrategy.Minimal;
                    break;
                case "latest":
                    strategy = OptimizationStrategy.Latest;
                    break;
                default:
                    errors.Add($"Значение --strategy должно быть minimal или latest, получено: {Quote(strategyText)}.");
                    break;
            }
        }

        if (errors.Count > 0)
        {
            return new CommandLineError(errors);
        }

        var options = new CliOptions
        {
            CachePath = cachePath!,
            OutputPath = outputPath,
            ReportPath = reportPath,
            Sources = sourceConfigs.Count == 0 ? [SourceConfig.NuGetOrg] : MarkAuthenticated(sourceConfigs, authenticated),
            Credentials = credentials,
            AccessContext = accessContext,
            PasswordOnCommandLine = values.ContainsKey("password"),
            AvailabilityTtl = ttl!.Value,
            MaxAttempts = attempts!.Value,
            RequestTimeout = requestTimeout!.Value,
            Parallelism = parallelism!.Value,
            OverallTimeout = overallTimeout!.Value,
            Strategy = strategy,
            MaxStates = maxStates!.Value,
            TimeLimit = timeLimit!.Value,
        };

        return new CommandLineInvocation(
            command,
            requirementsPath is null ? null : Path.GetFullPath(requirementsPath),
            command == CliCommand.Resolve ? modeOf : null,
            command == CliCommand.Resolve && modes.Count == 0,
            options);

        // ---- Помощники разбора ----

        string? Value(string name, string variable) =>
            values.TryGetValue(name, out var given) ? given : environmentVariables(variable);

        string? ResolvePath(string name, string? fallback)
        {
            var text = values.TryGetValue(name, out var given) ? given : fallback;
            if (text is null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                errors.Add($"Значение --{name} не должно быть пустым.");
                return null;
            }

            try
            {
                return Path.GetFullPath(text);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
            {
                errors.Add($"Недопустимый путь в --{name}: {exception.Message}");
                return null;
            }
        }

        TimeSpan? Duration(string name, TimeSpan fallback)
        {
            if (!values.TryGetValue(name, out var text))
            {
                return fallback;
            }

            if (!TryParseDuration(text, out var duration))
            {
                errors.Add($"Значение --{name} должно быть положительным временем вида 30s, 10m или 24h, получено: {Quote(text)}.");
                return null;
            }

            return duration;
        }

        int? Number(string name, int fallback)
        {
            if (!values.TryGetValue(name, out var text))
            {
                return fallback;
            }

            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                errors.Add($"Значение --{name} должно быть целым числом не меньше 1, получено: {Quote(text)}.");
                return null;
            }

            return number;
        }

        // Значение опции в кавычках — кроме значения, совпадающего с учётными данными.
        string Quote(string text) => secrets.Contains(text, StringComparer.Ordinal) ? "***" : $"«{text}»";
    }

    /// <summary>
    /// Разбирает время опций: неотрицательное число с единицей <c>s</c>, <c>m</c> или <c>h</c> — <c>30s</c>, <c>10m</c>,
    /// <c>24h</c>, <c>1.5h</c>; по инвариантной культуре.
    /// </summary>
    public static bool TryParseDuration(string? text, out TimeSpan duration)
    {
        duration = default;
        if (text is null || text.Length < 2)
        {
            return false;
        }

        var scale = text[^1] switch
        {
            's' => 1m,
            'm' => 60m,
            'h' => 3600m,
            _ => 0m,
        };
        if (scale == 0m)
        {
            return false;
        }

        var number = text[..^1];
        var dot = number.IndexOf('.');
        if (dot != number.LastIndexOf('.'))
        {
            return false;
        }

        var integer = dot < 0 ? number : number[..dot];
        var fraction = dot < 0 ? number : number[(dot + 1)..];
        if (integer.Length == 0 || (dot >= 0 && fraction.Length == 0) || !IsDigits(integer) || !IsDigits(fraction))
        {
            return false;
        }

        if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        var ticks = value * scale * TimeSpan.TicksPerSecond;
        if (ticks < 1m || ticks > TimeSpan.MaxValue.Ticks)
        {
            return false;
        }

        duration = new TimeSpan((long)ticks);
        return true;

        static bool IsDigits(string text)
        {
            foreach (var character in text)
            {
                if (!char.IsAsciiDigit(character))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Каноническая запись времени для отчётов и подсказок — та же форма, что принимают опции: <c>24h</c>, <c>10m</c>,
    /// <c>30s</c>, для некруглого значения — секунды с долями.
    /// </summary>
    public static string FormatDuration(TimeSpan value)
    {
        if (value.Ticks % TimeSpan.TicksPerHour == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value.TotalHours:0}h");
        }

        if (value.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value.TotalMinutes:0}m");
        }

        if (value.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value.TotalSeconds:0}s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value.TotalSeconds:0.###}s");
    }

    private static ResolveMode ModeOf(List<string> modes) => modes.Contains("refresh") ? ResolveMode.Refresh : ResolveMode.Offline;

    private static bool IsKnown(string name) =>
        SharedOptions.Contains(name, StringComparer.Ordinal)
        || NetworkOptions.Contains(name, StringComparer.Ordinal)
        || SearchOptionNames.Contains(name, StringComparer.Ordinal)
        || OutputOptionNames.Contains(name, StringComparer.Ordinal);

    private static bool IsNetworkOption(string name) => NetworkOptions.Contains(name, StringComparer.Ordinal);

    private static bool IsMultiValued(string name) => name is "source" or "auth";

    // Общие опции действуют везде, настройки поиска — в resolve и cache verify, опции вывода — только в resolve,
    // сетевые — в collect и resolve --refresh.
    private static bool Applies(string name, CliCommand command, ResolveMode mode) =>
        SharedOptions.Contains(name, StringComparer.Ordinal)
        || ((command == CliCommand.Resolve || command == CliCommand.Cache) && SearchOptionNames.Contains(name, StringComparer.Ordinal))
        || (command == CliCommand.Resolve && OutputOptionNames.Contains(name, StringComparer.Ordinal))
        || ((command == CliCommand.Collect || mode == ResolveMode.Refresh) && IsNetworkOption(name));

    // Где действует опция не своего режима — для сообщения об ошибке.
    private static string HintOf(string name) =>
        IsNetworkOption(name) ? CollectHint
        : SearchOptionNames.Contains(name, StringComparer.Ordinal) ? SearchHint
        : ResolveHint;

    private static string NotApplicable(string name, string where) => $"Опция --{name} действует только в {where}.";

    private static IReadOnlyList<SourceConfig> MarkAuthenticated(List<SourceConfig> sources, List<string> authenticated) =>
        [.. sources.Select(source => authenticated.Any(name => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase)) ? source with { Authenticated = true } : source)];
}
