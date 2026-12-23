using System.Reflection;
using NuGet.Frameworks;
using NuGet.Versioning;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Границы доменной модели (задача 1, критерий готовности: «Domain не ссылается на JSON, файлы и сеть») и
/// компилируемость контракта чтения поверх in-memory данных.
/// </summary>
/// <remarks>
/// Граница Domain держится двумя просмотрами одной сборки: по сигнатурам членов типов (отражение) и по телам
/// методов (IL — <see cref="IlMemberReferences"/>). Второй нужен потому, что скрытый I/O, консоль, часы и ожидание
/// вызываются статическими фасадами внутри тел и в сигнатурах не видны. Корректность IL-просмотра проверяется на
/// контрольном нарушителе — <see cref="BoundaryProbeSneakyIo"/> (тип тестовой сборки в её же namespace
/// <c>NuGetResolver.Tests.Domain</c>; сканер находит его по имени).
/// </remarks>
public sealed class DomainBoundaryTests
{
    private const string DomainNamespace = "NuGetResolver.Domain";

    // Зависимости приложения: только BCL. Исходники NuGet.Versioning и NuGet.Frameworks (ТЗ §8) лежат в Vendored/
    // и компилируются в сборку приложения — пакетных ссылок нет. Всё стороннее — DI-контейнер, Newtonsoft.Json,
    // NuGet.Protocol и т. п. — требует осознанного изменения этого правила.

    [Fact]
    public void Domain_types_do_not_reference_json_or_any_io()
    {
        var offenders = new List<string>();
        foreach (var type in DomainTypes())
        {
            foreach (var referenced in ReferencedTypes(type))
            {
                if (IsForbidden(referenced))
                {
                    offenders.Add($"{type.Name} -> {referenced.FullName}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    // Тела методов: статические фасады (File.Exists, Console.WriteLine, DateTimeOffset.UtcNow, Task.Delay,
    // JsonSerializer.Serialize, Trace.*) не видны по сигнатурам — читается IL всех методов всех типов Domain.
    [Fact]
    public void Domain_method_bodies_do_not_reference_json_io_network_clock_or_environment()
    {
        var references = IlMemberReferences.OfNamespace(typeof(PackageId).Assembly, DomainNamespace);

        var offenders = references.Where(reference => IsForbidden(reference)).ToArray();

        Assert.Empty(offenders);
    }

    // Самопроверка IL-просмотра: на контрольном нарушителе с чистыми сигнатурами находятся все виды скрытых
    // обращений, иначе тест выше ничего не доказывает. Нарушитель — обычный тип тестового проекта в namespace
    // тестов (правило «namespaces follow the folders»), поэтому он и не попадает в проверку типов приложения.
    [Fact]
    public void Il_scan_detects_hidden_io_console_clock_and_waiting_inside_method_bodies()
    {
        var references = IlMemberReferences.OfType(
            typeof(BoundaryProbeSneakyIo).Assembly,
            typeof(BoundaryProbeSneakyIo).FullName!);

        Assert.Contains("System.IO.File::Exists", references);
        Assert.Contains("System.IO.Path::Combine", references);
        Assert.Contains("System.Environment::get_CurrentDirectory", references);
        Assert.Contains("System.Console::WriteLine", references);
        Assert.Contains("System.DateTimeOffset::get_UtcNow", references);
        Assert.Contains("System.DateTime::get_Now", references);
        Assert.Contains("System.Diagnostics.Stopwatch::StartNew", references);
        Assert.Contains("System.Diagnostics.Trace::WriteLine", references);
        Assert.Contains("System.Threading.Tasks.Task::Delay", references);
        Assert.Contains("System.IO.FileStream", references);
        Assert.Contains("System.IO.StreamReader", references);
        Assert.Contains("System.Text.Json.JsonSerializer::Serialize", references);
        Assert.Contains("System.Net.Http.HttpClient::.ctor", references);

        var offenders = references.Where(reference => IsForbidden(reference)).ToArray();

        Assert.Contains("System.IO.File::Exists", offenders);
        Assert.Contains("System.IO.StreamReader", offenders);
        Assert.Contains("System.Console::WriteLine", offenders);
        Assert.Contains("System.DateTimeOffset::get_UtcNow", offenders);
        Assert.Contains("System.Threading.Tasks.Task::Delay", offenders);
        Assert.Contains("System.Text.Json.JsonSerializer::Serialize", offenders);
        Assert.Contains("System.Net.Http.HttpClient::.ctor", offenders);
        Assert.Contains("System.Diagnostics.Trace::WriteLine", offenders);
        Assert.Contains("System.Environment::get_CurrentDirectory", offenders);
    }

    [Fact]
    public void Domain_dependencies_are_only_BCL()
    {
        var assembly = typeof(PackageId).Assembly;

        // System.Text.Json в ссылках сборки не запрещается: сборка у приложения одна (ТЗ §8 — ровно два .csproj),
        // и её законно использует Configuration — единственное место, знающее формат ввода. Границу Domain по JSON
        // держат тесты выше — по типам и телам методов Domain, а не по ссылкам всей сборки.
        var thirdParty = assembly.GetReferencedAssemblies()
            .Where(static reference => !IsBclAssembly(reference.Name!))
            .ToArray();

        Assert.Empty(thirdParty);

        // NuGet.Versioning и NuGet.Frameworks не приходят пакетом: их типы объявлены в самой сборке приложения.
        Assert.Same(assembly, typeof(NuGetVersion).Assembly);
        Assert.Same(assembly, typeof(NuGetFramework).Assembly);
    }

    [Fact]
    public void Metadata_snapshot_contract_can_be_implemented_in_memory_without_any_io()
    {
        var source = new PackageSource("nuget.org", "https://api.nuget.org/v3/index.json");
        var id = PackageId.Create("PackageA");
        var version = PackageVersion.Parse("1.0.0");
        var snapshot = new EmptySnapshot("test", source);

        Assert.Equal("test", snapshot.SnapshotId);
        Assert.Equal([source], snapshot.Sources);
        Assert.Equal(SourcePriorityPolicy.ExplicitPriority, snapshot.SourcePriority);
        Assert.Equal([source], snapshot.GetSources(id));
        Assert.IsType<SourceState.Available>(snapshot.GetSourceState(source));
        Assert.Null(snapshot.GetVersionIndex(source, id));

        var missing = Assert.IsType<PackageVersionMetadataState.Missing>(snapshot.GetVersionMetadata(new(source, id, version)));
        Assert.Equal(MetadataUnavailableReason.NotCollected, missing.Reason);

        var notChecked = snapshot.GetAvailability(new(source, id, version));
        Assert.Equal(AvailabilityStatus.Unknown, notChecked.Status);
        Assert.Equal(AvailabilityReason.NotChecked, notChecked.Reason);
    }

    // Контракт — только чтение над стабильным snapshot: ни одного метода, инициирующего сбор или запись.
    [Fact]
    public void Metadata_snapshot_contract_has_only_reading_members()
    {
        var contract = typeof(IMetadataSnapshot);

        var members = contract.GetProperties()
            .Select(static p => p.Name)
            .Concat(contract.GetMethods().Where(static m => !m.IsSpecialName).Select(static m => m.Name))
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["GetAvailability", "GetSourceState", "GetSources", "GetVersionIndex", "GetVersionMetadata", "SnapshotId", "SourcePriority", "Sources"],
            members);
    }

    private static Type[] DomainTypes() =>
        typeof(PackageId).Assembly.GetTypes()
            .Where(static t => t.Namespace == DomainNamespace)
            .ToArray();

    private static bool IsForbidden(Type type) => IsForbiddenNamespace(type.Namespace ?? string.Empty, type.Name);

    /// <summary>«Namespace.Тип» или «Namespace.Тип::Член» → запрет по namespace либо по члену.</summary>
    private static bool IsForbidden(string reference)
    {
        var separator = reference.IndexOf("::", StringComparison.Ordinal);
        var typeEnd = separator < 0 ? reference.Length : separator;
        var member = separator < 0 ? null : reference[(separator + 2)..];
        var dot = reference.LastIndexOf('.', typeEnd - 1);
        return IsForbiddenNamespace(dot < 0 ? string.Empty : reference[..dot], reference[(dot + 1)..typeEnd], member);
    }

    /// <summary>
    /// Запрещённые для Domain обращения: JSON, файлы, сеть, консоль, диагностика (трассировка, Stopwatch), окружение,
    /// потоки и задачи, а также члены-часы типов даты/времени — сами <see cref="DateTimeOffset"/> и
    /// <see cref="DateTime"/> как значения в модели допустимы. P/Invoke ловится отдельно — по импортам методов.
    /// </summary>
    private static bool IsForbiddenNamespace(string ns, string name, string? member = null)
    {
        if (ns == "System" && name is "DateTime" or "DateTimeOffset" or "DateOnly" or "TimeOnly")
        {
            // Значения — можно; чтение текущего времени — нет (часы приходят извне).
            return member is "get_Now" or "get_UtcNow" or "get_LocalNow" or "get_Today" or "get_UtcToday";
        }

        if (member is not null && member.EndsWith(" (P/Invoke)", StringComparison.Ordinal))
        {
            return true;
        }

        return ns.StartsWith("System.Text.Json", StringComparison.Ordinal)
            || ns.StartsWith("System.Net", StringComparison.Ordinal)
            || ns == "System.IO"
            || ns.StartsWith("System.IO.", StringComparison.Ordinal)
            || (ns == "System" && name is "Console" or "Environment" or "AppContext")
            || (ns.StartsWith("System.Diagnostics", StringComparison.Ordinal) && ns != "System.Diagnostics.CodeAnalysis")
            || ns.StartsWith("System.Threading", StringComparison.Ordinal);
    }

    private static bool IsBclAssembly(string name) =>
        name == "netstandard"
        || name == "mscorlib"
        || name == "Microsoft.CSharp"
        || name == "Microsoft.VisualBasic"
        || name == "System"
        || name.StartsWith("System.", StringComparison.Ordinal);

    private static IEnumerable<Type> ReferencedTypes(Type type)
    {
        foreach (var expanded in Expand(type))
        {
            yield return expanded;
        }

        for (var current = type.BaseType; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (var expanded in Expand(current))
            {
                yield return expanded;
            }
        }

        foreach (var implemented in type.GetInterfaces())
        {
            foreach (var expanded in Expand(implemented))
            {
                yield return expanded;
            }
        }

        const BindingFlags AllDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var constructor in type.GetConstructors(AllDeclared))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                foreach (var expanded in Expand(parameter.ParameterType))
                {
                    yield return expanded;
                }
            }
        }

        foreach (var method in type.GetMethods(AllDeclared))
        {
            if (method.ReturnType != typeof(void))
            {
                foreach (var expanded in Expand(method.ReturnType))
                {
                    yield return expanded;
                }
            }

            foreach (var parameter in method.GetParameters())
            {
                foreach (var expanded in Expand(parameter.ParameterType))
                {
                    yield return expanded;
                }
            }
        }

        foreach (var property in type.GetProperties(AllDeclared))
        {
            foreach (var expanded in Expand(property.PropertyType))
            {
                yield return expanded;
            }
        }

        foreach (var field in type.GetFields(AllDeclared))
        {
            foreach (var expanded in Expand(field.FieldType))
            {
                yield return expanded;
            }
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (var referenced in ReferencedTypes(nested))
            {
                yield return referenced;
            }
        }
    }

    private static IEnumerable<Type> Expand(Type type)
    {
        yield return type;

        if (type.IsArray)
        {
            foreach (var expanded in Expand(type.GetElementType()!))
            {
                yield return expanded;
            }

            yield break;
        }

        if (type.IsByRef || type.IsPointer)
        {
            foreach (var expanded in Expand(type.GetElementType()!))
            {
                yield return expanded;
            }

            yield break;
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var expanded in Expand(argument))
                {
                    yield return expanded;
                }
            }
        }
    }

    /// <summary>Пустой snapshot без данных: показывает минимальную форму контракта для задачи 2.</summary>
    private sealed class EmptySnapshot(string snapshotId, PackageSource source) : IMetadataSnapshot
    {
        public string SnapshotId { get; } = snapshotId;

        public IReadOnlyList<PackageSource> Sources { get; } = [source];

        public SourcePriorityPolicy SourcePriority => SourcePriorityPolicy.ExplicitPriority;

        public IReadOnlyList<PackageSource> GetSources(PackageId id) => Sources;

        public SourceState GetSourceState(PackageSource source) => SourceState.IsAvailable();

        public PackageVersionIndex? GetVersionIndex(PackageSource source, PackageId id) => null;

        public PackageVersionMetadataState GetVersionMetadata(SourcedPackageIdentity identity) =>
            new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected);

        public DownloadAvailability GetAvailability(SourcedPackageIdentity identity) =>
            DownloadAvailability.NotChecked(AccessContext.Anonymous);
    }
}
