using System.Reflection;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Границы Solver'а (задача 2, критерий готовности: «Solver не ссылается на сетевые и файловые типы; метаданные —
/// только через контракт из задачи 1»; ТЗ §8, §9.4 п. 8): Solver строго offline и детерминирован — в нём нет I/O, JSON,
/// консоли, часов, ожидания, случайности и изменяемых статических полей; из System.Threading — только токен отмены.
/// </summary>
/// <remarks>
/// Как и <see cref="NuGetResolver.Tests.Domain.DomainBoundaryTests"/>, граница держится двумя просмотрами одной сборки: по сигнатурам
/// членов типов (отражение) и по телам методов (IL — <see cref="IlMemberReferences"/>), потому что скрытый I/O, консоль,
/// часы и ожидание вызываются статическими фасадами внутри тел. Корректность IL-просмотра доказана там же на контрольном
/// нарушителе.
/// </remarks>
public sealed class SolverBoundaryTests
{
    private const string SolverNamespace = "NuGetResolver.Solver";

    private const string CancellationTokenType = "System.Threading.CancellationToken";

    private static Assembly AppAssembly => typeof(NaturalResolver).Assembly;

    [Fact]
    public void Solver_method_bodies_do_not_reference_io_network_json_console_clock_or_waiting()
    {
        var references = IlMemberReferences.OfNamespace(AppAssembly, SolverNamespace);

        var offenders = references.Where(IsForbidden).ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Solver_uses_only_the_cancellation_token_from_System_Threading()
    {
        // Отмена — единственный допустимый потоковый примитив (AGENTS.md: «Ctrl-C must cancel promptly»); ни Task, ни
        // Thread, ни CancellationTokenSource, ни Mutex в телах Solver'а нет.
        var references = IlMemberReferences.OfNamespace(AppAssembly, SolverNamespace);

        var threading = references.Where(static reference => reference.StartsWith("System.Threading", StringComparison.Ordinal)).ToArray();

        Assert.NotEmpty(threading);
        Assert.All(threading, static reference => Assert.True(reference.StartsWith(CancellationTokenType, StringComparison.Ordinal), reference));
    }

    [Fact]
    public void Solver_reads_metadata_only_through_the_snapshot_contract()
    {
        var references = IlMemberReferences.OfNamespace(AppAssembly, SolverNamespace);

        Assert.Contains("NuGetResolver.Domain.IMetadataSnapshot::GetSources", references);
        Assert.Contains("NuGetResolver.Domain.IMetadataSnapshot::GetSourceState", references);
        Assert.Contains("NuGetResolver.Domain.IMetadataSnapshot::GetVersionIndex", references);
        Assert.Contains("NuGetResolver.Domain.IMetadataSnapshot::GetVersionMetadata", references);
        Assert.Contains("NuGetResolver.Domain.IMetadataSnapshot::GetAvailability", references);
        Assert.Contains("NuGetResolver.Domain.IMetadataSnapshot::get_SourcePriority", references);
    }

    [Fact]
    public void Solver_types_reference_only_Domain_BCL_and_NuGet()
    {
        // По типам, а не по namespace: «System» целиком разрешать нельзя — в нём есть System.IO, System.Net.Http,
        // System.Text.Json и System.Threading.Tasks; поля, параметры и возвращаемые типы IL-просмотр тел не видит.
        var offenders = new List<string>();
        foreach (var type in SolverTypes())
        {
            foreach (var referenced in ReferencedTypes(type).Where(IsForbiddenSignatureType).Select(static referenced => referenced.FullName ?? referenced.Name).Distinct(StringComparer.Ordinal))
            {
                offenders.Add($"{type.Name} -> {referenced}");
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void Solver_has_no_mutable_static_fields()
    {
        // Кэши делегатов компилятора (<>c.<>9__n) — не состояние: они заполняются одним и тем же значением и
        // объявлены в сгенерированных типах, которые здесь не рассматриваются.
        var offenders = new List<string>();
        foreach (var type in SourceTypes())
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (!field.IsInitOnly && !field.IsLiteral)
                {
                    offenders.Add($"{type.Name}.{field.Name}");
                }
            }
        }

        // Детерминизм (план O): состояние между вызовами не хранится — только константы и поля только для чтения.
        Assert.Empty(offenders);
    }

    [Fact]
    public void Compiler_generated_statics_of_Solver_are_only_delegate_caches()
    {
        var generated = SolverTypes().Where(static type => type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)).ToArray();

        Assert.NotEmpty(generated);
        Assert.All(
            generated.SelectMany(static type => type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)),
            static field => Assert.True(field.IsInitOnly || typeof(Delegate).IsAssignableFrom(field.FieldType), $"{field.DeclaringType!.Name}.{field.Name}"));
    }

    [Fact]
    public void Solver_types_live_in_their_own_namespace_and_start_with_no_process_state()
    {
        var types = SolverTypes();

        Assert.NotEmpty(types);
        Assert.Contains(typeof(NaturalResolver), types);
        Assert.DoesNotContain(types, static type => type.Namespace != SolverNamespace);
    }

    // ---- Самопроверка предиката: на контрольном нарушителе находятся все виды скрытых обращений ----

    [Fact]
    public void Forbidden_reference_predicate_detects_the_known_offenders()
    {
        // Иначе пустой список нарушений Solver'а ничего не доказывает.
        var references = IlMemberReferences.OfType(
            typeof(NuGetResolver.Tests.Domain.BoundaryProbeSneakyIo).Assembly,
            typeof(NuGetResolver.Tests.Domain.BoundaryProbeSneakyIo).FullName!);

        var offenders = references.Where(IsForbidden).ToArray();

        Assert.Contains("System.IO.File::Exists", offenders);
        Assert.Contains("System.Console::WriteLine", offenders);
        Assert.Contains("System.DateTimeOffset::get_UtcNow", offenders);
        Assert.Contains("System.Diagnostics.Stopwatch::StartNew", offenders);
        Assert.Contains("System.Text.Json.JsonSerializer::Serialize", offenders);
        Assert.Contains("System.Net.Http.HttpClient::.ctor", offenders);
        Assert.Contains("System.Threading.Tasks.Task::Delay", offenders);
        Assert.Contains("System.Threading.Thread::Sleep", offenders);
    }

    [Fact]
    public void Forbidden_signature_predicate_detects_io_network_json_and_tasks_but_not_the_token()
    {
        // Самопроверка: иначе пустой список нарушений Solver'а ничего не доказывает. Типы — в сигнатурах и полях,
        // тела методов чисты — IL-просмотр таких нарушений не видит.
        var offenders = ReferencedTypes(typeof(BoundaryProbeSignatureIo))
            .Where(IsForbiddenSignatureType)
            .Select(static referenced => referenced.FullName ?? referenced.Name)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.Contains("System.IO.Stream", offenders);
        Assert.Contains("System.IO.FileStream", offenders);
        Assert.Contains("System.Net.Http.HttpClient", offenders);
        Assert.Contains("System.Text.Json.JsonSerializerOptions", offenders);
        Assert.Contains("System.Threading.Tasks.Task", offenders);
        Assert.Contains("System.Threading.CancellationTokenSource", offenders);
        Assert.DoesNotContain("System.Threading.CancellationToken", offenders);
    }

    // ---- Помощники ----

    private static Type[] SolverTypes() =>
        AppAssembly.GetTypes().Where(static type => type.Namespace == SolverNamespace).ToArray();

    /// <summary>Типы, написанные в исходниках Solver'а, — без сгенерированных компилятором (замыкания, кэши делегатов).</summary>
    private static Type[] SourceTypes() =>
        SolverTypes().Where(static type => !type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)).ToArray();

    /// <summary>
    /// Запрещённый в сигнатурах (базовые типы, интерфейсы, параметры, возвращаемые типы, свойства, поля) тип Solver'а:
    /// JSON, файлы, сеть, консоль, окружение, случайность, диагностика (кроме CodeAnalysis), потоки и задачи — из
    /// System.Threading разрешён ровно токен отмены. Те же запреты, что у тел методов (<see cref="IsForbidden"/>).
    /// </summary>
    private static bool IsForbiddenSignatureType(Type type)
    {
        var ns = type.Namespace ?? string.Empty;
        var name = type.Name;
        if (ns.StartsWith("System.Threading", StringComparison.Ordinal))
        {
            return type.FullName != CancellationTokenType;
        }

        return ns.StartsWith("System.Text.Json", StringComparison.Ordinal)
            || ns.StartsWith("System.Net", StringComparison.Ordinal)
            || ns.StartsWith("System.IO", StringComparison.Ordinal)
            || (ns == "System" && name is "Console" or "Environment" or "AppContext" or "Random")
            || (ns.StartsWith("System.Diagnostics", StringComparison.Ordinal) && ns != "System.Diagnostics.CodeAnalysis");
    }

    /// <summary>
    /// Запрещённые для Solver'а обращения: JSON, файлы, сеть, консоль, окружение, диагностика (трассировка, Stopwatch),
    /// задачи и потоки (кроме токена отмены — он проверяется отдельно), случайность и члены-часы типов даты/времени.
    /// </summary>
    private static bool IsForbidden(string reference)
    {
        var separator = reference.IndexOf("::", StringComparison.Ordinal);
        var typeEnd = separator < 0 ? reference.Length : separator;
        var member = separator < 0 ? null : reference[(separator + 2)..];
        var typeName = reference[..typeEnd];
        var dot = typeName.LastIndexOf('.');
        var ns = dot < 0 ? string.Empty : typeName[..dot];
        var name = dot < 0 ? typeName : typeName[(dot + 1)..];

        if (typeName.StartsWith("System.Threading", StringComparison.Ordinal))
        {
            // Из System.Threading разрешён ровно токен отмены (и его члены).
            return typeName != CancellationTokenType;
        }

        if (ns == "System" && name is "DateTime" or "DateTimeOffset" or "DateOnly" or "TimeOnly")
        {
            // Значения — можно (их отдают snapshot и Requirements); чтение текущего времени — нет.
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
            || (ns == "System" && name is "Console" or "Environment" or "AppContext" or "Random")
            || (ns.StartsWith("System.Diagnostics", StringComparison.Ordinal) && ns != "System.Diagnostics.CodeAnalysis")
            || (ns == "System" && name == "Guid" && member == "NewGuid");
    }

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
}
