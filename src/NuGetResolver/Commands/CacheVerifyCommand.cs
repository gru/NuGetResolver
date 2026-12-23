using System.Globalization;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;

namespace NuGetResolver.Commands;

/// <summary>
/// Команда <c>cache verify</c> (задача 9; ТЗ §9.2–9.4, §12): осмотр кеша без сети — цел ли он, что в нём собрано,
/// чего не хватает для файла требований. Транспорт не создаётся никогда. С файлом требований выполняется тот же
/// поиск, что в <c>resolve --offline</c>, но ничего не пишется: ни props, ни отчёт.
/// </summary>
/// <remarks>
/// <para>Код выхода описывает кеш, а не решение. 5 — неверный файл требований; 6 — кеш не открылся (не собран,
/// повреждён, другая схема — это делает <see cref="Runner"/>) или в нём есть повреждённые файлы; 3 — с файлом
/// требований данных неполно: статус <see cref="SearchStatus.IncompleteMetadata"/> или непустой список недостающего;
/// иначе 0. Старший код выигрывает: повреждённый кеш важнее неполноты. Решение при этом может быть любым —
/// <see cref="SearchStatus.Unsatisfiable"/> при полных данных даёт 0.</para>
/// <para>Всё печатается в stdout; в stderr уходят только предупреждения и итоговая ошибка. Имена источников
/// печатаются без адресов.</para>
/// </remarks>
internal static class CacheVerifyCommand
{
    internal static int Run(CommandLineInvocation command, CliContext context, CancellationToken cancellationToken)
    {
        var options = command.Options;
        var log = context.Log;

        Requirements? requirements = null;
        if (command.RequirementsPath is { } path)
        {
            requirements = RequirementsLoader.Load(path, options.Strategy, log);
            if (requirements is null)
            {
                return ExitCodes.InvalidInput;
            }
        }

        // Кеш, который не открылся, уходит исключением наружу: Runner печатает причину и возвращает 6.
        var snapshot = ResolveCommand.OpenSnapshot(options, context);
        OfflineResolution? resolution = requirements is null
            ? null
            : ResolveCommand.Search(options, requirements, context, snapshot, cancellationToken);

        Print(snapshot, resolution, options.CachePath, log);

        if (snapshot.CorruptedFiles.Count > 0)
        {
            log.Error("Кеш повреждён: следующий collect перечитает повреждённые записи.");
            return ExitCodes.CollectionFailed;
        }

        if (resolution is { } incomplete && IsIncomplete(incomplete.Result))
        {
            log.Error("Данных кеша недостаточно для доказательного ответа. Выполните collect (или resolve --refresh), чтобы дозагрузить недостающее.");
            return ExitCodes.IncompleteMetadata;
        }

        return ExitCodes.Success;
    }

    // Что хранит кеш — по перечислению snapshot'а; доступность каждой версии вычислена при открытии по политике опций.
    private static void Print(FileMetadataSnapshot snapshot, OfflineResolution? resolution, string cachePath, CliOutput log)
    {
        var versions = snapshot.Packages.SelectMany(static package => package.Versions).ToArray();
        var available = versions.Count(static version => version.Availability.Status == AvailabilityStatus.Available);
        var unavailable = versions.Count(static version => version.Availability.Status == AvailabilityStatus.Unavailable);
        var expired = versions.Count(static version => version.Availability.Reason == AvailabilityReason.Expired);
        var otherContext = versions.Count(static version => version.Availability.Reason == AvailabilityReason.AccessContextMismatch);
        var notChecked = versions.Count(static version => version.Availability.Reason == AvailabilityReason.NotChecked);

        // Открытый snapshot по построению текущей схемы: кеш другой схемы не открывается.
        log.Out($"Кеш: {cachePath}");
        log.Out(
            $"Схема: {CacheManifest.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)}; " +
            $"источников: {Number(snapshot.Sources.Count)}; пакетов: {Number(snapshot.Packages.Count)}; версий: {Number(versions.Length)}.");
        foreach (var source in snapshot.Sources)
        {
            var state = snapshot.GetSourceState(source);
            log.Out(state is SourceState.Available
                ? $"Источник {source.Name}: доступен."
                : $"Источник {source.Name}: недоступен ({Reason(state)}).");
        }

        log.Out(
            $"Доступность версий: Available {Number(available)}, Unavailable {Number(unavailable)}, Unknown {Number(versions.Length - available - unavailable)} " +
            $"— из них истёкших {Number(expired)}, другого контекста доступа {Number(otherContext)}, не проверялась {Number(notChecked)}.");

        log.Out($"Повреждённых файлов: {Number(snapshot.CorruptedFiles.Count)}.");
        foreach (var file in snapshot.CorruptedFiles)
        {
            log.Out($"  {file}");
        }

        log.Out($"SnapshotId: {snapshot.SnapshotId}");

        foreach (var (source, state) in snapshot.Sources.Select(source => (source, state: snapshot.GetSourceState(source)))
                     .Where(static entry => entry.state is not SourceState.Available))
        {
            log.Warning($"Источник {source.Name} недоступен ({Describe(state)}): его данные неполны.");
        }

        if (resolution is not { } found)
        {
            log.Out(snapshot.CorruptedFiles.Count == 0 ? "Кеш цел: схема и записи в порядке." : "Кеш повреждён.");
            return;
        }

        // С файлом требований — статус поиска и список недостающего: вид, адрес и участвующие диапазоны с источниками.
        var result = found.Result;
        var stop = result.StopReason == SearchStopReason.Exhausted ? string.Empty : $" ({result.StopReason})";
        log.Out(
            $"Статус: {result.Status}{stop}; стратегия {ResolveCommand.Strategy(result.Strategy)}; " +
            $"состояний оценено {Number(result.Statistics.StatesEvaluated)}.");
        log.Out($"Недостающее: {Number(result.Incompleteness.Count)}.");
        foreach (var item in result.Incompleteness)
        {
            log.Out($"  {item.Kind}:");
            Indent(item.Diagnostic.Message, "    ");
            foreach (var constraint in item.Diagnostic.Constraints)
            {
                log.Out($"      {constraint.TargetId} {constraint.Range} — {DescribeSource(constraint.Source)}");
            }
        }

        if (snapshot.CorruptedFiles.Count > 0)
        {
            log.Out("Кеш повреждён.");
        }
        else if (IsIncomplete(result))
        {
            log.Out("Данных кеша для требований недостаточно.");
        }
        else
        {
            // Код 0 описывает кеш, а не решение: если решения нет, об этом сказано строкой статуса выше.
            log.Out(result.Status.HasSolution() ? "Кеш цел: схема и записи в порядке." : "Кеш цел: схема и записи в порядке; решения для требований нет — почему, печатает resolve.");
        }

        void Indent(string text, string indent)
        {
            foreach (var line in text.Split('\n'))
            {
                log.Out(indent + line);
            }
        }
    }

    // Неполнота по букве задачи: статус IncompleteMetadata или непустой список недостающего (бывает и у Feasible).
    private static bool IsIncomplete(SearchResult result) =>
        result.Status == SearchStatus.IncompleteMetadata || result.Incompleteness.Count > 0;

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Reason(SourceState state) =>
        state is SourceState.Unavailable unavailable ? unavailable.Reason.ToString() : "неизвестное состояние";

    // Причина недоступного источника и безопасная деталь — без userinfo, query и fragment.
    private static string Describe(SourceState state) =>
        state is SourceState.Unavailable unavailable
            ? unavailable.Detail is null ? unavailable.Reason.ToString() : $"{unavailable.Reason}: {unavailable.Detail}"
            : "неизвестное состояние";

    // Строка §12: источник диапазона — секция requirements.json либо зависимость конкретной версии родителя в feed.
    private static string DescribeSource(ConstraintSource source) => source switch
    {
        ConstraintSource.FromRequirements requirements => $"requirements.json ({Section(requirements.Section)})",
        ConstraintSource.FromDependency dependency => $"зависимость {dependency.Parent.Id} {dependency.Parent.Version} ({dependency.Parent.Source.Name})",
        _ => "неизвестный источник",
    };

    // Имя секции файла требований — как в JSON.
    private static string Section(RequirementsSection section) => section == RequirementsSection.Packages ? "packages" : "constraints";
}
