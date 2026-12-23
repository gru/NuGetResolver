using System.Globalization;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;

namespace NuGetResolver.Commands;

/// <summary>
/// Команда <c>collect</c> и общая фаза сбора данных (задача 7; ТЗ §9, §12). Транспорт создаётся здесь и только здесь,
/// поэтому путь <c>resolve --offline</c> не касается сети вообще. Журнал попыток (ТЗ §9.6) и прогресс идут в stderr
/// без секретов; неудача одного пакета или источника не останавливает остальные — их перечисляет итоговый отчёт.
/// </summary>
internal static class CollectCommand
{
    /// <summary>Прогресс печатается каждым N-м запросом: сбор настоящего графа идёт минутами и не должен выглядеть зависшим.</summary>
    private const int ProgressStep = 25;

    /// <summary>
    /// Выполняет <c>collect</c>: читает требования, собирает данные в кеш и печатает отчёт.
    /// </summary>
    /// <returns>
    /// 0 — все источники доступны и сбор дошёл до конца (недоступность отдельных версий не считается); 5 — неверный
    /// файл требований; 6 — источник недоступен либо сбор остановлен по пределу времени или раундов.
    /// </returns>
    internal static async Task<int> RunAsync(CommandLineInvocation command, CliContext context, CancellationToken cancellationToken)
    {
        // Файл требований здесь обязателен: null бывает только у cache verify без файла.
        var requirements = RequirementsLoader.Load(command.RequirementsPath!, command.Options.Strategy, context.Log);
        if (requirements is null)
        {
            return ExitCodes.InvalidInput;
        }

        var report = await CollectAsync(command.Options, requirements, context, searchOptions: null, cancellationToken);
        return Print(report, context.Log);
    }

    /// <summary>
    /// Фаза сбора: создаёт транспорт, настройки <see cref="Collector"/> и заполняет кеш. Её используют и <c>collect</c>,
    /// и <c>resolve --refresh</c>; промежуточные и итоговый поиски сбора ограничены только <paramref name="searchOptions"/>.
    /// </summary>
    internal static async Task<CollectReport> CollectAsync(
        CliOptions options,
        Requirements requirements,
        CliContext context,
        SearchOptions? searchOptions,
        CancellationToken cancellationToken)
    {
        context.Log.Note($"Сбор данных в кеш {options.CachePath}: источников {options.Sources.Count}, roots {requirements.Roots.Count}.");

        // Единственное место CLI, где создаётся транспорт; освобождается здесь же.
        var transport = context.Environment.CreateTransport(options.RequestTimeout);
        try
        {
            CollectorOptions collectorOptions;
            try
            {
                var retryPolicy = new RetryPolicy(options.MaxAttempts, now: context.Environment.Now, delay: context.Environment.Delay);
                collectorOptions = new CollectorOptions(
                    options.CachePath,
                    options.Sources,
                    new ProgressTransport(transport, context.Log),
                    options.Credentials,
                    options.AccessContext,
                    retryPolicy,
                    availabilityTtl: options.AvailabilityTtl,
                    maxParallelism: options.Parallelism,
                    overallTimeout: options.OverallTimeout,
                    now: context.Environment.Now,
                    searchOptions: searchOptions,
                    logSink: entry => context.Log.Note($"[обмен] {entry}"));
            }
            catch (ArgumentException exception)
            {
                // Парсер проверяет то же самое; сюда попадает только сочетание, которое он не увидел.
                throw new UsageException(exception.Message);
            }

            return await NuGetResolver.Collector.Collector.Collect(requirements, collectorOptions, cancellationToken);
        }
        finally
        {
            (transport as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Печатает отчёт о сборе и возвращает код выхода: 0, когда все источники доступны и сбор дошёл до конца, иначе 6.
    /// </summary>
    internal static int Print(CollectReport report, CliOutput log)
    {
        log.Out(report.ToString());

        foreach (var source in report.Sources)
        {
            log.Out(source.State is SourceState.Available
                ? $"Источник {source.Source}: доступен."
                : $"Источник {source.Source}: недоступен ({Reason(source.State)}).");
        }

        // Неудача service index — это и есть недоступный источник: её деталь печатается один раз, в stderr ниже.
        foreach (var failure in report.Failures.Where(static failure => failure.Stage != CollectStage.ServiceIndex))
        {
            log.Warning($"Не удалось собрать: {Describe(failure)}.");
        }

        foreach (var file in report.CorruptedFiles)
        {
            log.Warning($"Повреждённый файл кеша {file}: следующий collect перечитает его.");
        }

        if (report.StopReason != CollectStopReason.Completed)
        {
            log.Warning(report.StopReason == CollectStopReason.TimedOut
                ? "Сбор остановлен по пределу времени (--overall-timeout): данные неполны."
                : "Сбор остановлен по пределу раундов: данные неполны.");
        }

        foreach (var source in report.Sources.Where(static source => source.State is not SourceState.Available))
        {
            log.Error($"Источник {source.Source} недоступен ({Describe(source.State)}): его данные неполны, доказательный ответ по ним невозможен.");
        }

        var allAvailable = report.Sources.All(static source => source.State is SourceState.Available);
        return allAvailable && report.StopReason == CollectStopReason.Completed ? ExitCodes.Success : ExitCodes.CollectionFailed;
    }

    private static string Reason(SourceState state) =>
        state is SourceState.Unavailable unavailable ? unavailable.Reason.ToString() : "неизвестное состояние";

    // Причина недоступного источника и безопасная деталь сбоя — без userinfo, query и fragment.
    private static string Describe(SourceState state) =>
        state is SourceState.Unavailable unavailable
            ? unavailable.Detail is null ? unavailable.Reason.ToString() : $"{unavailable.Reason}: {unavailable.Detail}"
            : "неизвестное состояние";

    // Этап, источник, пакет и версия, причина, HTTP-статус, попытки и безопасная деталь — без адресов и заголовков.
    private static string Describe(CollectFailure failure)
    {
        var parts = new[] { failure.Source?.Name, failure.Package?.Value, failure.Version?.ToNormalizedString() }
            .Where(static part => part is not null);
        var text = $"{failure.Stage} {string.Join(" ", parts)}: {failure.Reason}";
        if (failure.HttpStatus is { } status)
        {
            text += $", HTTP {status.ToString(CultureInfo.InvariantCulture)}";
        }

        text += $", попыток {failure.Attempts.ToString(CultureInfo.InvariantCulture)}";
        return failure.Detail is null ? text : $"{text} — {failure.Detail}";
    }

    /// <summary>Транспорт, печатающий прогресс каждые <see cref="ProgressStep"/> запросов; сам ничего не меняет.</summary>
    private sealed class ProgressTransport(ITransport inner, CliOutput log) : ITransport
    {
        private int _requests;

        public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref _requests);
            if (number % ProgressStep == 0)
            {
                log.Note($"[прогресс] запросов: {number.ToString(CultureInfo.InvariantCulture)}");
            }

            return await inner.SendAsync(request, cancellationToken);
        }
    }
}
