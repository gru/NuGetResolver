using System.Globalization;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Output;
using NuGetResolver.Solver;
using NuGetResolver.Storage;

namespace NuGetResolver.Commands;

/// <summary>Итоговый поиск по кешу: результат, snapshot, на котором он получен, и требования.</summary>
internal sealed record OfflineResolution(SearchResult Result, FileMetadataSnapshot Snapshot, Requirements Requirements);

/// <summary>
/// Команда <c>resolve</c> (задача 7; ТЗ §5, §9.3–9.4, §12). В режиме <c>--offline</c> читает только локальный кеш и не
/// касается сети; в режиме <c>--refresh</c> сначала выполняет сбор, затем то же самое с теми же опциями. Файл
/// результата пишется атомарно и только при найденном решении; отчёт — и при отсутствии решения.
/// </summary>
internal static class ResolveCommand
{
    /// <summary>
    /// Выполняет <c>resolve</c> и возвращает код выхода по статусу поиска.
    /// </summary>
    internal static async Task<int> RunAsync(CommandLineInvocation command, CliContext context, CancellationToken cancellationToken)
    {
        var options = command.Options;
        // Файл требований здесь обязателен: null бывает только у cache verify без файла.
        var requirements = RequirementsLoader.Load(command.RequirementsPath!, options.Strategy, context.Log);
        if (requirements is null)
        {
            return ExitCodes.InvalidInput;
        }

        var refresh = command.Mode == ResolveMode.Refresh;
        if (refresh)
        {
            // Фаза сбора ограничена --overall-timeout и --max-states; --time-limit относится к итоговому поиску ниже.
            var report = await CollectCommand.CollectAsync(options, requirements, context, new SearchOptions(options.MaxStates), cancellationToken);
            CollectCommand.Print(report, context.Log);
        }
        else if (command.ModeImplicit)
        {
            context.Log.Warning("Режим не указан: используется --offline, feeds не запрашиваются. Чтобы обновить данные, укажите --refresh или выполните collect.");
        }

        var resolution = ResolveOffline(options, requirements, context, cancellationToken);
        return Report(resolution, options, context, refresh);
    }

    /// <summary>
    /// Открывает snapshot кеша по политике опций — контекст доступа, срок актуальности и время окружения, — не создавая
    /// транспорта: ни одного обращения к feeds. Этим же пользуется <c>cache verify</c> (задача 9).
    /// </summary>
    /// <exception cref="NuGetResolver.Storage.CacheException">Кеш не собран или повреждён.</exception>
    internal static FileMetadataSnapshot OpenSnapshot(CliOptions options, CliContext context) =>
        CacheStore.OpenSnapshot(
            options.CachePath,
            new SnapshotPolicy(options.AccessContext, options.AvailabilityTtl, context.Environment.Now(), SourcePriorityPolicy.ExplicitPriority));

    /// <summary>
    /// Итоговый поиск по кешу — тот же в обоих режимах: snapshot открывается по политике опций (контекст доступа, срок
    /// актуальности) и ни одного запроса к feeds не делает. Отмена проверяется внутри поиска.
    /// </summary>
    /// <exception cref="NuGetResolver.Storage.CacheException">Кеш не собран или повреждён.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> отменён.</exception>
    internal static OfflineResolution ResolveOffline(
        CliOptions options,
        Requirements requirements,
        CliContext context,
        CancellationToken cancellationToken)
    {
        var snapshot = OpenSnapshot(options, context);
        foreach (var file in snapshot.CorruptedFiles)
        {
            context.Log.Warning($"Повреждённый файл кеша {file}: следующий collect перечитает его.");
        }

        return Search(options, requirements, context, snapshot, cancellationToken);
    }

    /// <summary>
    /// Поиск по уже открытому snapshot: пределы — из опций (<c>--max-states</c>, <c>--time-limit</c>), часы предела
    /// времени — окружения, вне Solver'а. Отмена проверяется внутри поиска.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> отменён.</exception>
    internal static OfflineResolution Search(
        CliOptions options,
        Requirements requirements,
        CliContext context,
        FileMetadataSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var searchOptions = new SearchOptions(options.MaxStates, options.TimeLimit, context.Environment.CreateElapsedClock());
        var result = new SearchResolver(snapshot, requirements.TargetFramework, requirements.Prerelease, searchOptions)
            .Search(requirements, cancellationToken);
        return new OfflineResolution(result, snapshot, requirements);
    }

    /// <summary>
    /// Печатает результат, записывает файлы и возвращает код выхода по статусу поиска.
    /// </summary>
    internal static int Report(OfflineResolution resolution, CliOptions options, CliContext context, bool networked)
    {
        var result = resolution.Result;
        var log = context.Log;

        // Диагностика — в stderr. Конфликт печатается текстом нарушения (ограничения с источниками по §12), поэтому
        // его диагностика исключается из общего списка, чтобы одно и то же не печатать дважды.
        var conflictDiagnostics = result.Conflicts.Select(static violation => violation.Diagnostic).Where(static diagnostic => diagnostic is not null).ToHashSet();
        foreach (var diagnostic in result.Diagnostics.Where(diagnostic => !conflictDiagnostics.Contains(diagnostic)))
        {
            log.Note($"[{diagnostic.Severity}] {diagnostic.Code}: {diagnostic.Message}");
        }

        if (result.Conflicts.Count > 0)
        {
            log.Note("Конфликты:");
            foreach (var violation in result.Conflicts)
            {
                Indent(violation.Message);
            }
        }

        Explain(result, options, log);

        // Результат — в stdout.
        var stop = result.StopReason == SearchStopReason.Exhausted ? string.Empty : $" ({result.StopReason})";
        log.Out($"Статус: {result.Status}{stop}; стратегия {Strategy(result.Strategy)}; состояний оценено {result.Statistics.StatesEvaluated.ToString(CultureInfo.InvariantCulture)}.");
        foreach (var entry in result.Catalog)
        {
            log.Out("  " + Describe(entry));
        }

        string? report = null;
        if (options.ReportPath is not null)
        {
            var settings = Settings(options, result.Strategy, networked);
            report = ReportWriter.Render(new ReportInput(result, resolution.Snapshot, settings, resolution.Requirements.TargetFramework));
        }

        try
        {
            if (result.HasSolution)
            {
                PropsWriter.WriteAtomically(options.OutputPath, PropsWriter.Render(result.Catalog));
            }

            if (options.ReportPath is { } reportPath)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                PropsWriter.WriteAtomically(reportPath, report!);
            }
        }
        catch (ArgumentException exception)
        {
            log.Error($"Недопустимый путь файла результата: {exception.Message}");
            return ExitCodes.InvalidInput;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Запись атомарна: существующий файл результата остался каким был.
            log.Error($"Не удалось записать результат: {exception.Message}");
            return ExitCodes.UnexpectedError;
        }

        if (result.HasSolution)
        {
            log.Out($"Directory.Packages.props: {options.OutputPath}");
            log.Out("Результат не проверен стандартным NuGet.");
        }

        if (options.ReportPath is { } writtenReport)
        {
            log.Out($"Отчёт: {writtenReport}");
        }

        return ExitCodes.Of(result.Status);

        void Indent(string text)
        {
            foreach (var line in text.Split('\n'))
            {
                log.Note("  " + line);
            }
        }
    }

    // Почему статус именно такой и что делать: причина неоптимальности для Feasible, недостающее для неполноты, лимит.
    private static void Explain(SearchResult result, CliOptions options, CliOutput log)
    {
        switch (result.Status)
        {
            case SearchStatus.Feasible:
                foreach (var reason in LimitReasons(result, options))
                {
                    log.Warning($"Оптимальность не доказана: {reason}.");
                }

                if (result.Incompleteness.Count > 0)
                {
                    log.Warning(
                        $"Оптимальность не доказана: неполнота данных, {result.Incompleteness.Count.ToString(CultureInfo.InvariantCulture)} позиций перечислены выше. " +
                        "Выполните collect, чтобы дозагрузить недостающее.");
                }

                log.Warning("Лучшее найденное решение записано.");
                break;

            case SearchStatus.IncompleteMetadata:
                log.Error(
                    $"Данных кеша недостаточно для доказательного ответа: {result.Incompleteness.Count.ToString(CultureInfo.InvariantCulture)} позиций недостающего перечислены выше. " +
                    "Выполните collect (или resolve --refresh), чтобы дозагрузить их.");
                break;

            case SearchStatus.SearchLimitReached:
                foreach (var reason in LimitReasons(result, options))
                {
                    log.Error($"Поиск остановлен по лимиту, решение не найдено: {reason}. Повысьте --max-states или --time-limit.");
                }

                break;
        }
    }

    private static IReadOnlyList<string> LimitReasons(SearchResult result, CliOptions options) => result.StopReason switch
    {
        SearchStopReason.StateLimit =>
        [
            $"достигнут предел состояний поиска (--max-states {options.MaxStates.ToString(CultureInfo.InvariantCulture)})",
        ],
        SearchStopReason.TimeLimit =>
        [
            $"достигнут предел времени поиска (--time-limit {CommandLineParser.FormatDuration(options.TimeLimit)})",
        ],
        SearchStopReason.NaturalResolutionLimit =>
        [
            "естественное разрешение отдельных состояний остановилось по своему пределу",
        ],
        _ => [],
    };

    internal static string Strategy(OptimizationStrategy strategy) => strategy == OptimizationStrategy.Latest ? "latest" : "minimal";

    private static string Describe(CatalogEntry entry) => entry switch
    {
        CatalogEntry.Root root => $"{root.Id.Value} {root.Version}",
        CatalogEntry.Pin pin => $"{pin.Id.Value} {pin.Version} — pin ({Reason(pin.Justification)})",
        _ => entry.Id.Value,
    };

    private static string Reason(PinJustification justification) => justification.Kind switch
    {
        PinReasonKind.UserConstraint => "естественная версия нарушает ограничение из requirements.json",
        PinReasonKind.CycleRejected => "разрывает цикл, который стандартный restore отклоняет (NU1108)",
        PinReasonKind.DependencyConflict => "устраняет конфликт диапазонов зависимостей",
        _ => "без pin-а естественного графа нет",
    };

    // Эффективные значения, которые CLI перекрывает (ТЗ §12): в отчёте они печатаются как есть. Никаких учётных данных,
    // идентификатора контекста доступа и адресов источников — только имена источников попадают в отчёт самим ReportWriter.
    private static IReadOnlyList<KeyValuePair<string, string>> Settings(CliOptions options, OptimizationStrategy strategy, bool networked)
    {
        List<KeyValuePair<string, string>> settings =
        [
            new("mode", networked ? "refresh" : "offline"),
            new("strategy", Strategy(strategy)),
            new("maxStates", options.MaxStates.ToString(CultureInfo.InvariantCulture)),
            new("timeLimit", CommandLineParser.FormatDuration(options.TimeLimit)),
            new("availabilityTtl", CommandLineParser.FormatDuration(options.AvailabilityTtl)),
        ];

        if (networked)
        {
            settings.Add(new("httpMaxAttempts", options.MaxAttempts.ToString(CultureInfo.InvariantCulture)));
            settings.Add(new("httpRequestTimeout", CommandLineParser.FormatDuration(options.RequestTimeout)));
            settings.Add(new("retryInitialDelay", CommandLineParser.FormatDuration(RetryPolicy.DefaultInitialDelay)));
            settings.Add(new("retryMaxDelay", CommandLineParser.FormatDuration(RetryPolicy.DefaultMaxDelay)));
            settings.Add(new("retryMaxRetryAfter", CommandLineParser.FormatDuration(RetryPolicy.DefaultMaxRetryAfter)));
            settings.Add(new("parallelism", options.Parallelism.ToString(CultureInfo.InvariantCulture)));
            settings.Add(new("overallTimeout", CommandLineParser.FormatDuration(options.OverallTimeout)));
        }

        return settings;
    }
}
