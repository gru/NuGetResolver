using System.Reflection;
using NuGetResolver.Domain;
using NuGetResolver.Tests.Domain;
using Xunit;

namespace NuGetResolver.Tests.Commands;

/// <summary>
/// Границы CLI (задача 7; ТЗ §8, §12: «resolve без --refresh никогда не обращается к feeds»): в <c>Commands</c> нет
/// ни <see cref="HttpClient"/> (транспорт один — <c>HttpClientTransport</c> слоя данных), ни сертификатных callback'ов;
/// настоящий транспорт создаёт только <see cref="RunnerEnvironment"/> по умолчанию, о транспорте его спрашивает
/// только фаза сбора <c>CollectCommand</c> — пути <c>resolve --offline</c> и <c>cache verify</c> не касаются сети
/// структурно, а не только поведением (T20).
/// </summary>
public sealed class CommandsBoundaryTests
{
    private const string Commands = "NuGetResolver.Commands";

    private static Assembly App => typeof(PackageId).Assembly;

    private static Dictionary<string, IReadOnlyList<string>> ReferencesByType() =>
        App.GetTypes()
            .Where(type => type.Namespace == Commands && !type.IsNested)
            .Select(type => type.FullName!)
            .ToDictionary(name => name, name => IlMemberReferences.OfType(App, name), StringComparer.Ordinal);

    [Fact]
    public void The_cli_never_touches_http_or_certificate_validation_directly()
    {
        var references = IlMemberReferences.OfNamespace(App, Commands);

        Assert.NotEmpty(references);
        Assert.DoesNotContain(references, static reference => reference.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.StartsWith("System.Net.Http.SocketsHttpHandler", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.StartsWith("System.Net.WebRequest", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.StartsWith("System.Net.WebClient", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("CertificateValidationCallback", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("DangerousAcceptAnyServerCertificateValidator", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_default_environment_creates_the_http_transport()
    {
        var byType = ReferencesByType();

        Assert.Contains("NuGetResolver.Collector.HttpClientTransport::.ctor", byType[Commands + ".RunnerEnvironment"]);
        Assert.All(
            byType.Where(static pair => pair.Key != Commands + ".RunnerEnvironment"),
            static pair => Assert.DoesNotContain("NuGetResolver.Collector.HttpClientTransport", pair.Value));
    }

    [Fact]
    public void Only_the_collect_phase_asks_the_environment_for_a_transport()
    {
        var byType = ReferencesByType();
        var factory = Commands + ".RunnerEnvironment::get_CreateTransport";

        Assert.Contains(factory, byType[Commands + ".CollectCommand"]);
        Assert.All(
            byType.Where(static pair => pair.Key != Commands + ".CollectCommand"),
            pair => Assert.DoesNotContain(factory, pair.Value));
    }

    [Fact]
    public void The_offline_paths_create_no_transport_and_send_nothing()
    {
        var byType = ReferencesByType();

        foreach (var name in new[] { Commands + ".Runner", Commands + ".ResolveCommand", Commands + ".CacheVerifyCommand" })
        {
            Assert.DoesNotContain(byType[name], static reference =>
                reference.Contains("CreateTransport", StringComparison.Ordinal)
                || reference.Contains("HttpClientTransport", StringComparison.Ordinal)
                || reference.Contains("ITransport", StringComparison.Ordinal));
        }

        Assert.Contains("NuGetResolver.Storage.CacheStore::OpenSnapshot", byType[Commands + ".ResolveCommand"]);
        Assert.Contains("NuGetResolver.Solver.SearchResolver::Search", byType[Commands + ".ResolveCommand"]);
        Assert.Contains("NuGetResolver.Collector.Collector::Collect", byType[Commands + ".CollectCommand"]);
    }

    [Fact]
    public void The_entry_point_only_wires_the_cancellation_and_calls_the_runner()
    {
        var references = IlMemberReferences.OfType(App, "NuGetResolver.Program");

        Assert.Contains(Commands + ".Runner::Run", references);
        Assert.Contains("System.Console::add_CancelKeyPress", references);
        Assert.DoesNotContain(references, static reference => reference.StartsWith("System.IO.File::", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("ITransport", StringComparison.Ordinal));
    }
}
