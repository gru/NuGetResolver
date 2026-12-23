using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Сценарии с условными ограничениями и дополнительными pins (ТЗ §6.3–§6.4; §13 T06, T07, T08, T10, T11, T12, T14, T16)
/// сквозным Collector'ом: на полном feed сбор обязан закончиться тем же каталогом, что и поиск по тем же метаданным,
/// — с нужным pin-ом, — а невыполнимое ограничение — доказанным <see cref="SearchStatus.Unsatisfiable"/>. Прежде план
/// проб требовал от версии удовлетворять всем диапазонам записи сразу, включая пользовательское ограничение:
/// естественная версия, нарушающая ограничение, никогда не пробовалась, и сбор навсегда заканчивался
/// <see cref="SearchStatus.Feasible"/> с каталогом без pin-а при <see cref="CollectStopReason.Completed"/> и нуле
/// неудач. Сценарии — те же, что в <see cref="SearchPinScenariosTests"/>; ID сценария стоит первым в имени метода.
/// </summary>
public sealed class CollectorPinScenarioTests
{
    /// <summary>Сценарии <see cref="SearchPinScenariosTests"/> с данным ID: репозиторий, root, constraints, политика prerelease.</summary>
    public static IEnumerable<object?[]> PinScenariosOf(string scenario) =>
        [.. SearchPinScenariosTests.PinScenarios().Where(row => (string)row[0]! == scenario)];

    // T06: C естественно 2.0.0, требуется C ≥ 2.10.0 — дополнительный pin C = 2.10.0.
    [Theory]
    [MemberData(nameof(PinScenariosOf), "T06")]
    public Task T06_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    // T07: требуемая минимальная версия отсутствует — следующая минимальная допустимая.
    [Theory]
    [MemberData(nameof(PinScenariosOf), "T07")]
    public Task T07_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    // T08: конфликтующий верхний диапазон — найдена альтернативная версия родителя.
    [Theory]
    [MemberData(nameof(PinScenariosOf), "T08")]
    public Task T08_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    [Theory]
    [MemberData(nameof(PinScenariosOf), "T10")]
    public Task T10_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    [Theory]
    [MemberData(nameof(PinScenariosOf), "T11")]
    public Task T11_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    [Theory]
    [MemberData(nameof(PinScenariosOf), "T12")]
    public Task T12_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    [Theory]
    [MemberData(nameof(PinScenariosOf), "T14")]
    public Task T14_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    [Theory]
    [MemberData(nameof(PinScenariosOf), "T16")]
    public Task T16_A_pin_scenario_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    [Theory]
    [MemberData(nameof(PinScenariosOf), "—")]
    public Task A_pin_scenario_without_a_spec_id_through_the_collector_ends_with_the_catalogue_of_the_search(string scenario, string source, string root, string constraints, bool prerelease) =>
        AssertEndsWhereTheSearchEnds(scenario, source, root, constraints, prerelease);

    // T06: естественная C 2.0.0 нарушает ограничение C ≥ 2.10.0 — её доступность нужна Solver'у, чтобы выбрать между
    // естественным графом и pin-ом: проба этой версии запрашивается, хотя она не проходит все диапазоны записи сразу.
    [Fact]
    public async Task T06_The_natural_version_that_violates_the_user_constraint_is_probed_and_the_pin_is_found()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load(SearchFixtureScenarios.T06Fixture));
        var requirements = Requirements("A", "C=[2.10.0,)", prerelease: false);

        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));

        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("nuget.org", "C", "2.0.0")));
        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("nuget.org", "C", "2.10.0")));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(new CatalogEntry.Root(PackageId.Create("A"), PackageVersion.Parse("1.0.0"), 0), Assert.Single(report.Result.Catalog, static entry => entry is CatalogEntry.Root));
        var pin = Assert.IsType<CatalogEntry.Pin>(Assert.Single(report.Result.Catalog, static entry => entry is CatalogEntry.Pin));
        Assert.Equal((PackageId.Create("C"), PackageVersion.Parse("2.10.0"), PinReasonKind.UserConstraint), (pin.Id, pin.Version, pin.Justification.Kind));
        Assert.Equal(PackageVersion.Parse("2.10.0"), report.Result.Graph!.Find(PackageId.Create("C"))!.Version);
    }

    // Ограничение невыполнимо: пересечение диапазона родителя и пользовательского диапазона пусто — доказанное
    // отсутствие решения, а не вечная неполнота.
    [Theory]
    [InlineData("t06-pin-c-minimum.json", "A", "C=[1.0.0,1.5.0)")]
    [InlineData("t06-pin-c-minimum.json", "A", "C=[3.0.0,)")]
    public async Task T06_An_impossible_constraint_is_a_proven_Unsatisfiable_by_the_collector_not_IncompleteMetadata(string fixture, string root, string constraints)
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var repository = RepositoryFixtures.Load(fixture);
        var feed = new FakeV3Feed(repository);
        var requirements = Requirements(root, constraints, prerelease: false);

        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));

        var expected = new SearchResolver(repository.Snapshot, requirements.TargetFramework, requirements.Prerelease).Search(requirements);
        Assert.Equal(SearchStatus.Unsatisfiable, expected.Status);
        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Empty(report.Failures);
        Assert.Equal(SearchStatus.Unsatisfiable, report.Result.Status);
        Assert.Empty(report.Result.Incompleteness);
        Assert.NotEqual(SearchStatus.IncompleteMetadata, report.Result.Status);
    }

    // ---- Помощники ----

    private static async Task AssertEndsWhereTheSearchEnds(string scenario, string source, string root, string constraints, bool prerelease)
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var repository = RepositoryOf(source);
        var requirements = Requirements(root, constraints, prerelease);
        var feed = new FakeV3Feed(repository);
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);

        var report = await CollectorScenario.Collect(requirements, options);

        var expected = new SearchResolver(repository.Snapshot, requirements.TargetFramework, requirements.Prerelease).Search(requirements);
        Assert.True(expected.Status == SearchStatus.Optimal, $"{scenario}: ожидание — Optimal, получено {expected.Status}");
        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Empty(report.Failures);
        Assert.True(report.Result.Status == SearchStatus.Optimal, $"{scenario}: статус сбора {report.Result.Status}");

        // ID сравниваются без регистра (так их сравнивает NuGet): написание pin-а берётся из индекса пакета, а через
        // файловый кеш индекс пишется в написании того, кто первым запросил пакет (зависимость может писать ID иначе).
        Assert.True(Shape(expected.Catalog).SequenceEqual(Shape(report.Result.Catalog)), $"{scenario}: каталог сбора [{string.Join("; ", report.Result.Catalog)}] против поиска [{string.Join("; ", expected.Catalog)}]");
        Assert.Equal(expected.Score, report.Result.Score);
        Assert.Empty(report.Result.Incompleteness);
        Assert.Contains(report.Result.Catalog, static entry => entry is CatalogEntry.Pin);
    }

    private static IEnumerable<(string Kind, string Id, PackageVersion Version)> Shape(IReadOnlyList<CatalogEntry> catalog) =>
        [.. catalog.Select(entry => (entry.Kind.ToString(), entry.Id.NormalizedValue, entry.Version))];

    private static FixtureRepository RepositoryOf(string source) => source switch
    {
        "T10Alternative" => SearchFixtureScenarios.T10(withAlternative: true).BuildRepository(),
        "PinSpelling" => SearchFixtureScenarios.PinSpelling().BuildRepository(),
        "PrereleasePin" => SearchFixtureScenarios.PrereleasePin().BuildRepository(),
        _ => RepositoryFixtures.Load(source),
    };

    private static Requirements Requirements(string root, string constraints, bool prerelease) =>
        TestRequirements.Roots((root, "*"))
            .Constraints([.. constraints.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(ParseConstraint)])
            .Build(prerelease: prerelease ? PrereleasePolicy.Allowed : PrereleasePolicy.Disallowed);

    private static (string Id, string Range) ParseConstraint(string item)
    {
        var separator = item.IndexOf('=');
        return (item[..separator], item[(separator + 1)..]);
    }
}
