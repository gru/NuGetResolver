using System.Diagnostics;
using System.Text;
using NuGetResolver.Collector;
using NuGetResolver.Commands;
using NuGetResolver.Tests.Collector;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;

namespace NuGetResolver.Tests.Commands;

/// <summary>Итог одной команды, выполненной в процессе: код выхода и содержимое stdout и stderr.</summary>
internal sealed record CliResult(int Code, string Out, string Err);

/// <summary>
/// Прогон команд CLI в процессе (задача 7: команды тестируются через <see cref="Runner.Run"/>, без консоли и сети):
/// stdout и stderr — в памяти, транспорт, часы, ожидание, часы предела времени и переменные окружения — подставки
/// задачи 4, файлы — во временном каталоге тестов кеша.
/// </summary>
internal sealed class CliHarness : IDisposable
{
    public CliHarness(ITransport? transport = null)
    {
        Directory = new CacheTestDirectory();
        Transport = transport;
    }

    /// <summary>Временный каталог: кеш, файлы требований и результаты.</summary>
    public CacheTestDirectory Directory { get; }

    /// <summary>Транспорт, который вернёт фабрика: имитация feed или пустой <see cref="FakeTransport"/>.</summary>
    public ITransport? Transport { get; set; }

    /// <summary>Исключение фабрики транспорта вместо транспорта — путь, на котором транспорт не нужен, не вызовет её.</summary>
    public Exception? TransportFailure { get; set; }

    /// <summary>Часы предела времени поиска; по умолчанию — настоящие, как в команде.</summary>
    public Func<Func<TimeSpan>> CreateElapsedClock { get; set; } = RealElapsedClock;

    /// <summary>Сколько раз команды попросили создать транспорт.</summary>
    public int FactoryCalls => _requestTimeouts.Count;

    /// <summary>Таймауты, с которыми фабрика создавала транспорт, — по одному на вызов.</summary>
    public IReadOnlyList<TimeSpan> RequestTimeouts => _requestTimeouts;

    /// <summary>Часы «сейчас» для кеша и HTTP-дат.</summary>
    public FakeClock Clock { get; } = new(CollectorScenario.Started);

    /// <summary>Ожидание повторов: настоящего времени нет.</summary>
    public FakeDelay Delay { get; } = new();

    /// <summary>«Переменные окружения» процесса.</summary>
    public Dictionary<string, string?> Variables { get; } = new(StringComparer.Ordinal);

    /// <summary>Каталог кеша команды.</summary>
    public string CachePath => Directory.CacheRoot;

    /// <summary>Корень временного каталога теста.</summary>
    public string TestRoot => Directory.TestRoot;

    /// <summary>Файл результата рядом с требованиями.</summary>
    public string PropsPath => Path.Combine(Directory.TestRoot, "Directory.Packages.props");

    /// <summary>Путь отчёта в ещё не существующем каталоге — команда создаёт его сама.</summary>
    public string ReportPath => Path.Combine(Directory.TestRoot, "report", "nuget-resolver-report.json");

    private readonly List<TimeSpan> _requestTimeouts = [];

    private static Func<TimeSpan> RealElapsedClock()
    {
        var stopwatch = Stopwatch.StartNew();
        return () => stopwatch.Elapsed;
    }

    /// <summary>Окружение команды над подставками.</summary>
    public RunnerEnvironment Environment => new()
    {
        CreateTransport = timeout =>
        {
            _requestTimeouts.Add(timeout);
            return TransportFailure is { } failure
                ? throw failure
                : Transport ?? throw new InvalidOperationException("Тест не задал транспорт: этот путь команды не должен просить транспорт.");
        },
        Now = Clock.Read,
        Delay = Delay.Wait,
        CreateElapsedClock = CreateElapsedClock,
        GetEnvironmentVariable = name => Variables.TryGetValue(name, out var value) ? value : null,
    };

    /// <summary>Пишет файл требований в каталог теста и возвращает его полный путь.</summary>
    public string Requirements(string json, string fileName = "requirements.json")
    {
        var path = Path.Combine(Directory.TestRoot, fileName);
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>Выполняет команду без отмены.</summary>
    public Task<CliResult> RunAsync(params string[] args) => RunAsync(args, CancellationToken.None);

    /// <summary>Выполняет команду; исключение наружу не выходит — код выхода возвращается.</summary>
    public async Task<CliResult> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await Runner.Run(args, cancellationToken, output, error, Environment);
        return new CliResult(code, output.ToString(), error.ToString());
    }

    public void Dispose() => Directory.Dispose();
}

/// <summary>Транспорт, который сдвигает часы перед каждым запросом, — так проверяются пределы по времени без ожидания.</summary>
internal sealed class AdvancingTransport(ITransport inner, FakeClock clock, TimeSpan step) : ITransport
{
    /// <summary>Сколько запросов прошло.</summary>
    public int Requests { get; private set; }

    public Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        clock.Now = clock.Now.Add(step);
        Requests++;
        return inner.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Сценарий ТЗ §13 T35 на уровне CLI: два закрытых feeds (feed-a, feed-b), публичный nuget.org и одна пара
/// учётных данных. A (feed-a) зависит от B (feed-b); корни A и C (публичный).
/// </summary>
internal static class ClosedFeeds
{
    /// <summary>Адрес постороннего хоста для сценария redirect — туда заголовок уходить не должен.</summary>
    public const string Foreign = "https://foreign.example/download/a/1.0.0/a.1.0.0.nupkg";

    /// <summary>Требования сценария.</summary>
    public const string RequirementsJson = """{"targetFramework":"net8.0","packages":{"A":"[1.0.0]","C":"[1.0.0]"}}""";

    /// <summary>Опции команды: те же источники в том же порядке, закрытые помечены <c>--auth</c>.</summary>
    public const string SourceArguments =
        "--source feed-a=https://feed-a.example/v3/index.json"
        + " --source feed-b=https://feed-b.example/v3/index.json"
        + " --source nuget.org=https://api.nuget.org/v3/index.json"
        + " --auth feed-a --auth feed-b";

    /// <summary>Те же опции — по одному аргументу командной строки, как их разбирал бы парсер.</summary>
    public static string[] SourceOptions => SourceArguments.Split(' ');

    /// <summary>Имитация трёх feeds; оба закрытого отвечают 401 без заголовка.</summary>
    public static FakeV3Feed Create()
    {
        var repository = new SnapshotBuilder("net8.0")
            .Source("feed-a", "https://feed-a.example/v3/index.json")
            .Source("feed-b", "https://feed-b.example/v3/index.json")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", package => package.From("feed-a", block => block.Version("1.0.0", version => version.DependsOn("B", "[1.0.0,)"))))
            .Package("B", package => package.From("feed-b", block => block.Version("1.0.0")))
            .Package("C", package => package.From(FixtureDefaults.NuGetOrg, block => block.Version("1.0.0")))
            .BuildRepository();
        var feed = new FakeV3Feed(repository);
        feed.RequireAuthentication("feed-a");
        feed.RequireAuthentication("feed-b");
        return feed;
    }
}
