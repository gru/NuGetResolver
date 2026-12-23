using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Эквивалентность сбора и поиска (ТЗ §9.1: цикл «собрать недостающее и пересчитать» идёт, пока есть коллектируемая
/// неполнота): на полном feed — имитация отдаёт ровно то, что лежит в фикстуре, — сквозной Collector обязан закончить
/// тем же статусом и тем же каталогом, что и поиск по тем же метаданным, на каких бы требованиях ни запускали.
/// Случайные наборы требований (roots с разными диапазонами, условные ограничения, обе стратегии) генерируются с
/// фиксированным зерном — набор детерминирован. Проверка такого рода (Collector против поиска на случайных наборах
/// требований) нашла на ревью семейство дефектов плана проб: естественная версия, нарушавшая пользовательское
/// ограничение, не пробовалась, и сценарии с pins навсегда оставались Feasible.
/// </summary>
public sealed class CollectorEquivalenceTests
{
    /// <summary>Наборов требований на фикстуру — около 370 наборов на все фикстуры, полтора-две секунды на прогон.</summary>
    private const int SetsPerFixture = 16;

    /// <summary>
    /// Фикстуры сценариев §13. Не входят <c>state-*</c> (состояния метаданных, а не сценарии) и
    /// <c>t19-unverified-pin-candidates</c>: её версии без метаданных имитация feed'а описать не может — catalog entry без
    /// <c>dependencyGroups</c> читается как «нет зависимостей» (семантика NuGet), а не как неизвестные метаданные.
    /// </summary>
    public static readonly string[] Fixtures =
    [
        "t01-root-no-dependencies.json",
        "t03-root-in-both-sections.json",
        "t04-constraint-only-absent.json",
        "t05-constraint-satisfied-naturally.json",
        "t06-pin-c-minimum.json",
        "t07-required-minimum-missing.json",
        "t08-conflicting-upper-bound.json",
        "t09-diamond-intersecting.json",
        "t10-diamond-incompatible.json",
        "t11-pin-b-changes-graph.json",
        "t12-pin-b-removes-pin-c.json",
        "t13-root-also-transitive.json",
        "t14-benign-cycle.json",
        "t14-cycle-with-fixed-point.json",
        "t14-divergent-cycle.json",
        "t14-pin-pair-mutual-cycle.json",
        "t14-resolved-vs-unresolved.json",
        "t14-two-fixed-points.json",
        "t15-groups-per-tfm.json",
        "t16-prerelease-policy.json",
        "t17-minimal-vs-latest.json",
        "t19-unknown-availability.json",
        "t26-search-oracle.json",
    ];

    public static IEnumerable<object?[]> FixtureNames() => Fixtures.Select(static fixture => new object?[] { fixture });

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public async Task On_a_complete_feed_the_collector_ends_where_the_search_over_the_same_metadata_ends(string fixture)
    {
        var repository = RepositoryFixtures.Load(fixture);
        var random = new Random(fixture.Length * 7919 + fixture[0] * 31 + fixture[^5]);
        var mismatches = new List<string>();
        var compared = 0;
        for (var attempt = 0; attempt < SetsPerFixture * 2 && compared < SetsPerFixture; attempt++)
        {
            var requirements = RandomRequirements(repository, random);
            var expected = new SearchResolver(repository.Snapshot, requirements.TargetFramework, requirements.Prerelease, null).Search(requirements);

            // Набор пропускается, когда в фикстуре «не собраны» данные, которые имитация feed'а на самом деле отдаёт (в
            // фикстуре это моделируется отсутствием блока источника, записи или самой проверки): Collector знает больше
            // in-memory snapshot'а, и расхождение законно. Сравниваются наборы, где неполнота фикстуры — только та, что
            // имитация воспроизводит: состояния feed'а (временный сбой, некорректный ответ, 401) и совместимость.
            if (expected.Incompleteness.Any(item => item.Kind is not (IncompletenessKind.AvailabilityUnknown or IncompletenessKind.CompatibilityUnverified))
                || expected.Incompleteness.Any(item => item.Kind == IncompletenessKind.AvailabilityUnknown
                    && item.Diagnostic.Availability?.Reason is not (AvailabilityReason.TemporaryFailure or AvailabilityReason.ProtocolError or AvailabilityReason.AuthenticationFailed)))
            {
                continue;
            }

            compared++;
            using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
            var feed = new FakeV3Feed(repository);
            var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));
            if (expected.Status != report.Result.Status || !Shape(expected.Catalog).SequenceEqual(Shape(report.Result.Catalog)))
            {
                mismatches.Add(
                    $"набор #{attempt} ({Describe(requirements)}): поиск {expected.Status} [{string.Join("; ", Shape(expected.Catalog))}], " +
                    $"сбор {report.Result.Status}/{report.StopReason} [{string.Join("; ", Shape(report.Result.Catalog))}]; " +
                    $"неполнота сбора: {string.Join(" | ", report.Result.Incompleteness.Select(static item => item.Diagnostic.Message))}");
            }
        }

        Assert.True(mismatches.Count == 0, $"{fixture}: {mismatches.Count} расхождений из {compared} наборов\n{string.Join("\n", mismatches.Take(8))}");
    }

    // ---- Помощники ----

    private static IEnumerable<(string Kind, string Id, PackageVersion Version)> Shape(IReadOnlyList<CatalogEntry> catalog) =>
        [.. catalog.Select(entry => (entry.Kind.ToString(), entry.Id.NormalizedValue, entry.Version))];

    // Случайный набор требований: 1–2 root (разные пакеты) и 0–2 условных ограничения с диапазонами по перечисленным
    // стабильным версиям, обе стратегии через раз.
    private static Requirements RandomRequirements(FixtureRepository repository, Random random)
    {
        var packages = repository.Packages
            .Select(static package => (package.Id, Stable: StableVersionsOf(package)))
            .Where(static package => package.Stable.Count > 0)
            .ToArray();
        var first = packages[random.Next(packages.Length)];
        var roots = new List<(string Id, string Range)> { (first.Id.Value, Range(first.Stable, random)) };
        var others = packages.Where(package => !package.Id.Equals(first.Id)).ToArray();
        if (others.Length > 0 && random.Next(2) == 0)
        {
            var second = others[random.Next(others.Length)];
            roots.Add((second.Id.Value, Range(second.Stable, random)));
        }

        var builder = TestRequirements.Roots([.. roots]);
        var constrained = others
            .Where(package => roots.All(root => !PackageId.Create(root.Id).Equals(package.Id)))
            .OrderBy(_ => random.Next())
            .Take(random.Next(3))
            .ToArray();
        if (constrained.Length > 0)
        {
            builder.Constraints([.. constrained.Select(package => (package.Id.Value, Range(package.Stable, random)))]);
        }

        return builder.Optimization(random.Next(2) == 0 ? OptimizationStrategy.Minimal : OptimizationStrategy.Latest).Build();
    }

    // Перечисленные в источниках стабильные версии пакета, по возрастанию.
    private static IReadOnlyList<PackageVersion> StableVersionsOf(FixturePackageEntry package) =>
        [.. package.Blocks.SelectMany(static block => block.Versions).Select(static version => version.Version)
            .Where(static version => !version.IsPrerelease)
            .Distinct()
            .OrderBy(static version => version)];

    private static string Range(IReadOnlyList<PackageVersion> stable, Random random)
    {
        var version = stable[random.Next(stable.Count)];
        return random.Next(5) switch
        {
            0 => "*",
            1 => $"[{version.ToNormalizedString()},)",
            2 => $"[{version.ToNormalizedString()}]",
            _ => stable.Count > 1 && random.Next(2) == 0
                ? $"[{stable[0].ToNormalizedString()},{stable[1 + random.Next(stable.Count - 1)].ToNormalizedString()})"
                : $"[{version.ToNormalizedString()},)",
        };
    }

    private static string Describe(Requirements requirements) =>
        string.Join(", ", requirements.Roots.Select(static root => $"{root.Id} {root.Range}"))
        + (requirements.Constraints.Count == 0 ? string.Empty : "; constraints " + string.Join(", ", requirements.Constraints.Select(static constraint => $"{constraint.Id} {constraint.Range}")))
        + $"; {requirements.Optimization}";
}
