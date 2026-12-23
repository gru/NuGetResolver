using System.Diagnostics;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;
using Xunit.Abstractions;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Opt-in live-тест (задача 4, «Живой прогон»): настоящие запросы к nuget.org. В обычном прогоне пропускается;
/// включается переменной окружения <c>NUGET_RESOLVER_LIVE=1</c>. Отказ сети — не провал запуска; падение по вине
/// кода — повод для исправления.
/// </summary>
public sealed class LiveFactAttribute : FactAttribute
{
    /// <summary>Переменная окружения, включающая живой прогон; значение ровно <c>1</c>.</summary>
    public const string SwitchVariable = "NUGET_RESOLVER_LIVE";

    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(SwitchVariable) != "1")
        {
            Skip = $"Живой прогон отключён: задайте {SwitchVariable}=1.";
        }
    }
}

/// <summary>
/// Живой прогон (ТЗ §13: «допускаются отдельные opt-in live tests для feeds»): настоящий <see cref="HttpClientTransport"/>,
/// один источник nuget.org, кеш во временном каталоге, требования — roots Serilog [4.0.0,) и Serilog.Sinks.Console
/// [6.0.0,), constraint Serilog [4.0.0,), net8.0, minimal. Печатает состояние источника, запросы по видам, счётчики
/// доступности, статус поиска, каталог и идентификатор snapshot; затем повторно открывает snapshot и проверяет, что
/// второй поиск даёт равный результат.
/// </summary>
public sealed class LiveFeedSmokeTests
{
    private readonly ITestOutputHelper _output;

    public LiveFeedSmokeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [LiveFact]
    public async Task Live_NuGetOrg_Serilog_collects_into_a_temporary_cache_and_the_search_is_reproducible()
    {
        using var transport = new HttpClientTransport();
        using var directory = new CacheTestDirectory();
        var requirements = TestRequirements.Roots(("Serilog", "[4.0.0,)"), ("Serilog.Sinks.Console", "[6.0.0,)"))
            .WithConstraint("Serilog", "[4.0.0,)")
            .Build(targetFramework: "net8.0");
        var options = new CollectorOptions(directory.CacheRoot, [SourceConfig.NuGetOrg], transport);

        var watch = Stopwatch.StartNew();
        var report = await NuGetResolver.Collector.Collector.Collect(requirements, options, CancellationToken.None);
        watch.Stop();

        _output.WriteLine($"== Живой прогон: {watch.Elapsed:hh\\:mm\\:ss} ==");
        _output.WriteLine($"Источники: {string.Join("; ", report.Sources.Select(static source => $"{source.Source.Name}: {source.State}"))}");
        _output.WriteLine($"Остановка: {report.StopReason}; раундов: {report.Rounds}; неудач сбора: {report.Failures.Count}; повреждённых файлов: {report.CorruptedFiles.Count}");
        _output.WriteLine($"Запросы: {report.Requests}");
        _output.WriteLine($"Доступность: {report.Availability}");
        _output.WriteLine($"SnapshotId: {report.SnapshotId}");
        _output.WriteLine($"Поиск: {report.Result.Status}/{report.Result.StopReason}; состояний {report.Result.Statistics.StatesEvaluated}; неполнота {report.Result.Incompleteness.Count}; конфликты {report.Result.Conflicts.Count}");
        foreach (var entry in report.Result.Catalog)
        {
            _output.WriteLine($"  {entry.Kind} {entry.Id} {entry.Version}" + (entry is CatalogEntry.Root root ? $" (ранг {root.Rank})" : string.Empty));
        }

        foreach (var failure in report.Failures.Take(20))
        {
            _output.WriteLine($"  неудача: {failure}");
        }

        foreach (var item in report.Result.Incompleteness.Take(20))
        {
            _output.WriteLine($"  неполнота: {item}");
        }

        // Повторное открытие snapshot: тот же поиск по тому же кешу — равный результат (ТЗ §9.3: повторяемость).
        // Идентификатор snapshot при заданном сроке актуальности зависит и от момента открытия, поэтому печатается
        // отдельно: по файлам кеша повторно открытый snapshot совпадает с итоговым.
        var snapshot = CacheStore.OpenSnapshot(directory.CacheRoot, options.CreateSnapshotPolicy());
        var again = new SearchResolver(snapshot, requirements.TargetFramework, requirements.Prerelease, options.SearchOptions).Search(requirements);
        _output.WriteLine($"Повторное открытие: SnapshotId {snapshot.SnapshotId}; поиск: {again.Status}/{again.StopReason}");

        Assert.Equal(report.Result, again);
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.All(report.Result.Graph?.Packages ?? [], package => Assert.True(snapshot.GetAvailability(package.Identity).IsConfirmed, package.Id.Value));
    }
}
