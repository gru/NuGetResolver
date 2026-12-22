using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Билдеры, воспроизводящие каждую корректную фикстуру каталога: тесты утверждают, что фикстура и её билдер
/// дают одинаковый ответ контракта по всем методам (задача 2, п. 1: «тот же snapshot, что и эквивалентная фикстура»).
/// </summary>
internal static class EquivalentBuilders
{
    private static readonly DateTimeOffset NugetIndexTime = new(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
    private static readonly DateTimeOffset RetrievedAt = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
    private static readonly DateTimeOffset CheckedAt = new(2026, 4, 5, 6, 7, 8, TimeSpan.Zero);

    /// <summary>Все корректные фикстуры каталога с их билдерами — в порядке имён файлов.</summary>
    public static IReadOnlyList<(string FileName, Func<FixtureRepository> Build)> All() =>
        [
            ("absent-group-fallback.json", AbsentGroupFallback),
            ("catch-all-any-group.json", CatchAllAnyGroup),
            ("source-policy.json", SourcePolicy),
            ("state-assets.json", Assets),
            ("state-availability.json", Availability),
            ("state-default-assets.json", DefaultAssets),
            ("state-dependency-groups.json", DependencyGroups),
            ("state-indexes-and-sources.json", IndexesAndSources),
            ("state-sources-unordered.json", SourcesUnordered),
            ("state-version-metadata.json", VersionMetadata),
            ("t01-root-no-dependencies.json", T01),
            ("t03-root-in-both-sections.json", T03),
            ("t04-constraint-only-absent.json", T04),
            ("t05-constraint-satisfied-naturally.json", T05),
            ("t06-pin-c-minimum.json", T06),
            ("t07-required-minimum-missing.json", T07),
            ("t08-conflicting-upper-bound.json", T08),
            ("t09-diamond-intersecting.json", T09),
            ("t10-diamond-incompatible.json", T10),
            ("t11-pin-b-changes-graph.json", T11),
            ("t12-pin-b-removes-pin-c.json", T12),
            ("t13-root-also-transitive.json", T13),
            ("t14-benign-cycle.json", T14BenignCycle),
            ("t14-cycle-with-fixed-point.json", T14CycleWithFixedPoint),
            ("t14-divergent-cycle.json", T14DivergentCycle),
            ("t14-pin-pair-mutual-cycle.json", T14PinPair),
            ("t14-resolved-vs-unresolved.json", T14ResolvedVsUnresolved),
            ("t14-two-fixed-points.json", T14TwoFixedPoints),
            ("t15-groups-per-tfm.json", T15),
            ("t16-prerelease-policy.json", T16),
            ("t17-minimal-vs-latest.json", T17),
            ("t19-unknown-availability.json", T19),
            ("t19-unverified-pin-candidates.json", T19PinCandidates),
            ("t26-search-oracle.json", T26),
        ];

    // Сценарии естественного разрешения (ТЗ §13): те же билдеры, что в NaturalResolutionScenarios, — без вариаций.
    // Определения лежат там, чтобы вариации сценариев (доступность, полнота индекса) строились из одного источника.

    public static FixtureRepository T05() => NaturalResolutionScenarios.T05().BuildRepository();

    // Сценарии поиска, pins и оптимизация (задача 3; ТЗ §13: T01, T03, T04, T06, T07, T08, T10, T12, T14, T17, T19, T26;
    // ТЗ §6.3, §6.4, §7, §9.5): билдеры — в SearchFixtureScenarios, чтобы вариации сценариев (альтернативная версия
    // родителя, конфликт диапазонов) строились из одного источника. Здесь — формы без вариаций, равные файлам каталога.

    public static FixtureRepository T01() => SearchFixtureScenarios.T01().BuildRepository();

    public static FixtureRepository T03() => SearchFixtureScenarios.T03().BuildRepository();

    public static FixtureRepository T04() => SearchFixtureScenarios.T04().BuildRepository();

    public static FixtureRepository T06() => SearchFixtureScenarios.T06().BuildRepository();

    public static FixtureRepository T07() => SearchFixtureScenarios.T07().BuildRepository();

    public static FixtureRepository T08() => SearchFixtureScenarios.T08().BuildRepository();

    public static FixtureRepository T10() => SearchFixtureScenarios.T10().BuildRepository();

    public static FixtureRepository T12() => SearchFixtureScenarios.T12().BuildRepository();

    public static FixtureRepository T14PinPair() => SearchFixtureScenarios.T14PinPair().BuildRepository();

    public static FixtureRepository T17() => SearchFixtureScenarios.T17().BuildRepository();

    public static FixtureRepository T19() => SearchFixtureScenarios.T19().BuildRepository();

    public static FixtureRepository T19PinCandidates() => SearchFixtureScenarios.T19PinCandidates().BuildRepository();

    public static FixtureRepository T26() => SearchFixtureScenarios.T26().BuildRepository();

    // Группы по TFM, политика prerelease, fallback-групп, catch-all и источники (ТЗ §13 T15, T16; §4.3, §10.3):
    // билдеры — в ResolverFixtureScenarios, чтобы вариации (политика источников, порядок объявления) строились оттуда же.

    public static FixtureRepository T15() => ResolverFixtureScenarios.T15().BuildRepository();

    public static FixtureRepository T16() => ResolverFixtureScenarios.T16().BuildRepository();

    public static FixtureRepository AbsentGroupFallback() => ResolverFixtureScenarios.AbsentGroupFallback().BuildRepository();

    public static FixtureRepository CatchAllAnyGroup() => ResolverFixtureScenarios.CatchAllAnyGroup().BuildRepository();

    public static FixtureRepository SourcePolicy() => ResolverFixtureScenarios.SourcePolicy().BuildRepository();

    public static FixtureRepository T11() => NaturalResolutionScenarios.T11().BuildRepository();

    public static FixtureRepository T13() => NaturalResolutionScenarios.T13().BuildRepository();

    public static FixtureRepository T14BenignCycle() => NaturalResolutionScenarios.T14BenignCycle().BuildRepository();

    public static FixtureRepository T14CycleWithFixedPoint() => NaturalResolutionScenarios.T14CycleWithFixedPoint().BuildRepository();

    public static FixtureRepository T14DivergentCycle() => NaturalResolutionScenarios.T14DivergentCycle().BuildRepository();

    public static FixtureRepository T14ResolvedVsUnresolved() => NaturalResolutionScenarios.T14ResolvedVsUnresolved().BuildRepository();

    public static FixtureRepository T14TwoFixedPoints() => NaturalResolutionScenarios.T14TwoFixedPoints().BuildRepository();

    public static FixtureRepository T09() =>
        new SnapshotBuilder("net8.0", snapshotId: "t09-diamond")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("PackageB", "[1.0.0,)").DependsOn("PackageC", "[1.0.0,)")))
            .Package("PackageB", p => p.Version("1.0.0", v => v.DependsOn("PackageD", "[1.0.0,)")))
            .Package("PackageC", p => p.Version("1.0.0", v => v.DependsOn("PackageD", "[2.0.0,)")))
            .Package("PackageD", p => p.Versions("1.0.0", "2.0.0"))
            .BuildRepository();

    public static FixtureRepository IndexesAndSources() =>
        new SnapshotBuilder("net8.0", snapshotId: "state-indexes-and-sources")
            .Source(FixtureDefaults.NuGetOrg)
            .Source("internal", "https://feeds.example.com/internal/v3/index.json",
                state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Source("mirror", "https://feeds.example.com/mirror/v3/index.json")
            .Package("PackageA", p => p
                .IndexNotCollected("internal")
                .From("nuget.org", b => b
                    .UpdatedAt(NugetIndexTime)
                    .Version("1.0.0", v => v.Missing())
                    .Version("2.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)))
                .From("mirror", b => b.Version("2.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).Unavailable())))
            .Package("PackageB", p => p
                .AllowedSources("mirror")
                .IndexIncomplete("mirror", MetadataUnavailableReason.TemporaryFailure)
                .From("mirror", b => b.Version("1.0.0", v => v.Missing())))
            .Package("PackageC", p => p.From("nuget.org", b => b.Versions()))
            .Package("PackageD", p => p.From("internal", b => b.Version("3.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))))
            .BuildRepository();

    public static FixtureRepository VersionMetadata() =>
        new SnapshotBuilder("net8.0", snapshotId: "state-version-metadata")
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.Missing())
                .Version("2.0.0", v => v.Missing(MetadataUnavailableReason.Corrupted))
                .Version("3.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)
                    .ContentHash("sha512-QUJD")
                    .RetrievedAt(RetrievedAt)
                    .Listed(false))
                .Version("4.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)
                    .Listed(true)
                    .ContentHash("sha512-RkVG")))
            .Package("PackageB", p => p.Version("1.0.0", v => v.Missing(MetadataUnavailableReason.Expired)))
            .BuildRepository();

    public static FixtureRepository DependencyGroups() =>
        new SnapshotBuilder("net8.0", snapshotId: "state-dependency-groups")
            .Package("Grouped", p => p.Version("1.0.0", v => v
                .AssetsUnknown(MetadataUnavailableReason.NotCollected)
                .Group("net8.0").DependsOn("DepA", "[1.0.0,)").DependsOn("depb", "*")
                .Group(".NETCoreApp,Version=v6.0").DependsOn("DepA", "[1.0.0,)")
                .EmptyGroup("netstandard2.0")))
            .Package("CatchAll", p => p
                .Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).Group("any").DependsOn("DepA", "*"))
                .Version("2.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)
                    .Group("").DependsOn("DepA", "[1.0.0,)")
                    .EmptyGroup("net472")))
            .Package("NoGroups", p => p.Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)))
            .Package("UnknownGroups", p => p
                .Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).GroupsUnknown(MetadataUnavailableReason.NotCollected))
                .Version("2.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).GroupsUnknown(MetadataUnavailableReason.SourceAccessDenied)))
            .Package("OtherPlatforms", p => p.Version("1.0.0", v => v
                .AssetsUnknown(MetadataUnavailableReason.NotCollected)
                .Group("agnostic").DependsOn("DepA", "*")
                .Group("someunknownplatform").DependsOn("DepB", "[2.0.0,)")))
            .BuildRepository();

    public static FixtureRepository Assets() =>
        new SnapshotBuilder("net8.0", snapshotId: "state-assets")
            .Package("Assets", p => p
                .Version("1.0.0", v => v.Lib("net6.0", "net8.0").Ref("net8.0"))
                .Version("2.0.0", v => v.NoAssets())
                .Version("3.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))
                .Version("4.0.0", v => v.NoAssets().AssetFolder("build", "net8.0").AssetFolder("runtimes"))
                .Version("5.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)))
            .BuildRepository();

    public static FixtureRepository DefaultAssets() =>
        new SnapshotBuilder("net8.0", snapshotId: "state-default-assets")
            .Package("P", p => p
                .Version("1.0.0", v => v.Ref("net8.0"))
                .Version("2.0.0", v => v.NoAssets())
                .Version("3.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.Expired)))
            .BuildRepository();

    public static FixtureRepository Availability() =>
        new SnapshotBuilder("net8.0", snapshotId: "state-availability")
            .Package("P", p => p
                .Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))
                .Version("2.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).CheckedAt(CheckedAt).Available(httpStatus: 200, attempts: 3))
                .Version("3.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).Unavailable())
                .Version("4.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).CheckedAt(CheckedAt).WithAccessContext("user:alice").Unavailable(410))
                .Version("5.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).Unavailable(404))
                .Version("6.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("7.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).CheckedAt(CheckedAt).AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429))
                .Version("8.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).AvailabilityUnknown(AvailabilityReason.Expired))
                .Version("9.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).AvailabilityUnknown(AvailabilityReason.AccessContextMismatch))
                .Version("10.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).CheckedAt(CheckedAt).AvailabilityUnknown(AvailabilityReason.AuthenticationFailed, attempts: 2, httpStatus: 401))
                .Version("11.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).CheckedAt(CheckedAt).AvailabilityUnknown(AvailabilityReason.SourceAccessDenied, attempts: 1, httpStatus: 403))
                .Version("12.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected).CheckedAt(CheckedAt).AvailabilityUnknown(AvailabilityReason.ProtocolError, attempts: 1, httpStatus: 200))
                .Version("13.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)))
            .BuildRepository();

    public static FixtureRepository SourcesUnordered() =>
        new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered, "state-sources-unordered")
            .WithAccessContext("user:alice")
            .Source("Microsoft Visual Studio Offline Packages", "http://localhost:5080/v3/index.json")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p
                .From("Microsoft Visual Studio Offline Packages", b => b.Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)))
                .From("nuget.org", b => b.Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))))
            .BuildRepository();
}

/// <summary>
/// Читает контракт <see cref="IMetadataSnapshot"/> по одному и тому же множеству адресов: источник × ID × версия
/// (плюс версия-зонд, которой нет ни в одном индексе) — все пять методов. Так ответы фикстуры и билдера
/// сравниваются целиком, а не только там, где догадался заглянуть тест.
/// </summary>
internal static class SnapshotContractProbe
{
    private static readonly PackageVersion ProbeVersion = PackageVersion.Parse("9.9.9");

    public static IReadOnlyList<(string Address, object? Result)> Read(FixtureRepository repository, params FixtureRepository[] alsoCovered)
    {
        var sources = new List<PackageSource>();
        var ids = new List<PackageId>();
        var versionsById = new Dictionary<PackageId, HashSet<PackageVersion>>();

        foreach (var current in new[] { repository }.Concat(alsoCovered))
        {
            foreach (var source in current.Sources.Select(static entry => entry.Source))
            {
                if (!sources.Contains(source))
                {
                    sources.Add(source);
                }
            }

            foreach (var package in current.Packages)
            {
                if (!ids.Any(id => id.Equals(package.Id)))
                {
                    ids.Add(package.Id);
                }

                var versions = versionsById.TryGetValue(package.Id, out var set) ? set : [];
                versionsById[package.Id] = versions;
                foreach (var version in package.Blocks.SelectMany(static block => block.Versions).Select(static entry => entry.Version))
                {
                    versions.Add(version);
                }
            }
        }

        var snapshot = repository.Snapshot;
        var results = new List<(string, object?)>();
        foreach (var id in ids)
        {
            results.Add(($"sources[{id}]", ValueList<PackageSource>.Of(snapshot.GetSources(id))));
        }

        foreach (var source in sources)
        {
            results.Add(($"state[{source.Name}]", snapshot.GetSourceState(source)));

            foreach (var id in ids)
            {
                results.Add(($"index[{source.Name}][{id}]", snapshot.GetVersionIndex(source, id)));

                foreach (var version in versionsById[id].Append(ProbeVersion))
                {
                    var identity = new SourcedPackageIdentity(source, id, version);
                    results.Add(($"metadata[{source.Name}][{id}][{version}]", snapshot.GetVersionMetadata(identity)));
                    results.Add(($"availability[{source.Name}][{id}][{version}]", snapshot.GetAvailability(identity)));
                }
            }
        }

        return results;
    }
}

/// <summary>
/// Список с равенством по содержимому — для результатов пробника: массивы в ValueTuple сравниваются по ссылке.
/// </summary>
internal sealed class ValueList<T> : IEquatable<ValueList<T>>
{
    private ValueList(IReadOnlyList<T> items)
    {
        Items = items;
    }

    public IReadOnlyList<T> Items { get; }

    public static ValueList<T> Of(IEnumerable<T> items) => new([.. items]);

    public bool Equals(ValueList<T>? other) =>
        other is not null && (ReferenceEquals(Items, other.Items) || Items.SequenceEqual(other.Items));

    public override bool Equals(object? obj) => obj is ValueList<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in Items)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}
