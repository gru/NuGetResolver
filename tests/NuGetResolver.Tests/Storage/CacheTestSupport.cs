using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Рабочий каталог теста кеша во временном месте: сам кеш — в подкаталоге <c>cache</c>, чтобы тест мог заметить
/// файл, оказавшийся за пределами корня кеша. Удаляется вместе с тестом.
/// </summary>
internal sealed class CacheTestDirectory : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nuget-resolver-cache-tests", Guid.NewGuid().ToString("N"));

    /// <summary>Корень кеша.</summary>
    public string CacheRoot => Path.Combine(_root, "cache");

    /// <summary>Ещё один каталог кеша рядом с первым — для сравнения деревьев.</summary>
    public string OtherCacheRoot => Path.Combine(_root, "other-cache");

    /// <summary>Каталог теста целиком.</summary>
    public string TestRoot => _root;

    public CacheTestDirectory()
    {
        Directory.CreateDirectory(_root);
    }

    /// <summary>Все файлы и каталоги под каталогом: относительные пути с «/», в ординальном порядке.</summary>
    public IReadOnlyList<string> EntriesUnder(string directory) =>
        [.. Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>Все файлы под каталогом: относительные пути с «/», в ординальном порядке.</summary>
    public IReadOnlyList<string> FilesUnder(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>Отображение дерева: «относительный путь = содержимое» по каждому файлу, в ординальном порядке путей.</summary>
    public IReadOnlyList<string> TreeImage(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => $"{Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/')}={Convert.ToBase64String(File.ReadAllBytes(path))}")
            .Order(StringComparer.Ordinal)];

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Временный каталог прибирает операционная система.
        }
    }
}

/// <summary>
/// Запись синтетического репозитория (фикстуры или билдера) в файловый кеш через <see cref="CacheWriter"/> и
/// чтение обратно через <see cref="CacheStore.OpenSnapshot"/>.
/// </summary>
internal static class CacheTestWrite
{
    /// <summary>Время создания манифеста и проверки источников — фиксированное, без часов.</summary>
    public static readonly DateTimeOffset WrittenAt = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Момент открытия snapshot'а, когда он не важен (без срока актуальности).</summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Манифест репозитория: источники в порядке приоритета, без аутентификации.</summary>
    public static CacheManifest ManifestOf(FixtureRepository repository) =>
        new(WrittenAt, repository.SourcePriority, [.. repository.Sources.Select((entry, index) => new CacheSourceEntry(entry.Source, index))]);

    /// <summary>Записывает репозиторий целиком: манифест, состояния источников, индексы, метаданные, результаты проверок.</summary>
    public static void Write(string cacheRoot, FixtureRepository repository)
    {
        var writer = CacheWriter.Open(cacheRoot);
        writer.WriteManifest(ManifestOf(repository));
        foreach (var entry in repository.Sources)
        {
            writer.WriteSourceState(entry.Source, entry.State, WrittenAt);
        }

        foreach (var package in repository.Packages)
        {
            foreach (var block in package.Blocks)
            {
                writer.WriteVersionIndex(block.Index);
                foreach (var version in block.Versions)
                {
                    if (version.Metadata is PackageVersionMetadataState.Found found)
                    {
                        writer.WriteVersionMetadata(found.Metadata);
                    }

                    // «Проверки не было» в файле не хранится: отсутствующая запись читается так же.
                    if (version.Availability is { Status: not AvailabilityStatus.Unknown } or { Reason: not AvailabilityReason.NotChecked })
                    {
                        writer.WriteAvailability(new SourcedPackageIdentity(block.Source, package.Id, version.Version), version.Availability);
                    }
                }
            }
        }
    }

    /// <summary>Открывает snapshot в контексте доступа и политике источников репозитория, без срока актуальности.</summary>
    public static FileMetadataSnapshot Open(string cacheRoot, FixtureRepository repository) =>
        Open(cacheRoot, repository, availabilityTtl: null);

    /// <summary>Открывает snapshot в контексте доступа и политике источников репозитория с заданным сроком актуальности.</summary>
    public static FileMetadataSnapshot Open(string cacheRoot, FixtureRepository repository, TimeSpan? availabilityTtl) =>
        CacheStore.OpenSnapshot(cacheRoot, new SnapshotPolicy(repository.AccessContext, availabilityTtl, Now, repository.SourcePriority));

    /// <summary>
    /// Стандартный кеш: один источник, один пакет, одна версия — все пять видов файлов, целые и неповреждённые.
    /// </summary>
    public static void WriteStandard(string cacheRoot, string sourceName = FixtureDefaults.NuGetOrg)
    {
        var source = new PackageSource(sourceName, FixtureDefaults.NuGetOrgUrl);
        var id = PackageId.Create("A");
        var identity = new SourcedPackageIdentity(source, id, PackageVersion.Parse("1.0.0"));
        var writer = CacheWriter.Open(cacheRoot);
        writer.WriteManifest(new CacheManifest(WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(source, 0)]));
        writer.WriteSourceState(source, SourceState.IsAvailable(), WrittenAt);
        writer.WriteVersionIndex(StandardIndex(source, [PackageVersion.Parse("1.0.0")]));
        writer.WriteVersionMetadata(StandardMetadata(identity));
        writer.WriteAvailability(identity, DownloadAvailability.Available(1, 206, WrittenAt, AccessContext.Anonymous));
    }

    public static PackageVersionIndex StandardIndex(PackageSource source, PackageVersion[] versions) =>
        new(source, PackageId.Create("A"), versions, Completeness.Complete, WrittenAt);

    public static PackageVersionMetadata StandardMetadata(SourcedPackageIdentity identity) =>
        new(identity, DependencyGroupSet.NoDependencies(), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected));

    /// <summary>Поиск по snapshot с TFM и политикой prerelease требований, без ограничений поиска.</summary>
    public static SearchResult Search(IMetadataSnapshot snapshot, Requirements requirements) =>
        new SearchResolver(snapshot, requirements.TargetFramework, requirements.Prerelease).Search(requirements);

    /// <summary>Политика анонимного контекста доступа с явным приоритетом источников.</summary>
    public static SnapshotPolicy AnonymousPolicy(TimeSpan? availabilityTtl = null) =>
        new(AccessContext.Anonymous, availabilityTtl, Now, SourcePriorityPolicy.ExplicitPriority);

    /// <summary>Открывает snapshot анонимного контекста доступа без срока актуальности и с явным приоритетом источников.</summary>
    public static FileMetadataSnapshot OpenAnonymous(string cacheRoot) =>
        CacheStore.OpenSnapshot(cacheRoot, new SnapshotPolicy(AccessContext.Anonymous, availabilityTtl: null, Now, SourcePriorityPolicy.ExplicitPriority));

    /// <summary>Репозиторий из билдера с одним источником по умолчанию.</summary>
    public static FixtureRepository Repository(Action<SnapshotBuilder> configure)
    {
        var builder = new SnapshotBuilder("net8.0", snapshotId: "cache-test");
        configure(builder);
        return builder.BuildRepository();
    }

    /// <summary>Источник nuget.org, каким его создаёт билдер.</summary>
    public static readonly PackageSource NuGetOrg = new(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl);
}

/// <summary>
/// Читает контракт <see cref="IMetadataSnapshot"/> по одному и тому же множеству адресов: источник × ID × версия
/// (плюс версия-зонд, которой нет ни в одном индексе) и все пять методов — так ответы in-memory и файлового
/// snapshot'ов сравниваются целиком, а не там, где догадался заглянуть тест.
/// </summary>
internal static class CacheTestRead
{
    private static readonly PackageVersion ProbeVersion = PackageVersion.Parse("9.9.9");

    public static IReadOnlyList<(string Address, object? Result)> All(IMetadataSnapshot snapshot, FixtureRepository repository)
    {
        var results = new List<(string, object?)>();
        results.Add(("SourcePriority", snapshot.SourcePriority));
        results.Add(("Sources", ValueList<PackageSource>.Of(snapshot.Sources)));

        foreach (var package in repository.Packages)
        {
            results.Add(($"sources[{package.Id}]", ValueList<PackageSource>.Of(snapshot.GetSources(package.Id))));
        }

        foreach (var source in repository.Sources.Select(static entry => entry.Source))
        {
            results.Add(($"state[{source.Name}]", snapshot.GetSourceState(source)));
            foreach (var package in repository.Packages)
            {
                results.Add(($"index[{source.Name}][{package.Id}]", snapshot.GetVersionIndex(source, package.Id)));
                var versions = package.Blocks.SelectMany(static block => block.Versions).Select(static entry => entry.Version);
                foreach (var version in versions.Append(ProbeVersion))
                {
                    var identity = new SourcedPackageIdentity(source, package.Id, version);
                    results.Add(($"metadata[{source.Name}][{package.Id}][{version}]", snapshot.GetVersionMetadata(identity)));
                    results.Add(($"availability[{source.Name}][{package.Id}][{version}]", snapshot.GetAvailability(identity)));
                }
            }
        }

        return results;
    }

    public static PackageVersionMetadata Found(IMetadataSnapshot snapshot, PackageSource source, string id, PackageVersion version) =>
        Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, PackageId.Create(id), version))).Metadata;
}

/// <summary>
/// Ответы файлового snapshot'а, ожидаемые для репозитория, записанного через <see cref="CacheWriter"/>: ответы
/// in-memory snapshot'а после проекции правил кеша этапа 1. Проекция меняет ответ только там, где раскладка кеша
/// хранит иное: применимые источники — все (source mappings не реализуются); версия без записи метаданных —
/// <c>Missing(NotCollected)</c> (причина отсутствия записи файлом не хранится); результат проверки чужого контекста
/// доступа — <c>Unknown(AccessContextMismatch)</c>. На всех остальных адресах ответ файлового snapshot'а обязан
/// совпасть с in-memory ответом без всяких оговорок.
/// </summary>
internal static class CacheTestExpectation
{
    public static IReadOnlyList<(string Address, object? Result)> OnFile(
        IReadOnlyList<(string Address, object? Result)> inMemory,
        FixtureRepository repository,
        SnapshotPolicy policy)
    {
        var answers = new List<(string, object?)>(inMemory.Count);
        foreach (var (address, result) in inMemory)
        {
            answers.Add((address, Project(repository, policy, address, result)));
        }

        return answers;
    }

    private static object? Project(FixtureRepository repository, SnapshotPolicy policy, string address, object? result)
    {
        if (address.StartsWith("sources[", StringComparison.Ordinal))
        {
            return ValueList<PackageSource>.Of(repository.Snapshot.Sources);
        }

        if (result is PackageVersionMetadataState.Missing missing
            && (missing.Reason != MetadataUnavailableReason.NotCollected || missing.Detail is not null))
        {
            return new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected);
        }

        if (result is DownloadAvailability availability && !availability.AccessContext.Equals(policy.AccessContext))
        {
            return DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch, 0, null, null, policy.AccessContext);
        }

        return result;
    }
}
