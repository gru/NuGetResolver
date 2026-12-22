using System.Text;
using System.Text.Json;
using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Ошибка в фикстуре репозитория: какой файл, где в JSON и что именно неверно. Фикстура — входные данные теста,
/// поэтому её дефект — ошибка теста, а не кода приложения.
/// </summary>
public sealed class FixtureException : Exception
{
    internal FixtureException(string fixtureName, string? path, string message, Exception? inner = null)
        : base(Describe(fixtureName, path, message), inner)
    {
        FixtureName = fixtureName;
        Path = path;
    }

    /// <summary>Имя файла фикстуры (или «&lt;text&gt;» для текста).</summary>
    public string FixtureName { get; }

    /// <summary>Путь к месту в JSON (JSONPath-подобная запись) или <see langword="null"/>, если места нет.</summary>
    public string? Path { get; }

    private static string Describe(string fixtureName, string? path, string message) =>
        path is null
            ? $"Фикстура репозитория «{fixtureName}» некорректна: {message}"
            : $"Фикстура репозитория «{fixtureName}» некорректна в {path}: {message}";
}

/// <summary>
/// JSON-фикстуры синтетических репозиториев (задача 2, п. 1): файлы в
/// <c>tests/NuGetResolver.Tests/Fixtures/repositories/</c>. Загрузчик строг: неизвестные поля, неверные типы,
/// дубликаты ключей, противоречивые записи — <see cref="FixtureException"/> с путём к месту в JSON.
/// </summary>
/// <remarks>
/// <para>Имена файлов: <c>tNN-…</c> — сценарии ТЗ §13 (их добавляют тестировщики Solver'а), <c>state-…</c> — по
/// одному на различаемое состояние метаданных (их читают тесты загрузчика), <c>invalid-…</c> — некорректные
/// фикстуры, которые загрузчик обязан отклонить. Перечень пополняется в задачах 3 и 6.</para>
/// <para>Каталог ищется от каталога сборки тестов вверх до корня решения (по <c>NuGetResolver.sln</c>), поэтому
/// тесты не зависят от текущего каталога запуска и файлы не нужно копировать в выходной каталог.</para>
/// <para>Формат знает только тестовый проект.</para>
/// </remarks>
internal static class RepositoryFixtures
{
    private const string RelativePath = "tests/NuGetResolver.Tests/Fixtures/repositories";

    /// <summary>Каталог фикстур.</summary>
    public static string DirectoryPath { get; } = Locate();

    /// <summary>Полный путь к фикстуре.</summary>
    public static string PathOf(string name) => Path.Combine(DirectoryPath, name);

    /// <summary>Читает фикстуру из каталога.</summary>
    /// <exception cref="FileNotFoundException">Файла нет.</exception>
    /// <exception cref="FixtureException">Фикстура некорректна.</exception>
    public static FixtureRepository Load(string fileName)
    {
        var path = PathOf(fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Фикстура репозитория не найдена: {path}.", path);
        }

        return LoadText(File.ReadAllText(path, Encoding.UTF8), fileName);
    }

    /// <summary>Читает фикстуру из текста; имя подставляется в сообщения об ошибках.</summary>
    /// <exception cref="FixtureException">Фикстура некорректна.</exception>
    public static FixtureRepository LoadText(string json, string? fixtureName = null) =>
        FixtureJsonParser.Parse(json, fixtureName ?? "<text>");

    /// <summary>Имена всех JSON-файлов каталога в ординальном порядке.</summary>
    public static IReadOnlyList<string> ListFileNames() =>
        [.. Directory.GetFiles(DirectoryPath, "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    private static string Locate()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "NuGetResolver.sln")))
            {
                continue;
            }

            var fixtures = Path.Combine(directory.FullName, RelativePath);
            if (!Directory.Exists(fixtures))
            {
                throw new DirectoryNotFoundException($"Каталог фикстур репозиториев не найден: {fixtures}.");
            }

            return fixtures;
        }

        throw new DirectoryNotFoundException(
            "Над каталогом сборки тестов не найден корень решения с NuGetResolver.sln — фикстуры репозиториев недоступны.");
    }
}

/// <summary>
/// Строгий разбор JSON фикстуры в <see cref="RepositoryModel"/> — ту же модель, что собирает
/// <see cref="SnapshotBuilder"/>; поэтому фикстура и эквивалентный билдер дают одинаковый snapshot.
/// </summary>
internal static class FixtureJsonParser
{
    private const string AllowedSourcesField = "allowedSources";
    private const string MissingPrefix = "missing:";

    public static FixtureRepository Parse(string json, string fixtureName)
    {
        RepositoryModel model;

        try
        {
            using var document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            model = new Parser(fixtureName).ReadRoot(document.RootElement);
        }
        catch (JsonException exception)
        {
            throw new FixtureException(fixtureName, null, $"некорректный JSON: {exception.Message}", exception);
        }

        return FixtureJson.At(fixtureName, "$", () => FixtureRepository.Materialize(model));
    }

    private sealed class Parser
    {
        private const string RootPath = "$";
        private readonly RepositoryModel _model = new();
        private readonly string _fixtureName;
        private Dictionary<string, PackageSource>? _sourcesByName;
        private PackageAssets? _defaultAssets;

        public Parser(string fixtureName)
        {
            _fixtureName = fixtureName;
        }

        public RepositoryModel ReadRoot(JsonElement root)
        {
            var document = StrictObject.From(root, RootPath, _fixtureName);
            _model.SnapshotId = FixtureJson.NonBlankString(document.Require("snapshotId"), FixtureJson.Field(RootPath, "snapshotId"), _fixtureName);

            if (document.Optional("sourcePriority") is { } priority)
            {
                _model.Priority = FixtureJson.ParseEnum<SourcePriorityPolicy>(priority, FixtureJson.Field(RootPath, "sourcePriority"), _fixtureName, "sourcePriority");
            }

            if (document.Optional("accessContext") is { } accessContext)
            {
                _model.AccessContext = At(
                    FixtureJson.Field(RootPath, "accessContext"),
                    () => AccessContext.Create(FixtureJson.NonBlankString(accessContext, FixtureJson.Field(RootPath, "accessContext"), _fixtureName)));
            }

            if (document.Optional("defaultAssets") is { } defaultAssets)
            {
                _defaultAssets = ReadKnownAssets(defaultAssets, FixtureJson.Field(RootPath, "defaultAssets"));
            }

            ReadSources(document.Require("sources"), FixtureJson.Field(RootPath, "sources"));
            ReadPackages(document.Require("packages"), FixtureJson.Field(RootPath, "packages"));
            document.Seal();
            return _model;
        }

        private void ReadSources(JsonElement element, string path)
        {
            var items = FixtureJson.Array(element, path, _fixtureName);
            if (items.Length == 0)
            {
                throw new FixtureException(_fixtureName, path, "нужен хотя бы один источник.");
            }

            for (var i = 0; i < items.Length; i++)
            {
                var itemPath = FixtureJson.Index(path, i);
                var source = StrictObject.From(items[i], itemPath, _fixtureName);
                var name = FixtureJson.NonBlankString(source.Require("name"), FixtureJson.Field(itemPath, "name"), _fixtureName);
                var url = FixtureJson.NonBlankString(source.Require("url"), FixtureJson.Field(itemPath, "url"), _fixtureName);
                var packageSource = At(itemPath, () => new PackageSource(name, url));

                if (_model.FindSource(name) is not null)
                {
                    throw new FixtureException(_fixtureName, FixtureJson.Field(itemPath, "name"), $"источник «{name}» объявлен более одного раза.");
                }

                var state = SourceState.IsAvailable();
                if (source.Optional("state") is { } stateElement)
                {
                    state = ReadSourceState(stateElement, FixtureJson.Field(itemPath, "state"));
                }

                source.Seal();
                _model.Sources.Add(new SourceEntry { Source = packageSource, State = state });
            }

            _sourcesByName = _model.Sources.ToDictionary(entry => entry.Source.Name, entry => entry.Source, StringComparer.Ordinal);
        }

        private SourceState ReadSourceState(JsonElement element, string path)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String when element.GetString() == "Available":
                    return SourceState.IsAvailable();
                case JsonValueKind.Object:
                    break;
                default:
                    throw new FixtureException(
                        _fixtureName,
                        path,
                        $"ожидается \"Available\" или объект {{ \"unavailable\": \"<причина>\", \"detail\": \"…\" }}, получено {FixtureJson.Describe(element)}.");
            }

            var state = StrictObject.From(element, path, _fixtureName);
            var reasonPath = FixtureJson.Field(path, "unavailable");
            var reason = FixtureJson.ParseEnum<MetadataUnavailableReason>(state.Require("unavailable"), reasonPath, _fixtureName, "state.unavailable");
            string? detail = null;
            if (state.Optional("detail") is { } detailElement)
            {
                detail = FixtureJson.String(detailElement, FixtureJson.Field(path, "detail"), _fixtureName);
            }

            state.Seal();
            return At(path, () => SourceState.IsUnavailable(reason, detail));
        }

        private void ReadPackages(JsonElement element, string path)
        {
            var packages = StrictObject.From(element, path, _fixtureName);
            foreach (var (idText, value) in packages.TakeMap())
            {
                var idPath = FixtureJson.Key(path, idText);
                var id = At(idPath, () => PackageId.Create(idText));
                if (_model.Packages.Any(package => package.Id.Equals(id)))
                {
                    throw new FixtureException(_fixtureName, idPath, $"пакет «{id}» описан более одного раза (ID сравниваются без учёта регистра).");
                }

                var package = new PackageEntry { Id = id };
                _model.Packages.Add(package);
                ReadPackage(value, idPath, package);
            }
        }

        private void ReadPackage(JsonElement element, string path, PackageEntry package)
        {
            var block = StrictObject.From(element, path, _fixtureName);

            if (block.Optional(AllowedSourcesField) is { } allowed)
            {
                var allowedPath = FixtureJson.Field(path, AllowedSourcesField);
                var names = FixtureJson.Array(allowed, allowedPath, _fixtureName);
                if (names.Length == 0)
                {
                    throw new FixtureException(_fixtureName, allowedPath, "список применимых источников пуст: уберите поле, если применимы все источники.");
                }

                package.AllowedSources =
                [
                    .. names.Select((name, index) =>
                        ResolveSource(FixtureJson.NonBlankString(name, FixtureJson.Index(allowedPath, index), _fixtureName), FixtureJson.Index(allowedPath, index))),
                ];
            }

            foreach (var (sourceName, value) in block.TakeMap())
            {
                var sourcePath = FixtureJson.Key(path, sourceName);
                var source = ResolveSource(sourceName, sourcePath);
                ReadSourceBlock(value, sourcePath, package.GetOrCreateBlock(source));
            }
        }

        private void ReadSourceBlock(JsonElement element, string path, SourceBlockEntry block)
        {
            var sourceBlock = StrictObject.From(element, path, _fixtureName);

            var versionsPath = FixtureJson.Field(path, "versions");
            var versionElements = FixtureJson.Array(sourceBlock.Require("versions"), versionsPath, _fixtureName);
            foreach (var (item, index) in versionElements.Select((item, index) => (item, index)))
            {
                var versionPath = FixtureJson.Index(versionsPath, index);
                var version = At(versionPath, () => PackageVersion.Parse(FixtureJson.NonBlankString(item, versionPath, _fixtureName)));
                if (block.Find(version) is not null)
                {
                    throw new FixtureException(_fixtureName, versionPath, $"версия «{version}» встречается в списке версий более одного раза.");
                }

                block.GetOrCreate(version, _model.AccessContext);
            }

            var incomplete = false;
            var completenessPath = FixtureJson.Field(path, "completeness");
            if (sourceBlock.Optional("completeness") is { } completeness)
            {
                var text = FixtureJson.NonBlankString(completeness, completenessPath, _fixtureName);
                incomplete = text switch
                {
                    "Complete" => false,
                    "Incomplete" => true,
                    _ => throw new FixtureException(_fixtureName, completenessPath, $"ожидается \"Complete\" или \"Incomplete\", получено \"{text}\"."),
                };
            }

            var reasonPath = FixtureJson.Field(path, "completenessReason");
            if (sourceBlock.Optional("completenessReason") is { } reasonElement)
            {
                if (!incomplete)
                {
                    throw new FixtureException(_fixtureName, reasonPath, "причина неполноты допустима только при completeness = \"Incomplete\".");
                }

                var reason = FixtureJson.ParseEnum<MetadataUnavailableReason>(reasonElement, reasonPath, _fixtureName, "completenessReason");
                block.Completeness = At(reasonPath, () => Completeness.Incomplete(reason));
            }
            else if (incomplete)
            {
                throw new FixtureException(_fixtureName, completenessPath, "при completeness = \"Incomplete\" нужно поле \"completenessReason\".");
            }

            if (sourceBlock.Optional("updatedAt") is { } updatedAt)
            {
                block.UpdatedAt = FixtureJson.DateTime(updatedAt, FixtureJson.Field(path, "updatedAt"), _fixtureName);
            }

            foreach (var (versionText, value) in sourceBlock.TakeMap())
            {
                var versionPath = FixtureJson.Key(path, versionText);
                var version = At(versionPath, () => PackageVersion.Parse(versionText));
                var entry = block.Find(version)
                    ?? throw new FixtureException(_fixtureName, versionPath, $"запись версии «{versionText}» не входит в список версий «versions».");
                ReadVersionRecord(value, versionPath, entry);
            }
        }

        private void ReadVersionRecord(JsonElement element, string path, VersionEntry entry)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var text = element.GetString()!;
                if (!text.StartsWith(MissingPrefix, StringComparison.Ordinal))
                {
                    throw new FixtureException(_fixtureName, path, $"строковая запись версии должна иметь вид \"{MissingPrefix}<причина>\", получено \"{text}\".");
                }

                entry.HasMetadata = false;
                entry.MissingReason = FixtureJson.ParseEnum<MetadataUnavailableReason>(
                    text[MissingPrefix.Length..], path, _fixtureName, "запись версии");
                entry.Availability = null;
                return;
            }

            var record = StrictObject.From(element, path, _fixtureName);

            // Запись версии есть: умолчания записи — подтверждённая доступность в контексте доступа репозитория.
            entry.HasMetadata = true;
            entry.AccessContext = _model.AccessContext;
            entry.Availability = FixtureDefaults.DefaultAvailability(_model.AccessContext);

            if (record.Optional("groups") is { } groups)
            {
                entry.Groups = ReadGroups(groups, FixtureJson.Field(path, "groups"));
            }

            if (record.Optional("assets") is { } assets)
            {
                entry.Assets = ReadAssets(assets, FixtureJson.Field(path, "assets"));
            }
            else
            {
                entry.Assets = _defaultAssets ?? new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected);
            }

            if (record.Optional("listed") is { } listed)
            {
                entry.Listed = FixtureJson.Bool(listed, FixtureJson.Field(path, "listed"), _fixtureName)
                    ? ListedStatus.Listed
                    : ListedStatus.Unlisted;
            }

            if (record.Optional("contentHash") is { } contentHash)
            {
                entry.ContentHash = FixtureJson.NonBlankString(contentHash, FixtureJson.Field(path, "contentHash"), _fixtureName);
            }

            if (record.Optional("retrievedAt") is { } retrievedAt)
            {
                entry.RetrievedAt = FixtureJson.DateTime(retrievedAt, FixtureJson.Field(path, "retrievedAt"), _fixtureName);
            }

            if (record.Optional("availability") is { } availability)
            {
                ReadAvailability(availability, FixtureJson.Field(path, "availability"), entry);
            }

            record.Seal();
        }

        private DependencyGroupSet ReadGroups(JsonElement element, string path)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return new DependencyGroupSet.Unknown(
                        FixtureJson.ParseEnum<MetadataUnavailableReason>(element.GetString()!, path, _fixtureName, "groups"));
                case JsonValueKind.Object:
                    break;
                default:
                    throw new FixtureException(
                        _fixtureName, path, $"ожидается объект групп по TFM или строка-причина неизвестности, получено {FixtureJson.Describe(element)}.");
            }

            var groups = StrictObject.From(element, path, _fixtureName);
            var list = new List<DependencyGroup>();
            foreach (var (frameworkName, value) in groups.TakeMap())
            {
                var groupPath = FixtureJson.Key(path, frameworkName);
                var dependencies = StrictObject.From(value, groupPath, _fixtureName);
                var framework = TargetFrameworks.ParseFromFeed(frameworkName);
                var packages = new List<PackageDependency>();
                foreach (var (idText, range) in dependencies.TakeMap())
                {
                    var dependencyPath = FixtureJson.Key(groupPath, idText);
                    var id = At(dependencyPath, () => PackageId.Create(idText));
                    var packageRange = At(
                        dependencyPath,
                        () => PackageVersionRange.Parse(FixtureJson.NonBlankString(range, dependencyPath, _fixtureName)));
                    packages.Add(new PackageDependency(id, packageRange, framework));
                }

                list.Add(At(
                    groupPath,
                    () => new DependencyGroup(framework, packages, frameworkName: frameworkName.Length == 0 ? null : frameworkName)));
            }

            return At(path, () => DependencyGroupSet.FromGroups(list));
        }

        private PackageAssets ReadAssets(JsonElement element, string path)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return new PackageAssets.Unknown(
                        FixtureJson.ParseEnum<MetadataUnavailableReason>(element.GetString()!, path, _fixtureName, "assets"));
                case JsonValueKind.Object:
                    return ReadKnownAssets(element, path);
                default:
                    throw new FixtureException(
                        _fixtureName, path, $"ожидается объект папок assets или строка-причина неизвестности, получено {FixtureJson.Describe(element)}.");
            }
        }

        private PackageAssets ReadKnownAssets(JsonElement element, string path)
        {
            var folders = StrictObject.From(element, path, _fixtureName);
            var list = new List<PackageAssetFolder>();
            foreach (var (folder, value) in folders.TakeMap())
            {
                var folderPath = FixtureJson.Key(path, folder);
                var items = FixtureJson.Array(value, folderPath, _fixtureName);
                var frameworks = items
                    .Select((item, index) => TargetFrameworks.ParseFromFeed(FixtureJson.NonBlankString(item, FixtureJson.Index(folderPath, index), _fixtureName)))
                    .ToArray();
                list.Add(At(folderPath, () => new PackageAssetFolder(folder, frameworks)));
            }

            return At(path, () => PackageAssets.FromFolders(list));
        }

        private void ReadAvailability(JsonElement element, string path, VersionEntry entry)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var text = element.GetString();
                entry.Availability = text switch
                {
                    "Available" => FixtureDefaults.DefaultAvailability(_model.AccessContext),
                    "Unavailable" => At(
                        path,
                        () => DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, _model.AccessContext)),
                    "Unknown" => At(path, () => DownloadAvailability.NotChecked(_model.AccessContext)),
                    _ => throw new FixtureException(
                        _fixtureName, path, $"ожидается \"Available\", \"Unavailable\", \"Unknown\" или объект записи, получено \"{text}\"."),
                };
                return;
            }

            var record = StrictObject.From(element, path, _fixtureName);
            var status = FixtureJson.ParseEnum<AvailabilityStatus>(record.Require("status"), FixtureJson.Field(path, "status"), _fixtureName, "status");
            var reason = FixtureJson.ParseEnum<AvailabilityReason>(record.Require("reason"), FixtureJson.Field(path, "reason"), _fixtureName, "reason");

            // NotChecked и AccessContextMismatch по умолчанию описываются без попыток и без времени проверки.
            var attempts = reason is AvailabilityReason.NotChecked or AvailabilityReason.AccessContextMismatch ? 0 : 1;
            if (record.Optional("attempts") is { } attemptsElement)
            {
                attempts = FixtureJson.NonNegativeInt(attemptsElement, FixtureJson.Field(path, "attempts"), _fixtureName);
            }

            int? httpStatus = status == AvailabilityStatus.Unavailable
                ? reason switch
                {
                    AvailabilityReason.Forbidden => 403,
                    AvailabilityReason.NotFound => 404,
                    AvailabilityReason.Gone => 410,
                    _ => null,
                }
                : null;
            if (record.Optional("httpStatus") is { } httpElement)
            {
                httpStatus = FixtureJson.NonNegativeInt(httpElement, FixtureJson.Field(path, "httpStatus"), _fixtureName);
            }

            DateTimeOffset? checkedAt = attempts > 0 ? FixtureDefaults.CheckedAt : null;
            if (record.Optional("checkedAt") is { } checkedElement)
            {
                checkedAt = FixtureJson.DateTime(checkedElement, FixtureJson.Field(path, "checkedAt"), _fixtureName);
            }

            var context = _model.AccessContext;
            if (record.Optional("accessContext") is { } contextElement)
            {
                var contextPath = FixtureJson.Field(path, "accessContext");
                context = At(contextPath, () => AccessContext.Create(FixtureJson.NonBlankString(contextElement, contextPath, _fixtureName)));
            }

            record.Seal();
            entry.AccessContext = context;
            entry.Availability = At(
                path,
                () => DownloadAvailability.Create(status, reason, attempts, httpStatus, checkedAt, context),
                "запись доступности противоречива");
        }

        private PackageSource ResolveSource(string name, string path) =>
            _sourcesByName is not null && _sourcesByName.TryGetValue(name, out var source)
                ? source
                : throw new FixtureException(_fixtureName, path, $"источник «{name}» не объявлен в поле \"sources\".");

        private T At<T>(string path, Func<T> factory, string? prefix = null) =>
            FixtureJson.At(_fixtureName, path, factory, prefix);
    }
}
