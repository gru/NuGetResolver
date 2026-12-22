using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Билдер и эквивалентная JSON-фикстура дают одинаковый ответ контракта <see cref="IMetadataSnapshot"/> по всем
/// методам (задача 2, п. 1: «тот же snapshot, что и эквивалентная фикстура»).
/// </summary>
public sealed class BuilderMatchesFixtureTests
{
    public static IEnumerable<object?[]> Fixtures() =>
        [.. EquivalentBuilders.All().Select(fixture => new object?[] { fixture.FileName })];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Builder_and_fixture_give_the_same_enumerable_content(string fileName)
    {
        var fromFixture = RepositoryFixtures.Load(fileName);
        var fromBuilder = EquivalentBuilders.All().Single(fixture => fixture.FileName == fileName).Build();

        Assert.Equal(fromFixture, fromBuilder);
        Assert.Equal(fromFixture.SnapshotId, fromBuilder.SnapshotId);
        Assert.Equal(fromFixture.SourcePriority, fromBuilder.SourcePriority);
        Assert.Equal(fromFixture.AccessContext, fromBuilder.AccessContext);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Builder_and_fixture_answer_every_contract_method_alike(string fileName)
    {
        var fromFixture = RepositoryFixtures.Load(fileName);
        var fromBuilder = EquivalentBuilders.All().Single(fixture => fixture.FileName == fileName).Build();

        var expected = SnapshotContractProbe.Read(fromFixture, fromBuilder);
        var actual = SnapshotContractProbe.Read(fromBuilder, fromFixture);

        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Fixture_text_loaded_twice_is_the_same_repository(string fileName)
    {
        var first = RepositoryFixtures.Load(fileName);
        var second = RepositoryFixtures.LoadText(File.ReadAllText(RepositoryFixtures.PathOf(fileName)), fileName);

        Assert.Equal(first, second);
        Assert.Equal(SnapshotContractProbe.Read(first, second), SnapshotContractProbe.Read(second, first));
    }

    [Fact]
    public void Probe_reads_all_five_methods_over_sources_ids_and_versions()
    {
        var repository = RepositoryFixtures.Load("t09-diamond-intersecting.json");

        var probe = SnapshotContractProbe.Read(repository);

        // 4 ID × GetSources + 1 источник × (GetSourceState + Σ по ID (GetVersionIndex + (версии + 1 зонд) × 2 метода)).
        // У PackageA, B, C по одной версии, у PackageD — две.
        Assert.Equal(4 + 1 + (1 + 2 * 2) * 3 + (1 + 3 * 2), probe.Count);
        Assert.Equal(27, probe.Count);
        Assert.Equal(
            [
                "sources[PackageA]", "sources[PackageB]", "sources[PackageC]", "sources[PackageD]",
                "state[nuget.org]",
                "index[nuget.org][PackageA]",
                "metadata[nuget.org][PackageA][1.0.0]", "availability[nuget.org][PackageA][1.0.0]",
                "metadata[nuget.org][PackageA][9.9.9]", "availability[nuget.org][PackageA][9.9.9]",
                "index[nuget.org][PackageB]",
            ],
            probe.Take(11).Select(entry => entry.Address).ToArray());
    }

    [Fact]
    public void Every_valid_fixture_has_a_builder_in_this_test()
    {
        var files = RepositoryFixtures.ListFileNames()
            .Where(name => !name.StartsWith("invalid-", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(
            files,
            EquivalentBuilders.All().Select(fixture => fixture.FileName).Order(StringComparer.Ordinal).ToArray());
    }
}
