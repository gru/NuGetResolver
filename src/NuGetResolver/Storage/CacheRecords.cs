using System.Text.Json;
using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>Запись состояния источника, прочитанная из <c>sources/&lt;sourceKey&gt;.json</c>.</summary>
internal sealed record SourceStateRecord(string Name, Uri Url, SourceState State, DateTimeOffset CheckedAt);

/// <summary>Запись индекса версий, прочитанная из <c>index.json</c>; источник подставляет snapshot из манифеста.</summary>
internal sealed record VersionIndexRecord(
    PackageId Id,
    string SourceName,
    IReadOnlyList<PackageVersion> Versions,
    Completeness Completeness,
    DateTimeOffset UpdatedAt);

/// <summary>Запись метаданных версии, прочитанная из <c>&lt;versionKey&gt;.json</c>.</summary>
internal sealed record VersionMetadataRecord(
    PackageId Id,
    PackageVersion Version,
    string SourceName,
    DependencyGroupSet DependencyGroups,
    PackageAssets Assets,
    ListedStatus Listed,
    string? ContentHash,
    DateTimeOffset? RetrievedAt);

/// <summary>Запись результата проверки скачиваемости, прочитанная из файла каталога <c>availability</c>.</summary>
internal sealed record AvailabilityRecord(DownloadAvailability Availability);

/// <summary>Прочитанный только заголовок <c>manifest.json</c>: читаем ли JSON и какова версия схемы.</summary>
/// <param name="IsJson"><see langword="true"/>, если файл — JSON-объект (пусть и с другими дефектами).</param>
/// <param name="SchemaVersion">Версия схемы, если в объекте есть целочисленное поле <c>schemaVersion</c>.</param>
internal readonly record struct ManifestProbe(bool IsJson, int? SchemaVersion);

/// <summary>
/// Пять видов записей кеша схемы 1 (раскладка задачи 4): манифест, состояние источника, индекс версий, метаданные
/// версии и результат проверки скачиваемости. Запись детерминирована, чтение строгое.
/// </summary>
/// <remarks>
/// <para>Каждая запись хранит исходные имена (источника, ID, версии, контекста доступа) — по ним запись и открытие
/// snapshot'а обнаруживают два имени с одним ключом кеша.</para>
/// <para>Dependency groups хранят строки TFM так, как их отдал feed (<c>framework</c>); четыре состояния — группа
/// отсутствует (в наборе есть группы, но не для целевого TFM), группа пустая (пустой массив зависимостей),
/// неизвестные метаданные (<c>{"unknown": …}</c>) и подтверждённое отсутствие зависимостей (пустой массив групп) —
/// после записи и чтения различимы.</para>
/// </remarks>
internal static class CacheRecords
{
    /// <summary>Имя поля версии схемы в манифесте.</summary>
    internal const string SchemaVersionField = "schemaVersion";

    // ---- manifest.json ----

    public static byte[] WriteManifest(CacheManifest manifest) => CacheJson.Serialize(writer =>
    {
        writer.WriteNumber(SchemaVersionField, CacheManifest.CurrentSchemaVersion);
        writer.WriteString("createdAt", manifest.CreatedAt);
        writer.WriteString("sourcePriority", manifest.SourcePriority.ToString());
        writer.WriteStartArray("sources");
        foreach (var entry in manifest.Sources)
        {
            writer.WriteStartObject();
            writer.WriteString("name", entry.Source.Name);
            writer.WriteString("url", UrlText(entry.Source.Url));
            writer.WriteNumber("priority", entry.Priority);
            writer.WriteBoolean("authenticated", entry.Authenticated);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    });

    /// <summary>Читает только версию схемы манифеста, не интерпретируя остальные поля.</summary>
    public static ManifestProbe ProbeManifest(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64,
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ManifestProbe(IsJson: false, SchemaVersion: null);
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name == SchemaVersionField)
                {
                    return new ManifestProbe(
                        IsJson: true,
                        SchemaVersion: property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var version)
                            ? version
                            : null);
                }
            }

            return new ManifestProbe(IsJson: true, SchemaVersion: null);
        }
        catch (JsonException)
        {
            return new ManifestProbe(IsJson: false, SchemaVersion: null);
        }
    }

    public static CacheManifest ReadManifest(ReadOnlyMemory<byte> bytes) => CacheJson.ReadObject(bytes, root =>
    {
        // Версия схемы проверена до этой функции; здесь она только сверяется ещё раз.
        var version = root.RequireInt32(SchemaVersionField);
        if (version != CacheManifest.CurrentSchemaVersion)
        {
            throw new CacheRecordFormatException($"версия схемы {version} не поддерживается");
        }

        var createdAt = root.RequireDateTimeOffset("createdAt");
        var priority = root.RequireEnum<SourcePriorityPolicy>("sourcePriority");
        var sources = new List<CacheSourceEntry>();
        foreach (var element in root.RequireArray("sources").EnumerateArray())
        {
            var item = CacheJson.Object(element);
            var name = item.RequireString("name");
            var url = item.RequireString("url");
            var sourcePriority = item.RequireInt32("priority");
            var authenticated = item.RequireBoolean("authenticated");
            item.Seal();
            sources.Add(new CacheSourceEntry(Source(name, url), sourcePriority, authenticated));
        }

        root.Seal();
        return Guard(() => new CacheManifest(createdAt, priority, sources));
    });

    // ---- sources/<sourceKey>.json ----

    public static byte[] WriteSourceState(PackageSource source, SourceState state, DateTimeOffset checkedAt) =>
        CacheJson.Serialize(writer =>
        {
            writer.WriteString("name", source.Name);
            writer.WriteString("url", UrlText(source.Url));
            writer.WriteString("state", state is SourceState.Unavailable ? "Unavailable" : "Available");
            if (state is SourceState.Unavailable unavailable)
            {
                writer.WriteString("reason", unavailable.Reason.ToString());
                writer.WriteString("detail", unavailable.Detail);
            }
            else
            {
                writer.WriteNull("reason");
                writer.WriteNull("detail");
            }

            writer.WriteString("checkedAt", checkedAt);
        });

    public static SourceStateRecord ReadSourceState(ReadOnlyMemory<byte> bytes) => CacheJson.ReadObject(bytes, root =>
    {
        var name = root.RequireString("name");
        var url = root.RequireString("url");
        var stateName = root.RequireString("state");
        var reason = root.OptionalString("reason");
        var detail = root.OptionalString("detail");
        var checkedAt = root.RequireDateTimeOffset("checkedAt");
        root.Seal();

        var state = stateName switch
        {
            "Available" when reason is null && detail is null => SourceState.IsAvailable(),
            "Unavailable" when reason is not null =>
                Guard(() => SourceState.IsUnavailable(EnumName<MetadataUnavailableReason>(reason), detail)),
            _ => throw new CacheRecordFormatException(
                $"поле «state»: ожидается \"Available\" без reason и detail либо \"Unavailable\" с reason, получено «{stateName}»"),
        };

        return new SourceStateRecord(name, Source(name, url).Url, state, checkedAt);
    });

    // ---- packages/<sourceKey>/<idKey>/index.json ----

    public static byte[] WriteVersionIndex(PackageVersionIndex index) => CacheJson.Serialize(writer =>
    {
        writer.WriteString("id", index.Id.Value);
        writer.WriteString("source", index.Source.Name);
        writer.WriteStartArray("versions");
        foreach (var version in index.Versions)
        {
            writer.WriteStringValue(version.ToNormalizedString());
        }

        writer.WriteEndArray();
        writer.WriteString("completeness", index.Completeness.Status.ToString());
        var reason = index.Completeness.Reason;
        if (reason is { } incomplete)
        {
            writer.WriteString("reason", incomplete.ToString());
        }
        else
        {
            writer.WriteNull("reason");
        }

        writer.WriteString("detail", index.Completeness.Detail);
        writer.WriteString("updatedAt", index.UpdatedAt);
    });

    public static VersionIndexRecord ReadVersionIndex(ReadOnlyMemory<byte> bytes) => CacheJson.ReadObject(bytes, root =>
    {
        var id = Guard(() => PackageId.Create(root.RequireString("id")));
        var sourceName = SourceName(root.RequireString("source"));
        var versions = new List<PackageVersion>();
        var seen = new HashSet<PackageVersion>();
        foreach (var element in root.RequireArray("versions").EnumerateArray())
        {
            var version = Guard(() => PackageVersion.Parse(CacheJson.String(element)));
            if (!seen.Add(version))
            {
                throw new CacheRecordFormatException($"поле «versions»: версия «{version}» встречается более одного раза");
            }

            versions.Add(version);
        }

        var completenessName = root.RequireString("completeness");
        var reason = root.OptionalString("reason");
        var detail = root.OptionalString("detail");
        var updatedAt = root.RequireDateTimeOffset("updatedAt");
        root.Seal();

        Completeness completeness = completenessName switch
        {
            "Complete" when reason is null && detail is null => Completeness.Complete,
            "Incomplete" when reason is not null => Guard(() => Completeness.Incomplete(EnumName<MetadataUnavailableReason>(reason), detail)),
            _ => throw new CacheRecordFormatException(
                $"поле «completeness»: ожидается \"Complete\" без reason и detail либо \"Incomplete\" с reason, получено «{completenessName}»"),
        };

        return new VersionIndexRecord(id, sourceName, versions, completeness, updatedAt);
    });

    // ---- packages/<sourceKey>/<idKey>/<versionKey>.json ----

    public static byte[] WriteVersionMetadata(PackageVersionMetadata metadata) => CacheJson.Serialize(writer =>
    {
        writer.WriteString("id", metadata.Identity.Id.Value);
        writer.WriteString("version", metadata.Identity.Version.ToNormalizedString());
        writer.WriteString("source", metadata.Identity.Source.Name);
        WriteDependencyGroups(writer, metadata.DependencyGroups);
        WriteAssets(writer, metadata.Assets);
        writer.WriteString("listed", metadata.Listed.ToString());
        writer.WriteString("contentHash", metadata.ContentHash);
        if (metadata.RetrievedAt is { } retrievedAt)
        {
            writer.WriteString("retrievedAt", retrievedAt);
        }
        else
        {
            writer.WriteNull("retrievedAt");
        }
    });

    public static VersionMetadataRecord ReadVersionMetadata(ReadOnlyMemory<byte> bytes) => CacheJson.ReadObject(bytes, root =>
    {
        var id = Guard(() => PackageId.Create(root.RequireString("id")));
        var version = Guard(() => PackageVersion.Parse(root.RequireString("version")));
        var sourceName = SourceName(root.RequireString("source"));
        var groups = ReadDependencyGroups(root.Require("dependencyGroups"));
        var assets = ReadAssets(root.Require("assets"));
        var listed = root.RequireEnum<ListedStatus>("listed");
        var contentHash = root.OptionalString("contentHash");
        var retrievedAt = root.OptionalDateTimeOffset("retrievedAt");
        root.Seal();
        return new VersionMetadataRecord(id, version, sourceName, groups, assets, listed, contentHash, retrievedAt);
    });

    // ---- availability/<accessKey>/<sourceKey>/<idKey>/<versionKey>.json ----

    public static byte[] WriteAvailability(DownloadAvailability availability) => CacheJson.Serialize(writer =>
    {
        writer.WriteString("status", availability.Status.ToString());
        writer.WriteString("reason", availability.Reason.ToString());
        writer.WriteNumber("attempts", availability.Attempts);
        if (availability.HttpStatus is { } httpStatus)
        {
            writer.WriteNumber("httpStatus", httpStatus);
        }
        else
        {
            writer.WriteNull("httpStatus");
        }

        if (availability.CheckedAt is { } checkedAt)
        {
            writer.WriteString("checkedAt", checkedAt);
        }
        else
        {
            writer.WriteNull("checkedAt");
        }

        writer.WriteString("accessContext", availability.AccessContext.Id);
    });

    public static AvailabilityRecord ReadAvailability(ReadOnlyMemory<byte> bytes) => CacheJson.ReadObject(bytes, root =>
    {
        var status = root.RequireEnum<AvailabilityStatus>("status");
        var reason = root.RequireEnum<AvailabilityReason>("reason");
        var attempts = root.RequireInt32("attempts");
        var httpStatus = root.OptionalInt32("httpStatus");
        var checkedAt = root.OptionalDateTimeOffset("checkedAt");
        var accessContext = Guard(() => AccessContext.Create(root.RequireString("accessContext")));
        root.Seal();

        // Согласованность «статус — причина — попытки — время» проверяет фабрика Domain: противоречивая запись повреждена.
        var availability = Guard(() => DownloadAvailability.Create(status, reason, attempts, httpStatus, checkedAt, accessContext));
        return new AvailabilityRecord(availability);
    });

    // ---- Общие части ----

    private static void WriteDependencyGroups(Utf8JsonWriter writer, DependencyGroupSet groups)
    {
        switch (groups)
        {
            case DependencyGroupSet.Known known:
                writer.WriteStartArray("dependencyGroups");
                foreach (var group in known.Groups)
                {
                    writer.WriteStartObject();
                    writer.WriteString("framework", group.FrameworkName);

                    // Строка TFM восстанавливает платформу группы; если это не так (построена вручную), платформа
                    // сохраняется отдельно полным именем.
                    if (!TargetFrameworks.ParseFromFeed(group.FrameworkName).Equals(group.Framework))
                    {
                        writer.WriteString("frameworkFullName", FrameworkText.From(group.Framework));
                    }

                    writer.WriteStartArray("dependencies");
                    foreach (var dependency in group.Dependencies)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", dependency.Id.Value);
                        writer.WriteString("range", dependency.Range.ToString());
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                break;

            case DependencyGroupSet.Unknown unknown:
                writer.WriteStartObject("dependencyGroups");
                writer.WriteStartObject("unknown");
                writer.WriteString("reason", unknown.Reason.ToString());
                writer.WriteString("detail", unknown.Detail);
                writer.WriteEndObject();
                writer.WriteEndObject();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(groups), groups, "Неизвестный набор dependency groups.");
        }
    }

    private static DependencyGroupSet ReadDependencyGroups(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var groups = new List<DependencyGroup>();
                foreach (var item in element.EnumerateArray())
                {
                    var group = CacheJson.Object(item);
                    var frameworkName = group.RequireString("framework");
                    var frameworkFullName = group.OptionalString("frameworkFullName");
                    var framework = Guard(() => TargetFrameworks.ParseFromFeed(frameworkFullName ?? frameworkName));
                    var dependencies = new List<PackageDependency>();
                    foreach (var dependencyElement in group.RequireArray("dependencies").EnumerateArray())
                    {
                        var dependency = CacheJson.Object(dependencyElement);
                        var id = Guard(() => PackageId.Create(dependency.RequireString("id")));
                        var range = Guard(() => PackageVersionRange.Parse(dependency.RequireString("range")));
                        dependency.Seal();
                        dependencies.Add(new PackageDependency(id, range, framework));
                    }

                    group.Seal();
                    groups.Add(Guard(() => new DependencyGroup(framework, dependencies, frameworkName)));
                }

                return Guard(() => DependencyGroupSet.FromGroups(groups));
            }

            case JsonValueKind.Object:
            {
                var unknown = CacheJson.Object(element);
                var reasonObject = unknown.RequireObject("unknown");
                var reason = EnumName<MetadataUnavailableReason>(reasonObject.RequireString("reason"));
                var detail = reasonObject.OptionalString("detail");
                reasonObject.Seal();
                unknown.Seal();
                return Guard(() => new DependencyGroupSet.Unknown(reason, detail));
            }

            default:
                throw new CacheRecordFormatException(
                    $"поле «dependencyGroups»: ожидается массив групп или объект {{\"unknown\": …}}, получено {CacheJson.Describe(element.ValueKind)}");
        }
    }

    private static void WriteAssets(Utf8JsonWriter writer, PackageAssets assets)
    {
        switch (assets)
        {
            case PackageAssets.Known known:
                writer.WriteStartObject("assets");
                writer.WriteStartObject("known");
                foreach (var folder in known.Folders)
                {
                    writer.WriteStartArray(folder.Folder);
                    foreach (var framework in folder.Frameworks)
                    {
                        writer.WriteStringValue(FrameworkText.From(framework));
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                break;

            case PackageAssets.Unknown unknown:
                writer.WriteStartObject("assets");
                writer.WriteStartObject("unknown");
                writer.WriteString("reason", unknown.Reason.ToString());
                writer.WriteString("detail", unknown.Detail);
                writer.WriteEndObject();
                writer.WriteEndObject();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(assets), assets, "Неизвестное состояние assets.");
        }
    }

    private static PackageAssets ReadAssets(JsonElement element)
    {
        var assets = CacheJson.Object(element);
        var known = assets.Take("known");
        var unknownElement = assets.Take("unknown");
        if (known is { } knownElement && unknownElement is null)
        {
            assets.Seal();
            var foldersObject = CacheJson.Object(knownElement);
            var folders = new List<PackageAssetFolder>();
            foreach (var property in knownElement.EnumerateObject())
            {
                _ = foldersObject.Take(property.Name);
                var frameworks = new List<NuGetFramework>();
                if (property.Value.ValueKind != JsonValueKind.Array)
                {
                    throw new CacheRecordFormatException(
                        $"поле «assets.known.{property.Name}»: ожидается массив строк TFM, получено {CacheJson.Describe(property.Value.ValueKind)}");
                }

                foreach (var frameworkElement in property.Value.EnumerateArray())
                {
                    var text = CacheJson.String(frameworkElement);
                    frameworks.Add(Guard(() => TargetFrameworks.ParseFromFeed(text)));
                }

                var folderName = property.Name;
                folders.Add(Guard(() => new PackageAssetFolder(folderName, frameworks)));
            }

            foldersObject.Seal();
            return Guard(() => PackageAssets.FromFolders(folders));
        }

        if (unknownElement is { } unknown && known is null)
        {
            assets.Seal();
            var reasonObject = CacheJson.Object(unknown);
            var reason = EnumName<MetadataUnavailableReason>(reasonObject.RequireString("reason"));
            var detail = reasonObject.OptionalString("detail");
            reasonObject.Seal();
            return Guard(() => new PackageAssets.Unknown(reason, detail));
        }

        throw new CacheRecordFormatException(
            "поле «assets»: ожидается ровно один из объектов \"known\" (папки с TFM) или \"unknown\" (причина)");
    }

    /// <summary>Адрес источника в файле — каноническая запись без query и fragment (модель их уже не пропускает).</summary>
    internal static string UrlText(Uri url) => url.GetLeftPart(UriPartial.Path);

    // Источник из записи. Имя и адрес проверяются здесь, а сообщение о недопустимом адресе не повторяет сам адрес:
    // в адресе могли оказаться учётные данные или токен, и в диагностику они попасть не должны. Недопустимое имя —
    // тоже повреждение записи (а не исключение конструктора Domain наружу): запись с таким именем не роняет ни
    // открытие snapshot'а, ни запись.
    private static PackageSource Source(string name, string url)
    {
        if (!PackageSource.IsValidName(name))
        {
            throw new CacheRecordFormatException(
                "невалидное значение: недопустимое имя источника — пустое, с управляющим символом или с пробелом по краям");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment))
        {
            throw new CacheRecordFormatException(
                $"невалидное значение: недопустимый адрес источника «{name}» — нужен http или https без учётных данных, query и fragment");
        }

        return new PackageSource(name, url);
    }

    /// <summary>Поле <c>source</c> записи — имя источника, допустимое и как ключ кеша: пустое или пробельное имя
    /// повредило бы путь, поэтому это повреждение записи.</summary>
    private static string SourceName(string name)
    {
        if (!PackageSource.IsValidName(name))
        {
            throw new CacheRecordFormatException(
                "невалидное значение: недопустимое имя источника в поле «source» — пустое, с управляющим символом или с пробелом по краям");
        }

        return name;
    }

    /// <summary>Имя члена перечисления в точном регистре.</summary>
    private static TEnum EnumName<TEnum>(string text)
        where TEnum : struct, Enum =>
        System.Enum.TryParse<TEnum>(text, ignoreCase: false, out var value) && System.Enum.IsDefined(value)
            ? value
            : throw new CacheRecordFormatException(
                $"ожидается одно из: {string.Join(", ", System.Enum.GetNames<TEnum>())}, получено «{text}»");

    /// <summary>Ошибка фабрики Domain (невалидное значение) — повреждение записи, а не исключение наружу.</summary>
    private static T Guard<T>(Func<T> factory)
    {
        try
        {
            return factory();
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException)
        {
            throw new CacheRecordFormatException($"невалидное значение: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Строка TFM папки assets: короткое имя, если оно восстанавливает ту же платформу (net8.0, portable45-net45+win8),
    /// иначе полное имя (платформы с суффиксами: net8.0-windows10.0.19041).
    /// </summary>
    internal static class FrameworkText
    {
        public static string From(NuGetFramework framework)
        {
            string full;
            try
            {
                var shortName = framework.GetShortFolderName();
                if (TargetFrameworks.ParseFromFeed(shortName).Equals(framework))
                {
                    return shortName;
                }

                full = framework.DotNetFrameworkName;
            }
            catch (FrameworkException)
            {
                // Portable без профиля: короткого имени нет — остаётся полное.
                full = framework.DotNetFrameworkName;
            }

            if (!TargetFrameworks.ParseFromFeed(full).Equals(framework))
            {
                throw new CacheException($"Платформа «{full}» не сохраняется в кеше: она не восстанавливается ни коротким, ни полным именем.");
            }

            return full;
        }
    }
}
