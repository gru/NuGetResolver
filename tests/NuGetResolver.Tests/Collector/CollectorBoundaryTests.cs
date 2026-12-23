using System.Reflection;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Границы слоя данных (ТЗ §8: «Collector и Solver независимы»; задача 4, решение 8: «Snapshot никогда не ходит в
/// сеть»): запросы делает только Collector и только через <see cref="ITransport"/>; файлы он пишет и читает только
/// через Storage; Solver и Storage не знают ни о транспорте, ни о HTTP. Тела методов просматриваются по IL тем же
/// способом, что и в граничных тестах Domain и Solver.
/// </summary>
public sealed class CollectorBoundaryTests
{
    private static Assembly App => typeof(PackageId).Assembly;

    private static readonly string[] NetworkTypes =
    [
        "System.Net.Http.HttpClient",
        "System.Net.Http.SocketsHttpHandler",
        "System.Net.Http.HttpRequestMessage",
        "System.Net.Http.HttpResponseMessage",
        "System.Net.WebRequest",
        "System.Net.WebClient",
    ];

    [Theory]
    [InlineData("NuGetResolver.Domain")]
    [InlineData("NuGetResolver.Solver")]
    [InlineData("NuGetResolver.Storage")]
    public void The_offline_layers_never_touch_the_transport_http_or_the_collector(string layer)
    {
        var references = IlMemberReferences.OfNamespace(App, layer);

        Assert.NotEmpty(references);
        Assert.DoesNotContain(references, static reference => reference.StartsWith("NuGetResolver.Collector", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("System.Net", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("ITransport", StringComparison.Ordinal));
    }

    [Fact]
    public void The_collector_goes_to_the_network_only_through_the_transport_and_to_the_cache_only_through_storage()
    {
        // Входная точка, запуск, учётный транспорт и пометка вида запроса — со вложенными (сгенерированными) типами.
        var orchestration = new[]
        {
            "NuGetResolver.Collector.Collector",
            "NuGetResolver.Collector.CollectRun",
            "NuGetResolver.Collector.MeteredTransport",
            "NuGetResolver.Collector.RequestKind",
        }.SelectMany(name => IlMemberReferences.OfType(App, name)).ToArray();

        Assert.Contains("NuGetResolver.Collector.ITransport::SendAsync", orchestration);
        Assert.Contains("NuGetResolver.Storage.CacheStore::OpenSnapshot", orchestration);
        Assert.Contains("NuGetResolver.Storage.CacheWriter::Open", orchestration);
        Assert.Contains("NuGetResolver.Solver.SearchResolver::Search", orchestration);
        Assert.Contains("NuGetResolver.Solver.ApplicableGroupSelector::Select", orchestration);
        Assert.DoesNotContain(orchestration, static reference => NetworkTypes.Any(networkType => reference.StartsWith(networkType, StringComparison.Ordinal)));

        // Ни собственного файлового I/O, ни чтения манифеста мимо Storage: всё запись и чтение кеша — через CacheWriter
        // и CacheStore.
        Assert.DoesNotContain(orchestration, static reference =>
            reference.StartsWith("System.IO.File::", StringComparison.Ordinal)
            || reference.StartsWith("System.IO.Directory::", StringComparison.Ordinal)
            || reference.StartsWith("System.IO.FileSystemInfo", StringComparison.Ordinal));
    }

    [Fact]
    public void The_certificate_validation_is_untouched_by_the_orchestration_too()
    {
        var orchestration = IlMemberReferences.OfType(App, "NuGetResolver.Collector.Collector");

        Assert.DoesNotContain(orchestration, static reference => reference.Contains("CertificateValidationCallback", StringComparison.Ordinal));
        Assert.DoesNotContain(orchestration, static reference => reference.Contains("DangerousAcceptAnyServerCertificateValidator", StringComparison.Ordinal));
        Assert.DoesNotContain(orchestration, static reference => reference.Contains("ServerCertificateCustomValidationCallback", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(FileMetadataSnapshot))]
    [InlineData(typeof(SearchResolver))]
    [InlineData(typeof(CacheStore))]
    public void The_offline_entry_points_expose_no_transport_or_http_type_in_their_signatures(Type type)
    {
        var offenders = ReferencedTypes(type)
            .Where(referenced => referenced.FullName!.StartsWith("System.Net", StringComparison.Ordinal)
                || referenced.FullName.StartsWith("NuGetResolver.Collector", StringComparison.Ordinal))
            .Select(static referenced => referenced.FullName!)
            .ToArray();

        Assert.Empty(offenders);
    }

    // Типы сигнатур членов: базовые типы, параметры, возвращаемые типы, свойства и поля — с аргументами generic-типов.
    private static IEnumerable<Type> ReferencedTypes(Type type)
    {
        var seen = new HashSet<Type>();
        var pending = new Stack<Type>();
        pending.Push(type);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            yield return current;
            if (current.IsGenericType)
            {
                foreach (var argument in current.GetGenericArguments())
                {
                    pending.Push(argument);
                }
            }

            if (current.IsArray)
            {
                pending.Push(current.GetElementType()!);
            }

            foreach (var member in current == type ? type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly) : [])
            {
                switch (member)
                {
                    case ConstructorInfo constructor:
                        foreach (var parameter in constructor.GetParameters())
                        {
                            pending.Push(parameter.ParameterType);
                        }

                        break;
                    case MethodInfo method:
                        foreach (var parameter in method.GetParameters())
                        {
                            pending.Push(parameter.ParameterType);
                        }

                        pending.Push(method.ReturnType);
                        break;
                    case PropertyInfo property:
                        pending.Push(property.PropertyType);
                        break;
                    case FieldInfo field:
                        pending.Push(field.FieldType);
                        break;
                }
            }
        }
    }
}
