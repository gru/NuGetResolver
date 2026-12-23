using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Данные кеша и источник, с которого они собраны (ТЗ §4.3, §9.2, §9.4 п. 1 и 5, §9.5; §13 T22, T23, T36): данные
/// источника привязаны к его адресу, а не только к имени; отмена и предел времени не портят действующий кеш.
/// </summary>
public sealed class CollectorSourceIdentityTests
{
    private const string OldAddress = "https://old.example/v3/index.json";

    private const string NewAddress = "https://new.example/v3/index.json";

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageId A = PackageId.Create("A");

    // ---- Тот же ключ источника, другой адрес ----

    // Данные источника лежат под ключом его имени. Если адрес изменился, в кеше — данные другого feed'а: прежде они
    // читались как данные нового (ложный доказанный Unsatisfiable: «пакета B нет ни в одном источнике»).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T22_A_source_that_kept_its_name_but_changed_its_address_does_not_inherit_the_data_of_the_old_feed(bool removedInBetween)
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var oldFeed = new FakeV3Feed(Repository(OldAddress, "B"));
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, oldFeed, oldFeed.SourceConfigs, clock));
        var metadata = Path.Combine(directory.CacheRoot, "packages", "internal", "a", "1.0.0.json");
        Assert.Equal("B", DependencyOf(File.ReadAllText(metadata)));

        if (removedInBetween)
        {
            // Источник на время исключали из настроек: его данные остаются в кеше и не читаются.
            var without = new FakeV3Feed(Repository(OldAddress, "B"));
            var publicOnly = without.SourceConfigs.Where(static source => source.Name == "nuget.org").ToArray();
            await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, without, publicOnly, clock));
            Assert.True(File.Exists(metadata));
        }

        // Тот же ключ «internal», другой feed: A 1.0.0 зависит уже от C, B в нём нет.
        var feed = new FakeV3Feed(Repository(NewAddress, "C"));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock);
        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Empty(report.Result.Incompleteness);
        Assert.Equal([A, PackageId.Create("C")], report.Result.Graph!.Packages.Select(static package => package.Id));
        Assert.Equal(feed.Source("internal"), report.Result.Graph.Find(A)!.Identity.Source);
        Assert.Equal(1, feed.RequestCount(feed.RegistrationIndexUrl("internal", "A")));
        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("internal", "A", "1.0.0")));
        Assert.Equal("C", DependencyOf(File.ReadAllText(metadata)));
        Assert.Equal(CollectorScenario.Started, CacheTestRead.Found(snapshot, feed.Source("internal"), "A", One).RetrievedAt);

        // Ни метаданных, ни подтверждений прежнего feed'а в кеше не осталось: в новом feed пакета B нет — пустой
        // полный индекс, если он вообще запрашивался, а не прежние метаданные и подтверждение.
        var b = snapshot.GetVersionIndex(feed.Source("internal"), PackageId.Create("B"));
        Assert.True(b is null || (b.Completeness.IsComplete && b.Versions.Count == 0), "индекс B в новом feed: " + b?.Completeness);
        Assert.False(File.Exists(Path.Combine(directory.CacheRoot, "packages", "internal", "b", "1.0.0.json")));
        Assert.False(Directory.Exists(Path.Combine(directory.CacheRoot, "availability", "anonymous", "internal", "b")));
        Assert.Equal(
            DownloadAvailability.Available(1, 206, CollectorScenario.Started, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(feed.Source("internal"), A, One)));
    }

    // Новый feed запрещает содержимое версии, которую прежний подтверждал: подтверждение не переносится с feed'а на feed.
    [Fact]
    public async Task T36_A_version_the_new_feed_forbids_is_not_confirmed_by_the_record_of_the_old_feed()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = TestRequirements.Roots(("A", "[1.0.0]")).Build();
        var oldFeed = new FakeV3Feed(Repository(OldAddress, "B", withPublic: false));
        var firstOptions = CollectorScenario.Options(directory.CacheRoot, oldFeed, oldFeed.SourceConfigs, clock);
        var first = await CollectorScenario.Collect(requirements, firstOptions);
        Assert.Equal(SearchStatus.Optimal, first.Result.Status);
        Assert.True(CollectorScenario.Open(directory.CacheRoot, firstOptions).GetAvailability(new SourcedPackageIdentity(oldFeed.Source("internal"), A, One)).IsConfirmed);

        var feed = new FakeV3Feed(Repository(NewAddress, "C", withPublic: false));
        feed.OnGet(feed.ContentUrl("internal", "A", "1.0.0"), FakeResponse.Status(403));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock);
        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("internal", "A", "1.0.0")));
        Assert.Equal(
            DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CollectorScenario.Started, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(feed.Source("internal"), A, One)));
        Assert.Equal(SearchStatus.Unsatisfiable, report.Result.Status);
        Assert.Empty(report.Result.Incompleteness);
        Assert.Contains(report.Result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.VersionUnavailable);
    }

    // Тот же адрес — данные переиспользуются, ничего не пересобирается (T21).
    [Fact]
    public async Task A_source_that_kept_its_address_keeps_its_data()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = Repository(NewAddress, "C");
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, new FakeV3Feed(repository), new FakeV3Feed(repository).SourceConfigs, clock));

        var feed = new FakeV3Feed(repository);
        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock));

        Assert.Equal(0, feed.RequestCount(feed.RegistrationIndexUrl("internal", "A")));
        Assert.Equal(0, feed.RequestUrls.Count(static url => url.EndsWith(".nupkg", StringComparison.Ordinal)));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Сброс данных источника при смене адреса не следует по ссылке-каталогу: иначе collect удалил бы данные прежнего
    // feed'а за пределами корня кеша. Отказ — CacheException по контракту сбора, до единого запроса к feed'у.
    [SymlinkFact]
    public async Task T23_Resetting_a_source_whose_address_changed_does_not_delete_through_a_symlink()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var oldFeed = new FakeV3Feed(Repository(OldAddress, "B"));
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, oldFeed, oldFeed.SourceConfigs, clock));
        var packages = Path.Combine(directory.CacheRoot, "packages");
        var outside = Path.Combine(directory.TestRoot, "outside-packages");
        Directory.Move(packages, outside);
        Directory.CreateSymbolicLink(packages, outside);
        var before = directory.TreeImage(outside);

        var feed = new FakeV3Feed(Repository(NewAddress, "C"));
        var exception = await Assert.ThrowsAsync<CacheException>(
            () => CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock)));

        Assert.Equal("packages/internal", exception.Path);
        Assert.Equal(before, directory.TreeImage(outside));
        Assert.Empty(feed.RequestLog);
    }

    // ---- Отмена и предел времени не портят действующий кеш (ТЗ §9.5, §13 T23) ----

    // Отменённый refresh не доходил до источников — прежние записи состояния (Available) не перезаписываются
    // выдуманным «TemporaryFailure: источник не опрошен»: иначе действующий кеш давал бы Feasible вместо Optimal.
    [Fact]
    public async Task T23_A_cancelled_refresh_keeps_the_valid_state_records_of_the_sources_it_did_not_reach()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = TwoFeeds();
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var first = new FakeV3Feed(repository);
        var options = CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock);
        Assert.Equal(SearchStatus.Optimal, (await CollectorScenario.Collect(requirements, options)).Result.Status);
        var before = directory.TreeImage(directory.CacheRoot);

        var feed = new FakeV3Feed(repository);
        var transport = new CollectorScenario.HoldingTransport(feed, static request => request.Uri.AbsoluteUri.EndsWith("index.json", StringComparison.Ordinal) && !request.Uri.AbsoluteUri.Contains("/a/", StringComparison.Ordinal) && !request.Uri.AbsoluteUri.Contains("/reg/", StringComparison.Ordinal));
        var cancellation = new CancellationTokenSource();
        var collecting = CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs, clock), cancellation.Token);
        await transport.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collecting);

        // Кеш не изменился: записи состояния не тронуты, манифест записан теми же байтами.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.All(feed.SourceConfigs, source => Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(source.ToSource())));
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
        var offline = CollectorScenario.Search(snapshot, requirements, options);
        Assert.Equal(SearchStatus.Optimal, offline.Status);
        Assert.Empty(offline.Incompleteness);
        Assert.Empty(snapshot.CorruptedFiles);
    }

    [Fact]
    public async Task T23_A_timed_out_refresh_reports_and_keeps_the_valid_state_records_of_the_sources_it_did_not_reach()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = TwoFeeds();
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var first = new FakeV3Feed(repository);
        var firstOptions = CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock);
        Assert.Equal(SearchStatus.Optimal, (await CollectorScenario.Collect(requirements, firstOptions)).Result.Status);

        // Каждый запрос «длится» два часа: предел в один час исчерпан после service index первого источника.
        var feed = new FakeV3Feed(repository);
        var transport = new CollectorScenario.ObserverTransport(feed, _ => clock.Now = clock.Now.AddHours(2));
        var options = CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs, clock, overallTimeout: TimeSpan.FromHours(1));
        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(CollectStopReason.TimedOut, report.StopReason);
        Assert.Equal(new RequestCounts(1, 0, 0), report.Requests);
        Assert.All(feed.SourceConfigs, source => Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(source.ToSource())));
        Assert.Equal([SourceState.IsAvailable(), SourceState.IsAvailable()], report.Sources.Select(static source => source.State).ToArray());
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Empty(snapshot.CorruptedFiles);
    }

    // ---- Помощники ----

    // internal (по адресу address) с A 1.0.0 → <dependency>; с withPublic — и nuget.org с такой же A 1.0.0.
    private static FixtureRepository Repository(string address, string dependency, bool withPublic = true)
    {
        var builder = new SnapshotBuilder("net8.0").Source("internal", address);
        if (withPublic)
        {
            builder.Source(FixtureDefaults.NuGetOrg);
        }

        builder.Package("A", p =>
        {
            if (withPublic)
            {
                p.From("nuget.org", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn(dependency, "[1.0.0,)")));
            }

            p.From("internal", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn(dependency, "[1.0.0,)")));
        });
        return builder.Package(dependency, p => p.Version("1.0.0")).BuildRepository();
    }

    // internal и nuget.org, в обоих A 1.0.0 без зависимостей.
    private static FixtureRepository TwoFeeds() =>
        new SnapshotBuilder("net8.0")
            .Source("internal", OldAddress)
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository();

    private static string DependencyOf(string metadataJson)
    {
        using var document = System.Text.Json.JsonDocument.Parse(metadataJson);
        return document.RootElement.GetProperty("dependencyGroups")[0].GetProperty("dependencies")[0].GetProperty("id").GetString()!;
    }
}
