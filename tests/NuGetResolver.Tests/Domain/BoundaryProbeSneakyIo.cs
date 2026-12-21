using System.Diagnostics;

namespace NuGetResolver.Tests.Domain;

// Контрольный «нарушитель» границ для DomainBoundaryTests: сигнатуры чистые, все запрещённые обращения спрятаны
// в телах методов. IL-просмотр находит его по имени типа — как типы приложения по namespace. Ни один метод
// никогда не вызывается: тесты только читают IL.
internal static class BoundaryProbeSneakyIo
{
    internal static bool SneakyIo()
        => File.Exists(Path.Combine(Environment.CurrentDirectory, "x"));

    internal static void SneakyConsoleAndClock()
    {
        Console.WriteLine(DateTimeOffset.UtcNow);
        _ = DateTime.Now;
    }

    internal static void SneakyWaiting()
    {
        Task.Delay(1000);
        Thread.Sleep(1);
    }

    internal static void SneakyDiagnostics()
    {
        Stopwatch.StartNew();
        Trace.WriteLine("x");
    }

    internal static long SneakyLocals()
    {
        FileStream? stream = null;
        StreamReader? reader = null;
        _ = new List<FileStream>();
        stream?.Dispose();
        reader?.ReadToEnd();
        return stream is null ? 0 : 1;
    }

    internal static void SneakyJsonAndNetwork()
    {
        System.Text.Json.JsonSerializer.Serialize(1);
        _ = new System.Net.Http.HttpClient();
    }
}
