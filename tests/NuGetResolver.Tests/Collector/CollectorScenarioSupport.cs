using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Общие данные и помощники тестов этапа 3 (Collector): управляемые часы без jitter, настройки сбора над данным
/// транспортом, чтение кеша и поиск «ни одного секрета» по всем файлам каталога.
/// </summary>
internal static class CollectorScenario
{
    /// <summary>Момент начала сбора в тестах.</summary>
    public static readonly DateTimeOffset Started = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Контекст доступа закрытых feeds.</summary>
    public static readonly AccessContext Alice = CollectorTest.Alice;

    /// <summary>Источник «internal» таким, каким его создаёт билдер репозитория.</summary>
    public static readonly PackageSource Internal = new("internal", "https://feeds.example.com/internal/v3/index.json");

    /// <summary>Источник nuget.org таким, каким его создаёт билдер репозитория.</summary>
    public static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    /// <summary>
    /// Настройки сбора над данным транспортом: часы управляемые, ожидание повторов — без реального ожидания,
    /// jitter зафиксирован на нижней границе (задержки ровно 0,5 от базы), по умолчанию один работник — порядок
    /// запросов детерминирован.
    /// </summary>
    public static CollectorOptions Options(
        string cacheRoot,
        ITransport transport,
        IReadOnlyList<SourceConfig> sources,
        FakeClock? clock = null,
        FakeDelay? delay = null,
        Credentials? credentials = null,
        AccessContext? accessContext = null,
        TimeSpan? availabilityTtl = null,
        int maxParallelism = 1,
        int? maxRounds = null,
        TimeSpan? overallTimeout = null,
        SearchOptions? searchOptions = null,
        int maxAttempts = 3,
        TimeSpan? metadataTtl = null,
        Action<CollectLogEntry>? logSink = null)
    {
        clock ??= new FakeClock(Started);
        return new CollectorOptions(
            cachePath: cacheRoot,
            sources: sources,
            transport: transport,
            credentials: credentials,
            accessContext: accessContext,
            retryPolicy: new RetryPolicy(
                maxAttempts,
                initialDelay: default,
                maxDelay: default,
                maxRetryAfter: default,
                clock.Read,
                static () => 0,
                (delay ?? new FakeDelay()).Wait),
            availabilityTtl: availabilityTtl,
            maxParallelism: maxParallelism,
            overallTimeout: overallTimeout,
            maxRounds: maxRounds ?? CollectorOptions.DefaultMaxRounds,
            now: clock.Read,
            searchOptions: searchOptions,
            metadataTtl: metadataTtl,
            logSink: logSink);
    }

    /// <summary>
    /// Входной точкой сбора: <c>NuGetResolver.Collector.Collector.Collect</c>. Внутри namespace тестов
    /// <c>NuGetResolver.Tests.Collector</c> простое имя <c>Collector</c> читается как этот namespace, поэтому вызов
    /// записан полностью.
    /// </summary>
    public static Task<CollectReport> Collect(Requirements requirements, CollectorOptions options, CancellationToken cancellationToken = default) =>
        NuGetResolver.Collector.Collector.Collect(requirements, options, cancellationToken);

    /// <summary>Источник фикстуры как источник настроек.</summary>
    public static SourceConfig Of(PackageSource source, bool authenticated = false) => new(source.Name, source.Url, authenticated);

    /// <summary>Snapshot кеша с той же политикой, с которой его открывает сбор (и offline-режим).</summary>
    public static FileMetadataSnapshot Open(string cacheRoot, CollectorOptions options) =>
        CacheStore.OpenSnapshot(cacheRoot, options.CreateSnapshotPolicy());

    /// <summary>Поиск по snapshot с TFM и политикой prerelease требований и настройками сбора.</summary>
    public static SearchResult Search(IMetadataSnapshot snapshot, Requirements requirements, CollectorOptions options) =>
        new SearchResolver(snapshot, requirements.TargetFramework, requirements.Prerelease, options.SearchOptions).Search(requirements);

    /// <summary>Все файлы под каталогом: «относительный путь = текст», для утверждений о содержимом кеша.</summary>
    public static IReadOnlyList<string> FileTexts(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/') + "=" + File.ReadAllText(path, System.Text.Encoding.UTF8))
            .Order(StringComparer.Ordinal)];

    /// <summary>Ни один файл каталога кеша не содержит секретов — ни маячков, ни Base64-формы заголовка.</summary>
    public static void AssertNoSecretsInCache(string cacheRoot)
    {
        var files = Directory.GetFiles(cacheRoot, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = Convert.ToHexString(File.ReadAllBytes(file));
            foreach (var secret in new[] { CollectorTest.CanaryUser, CollectorTest.CanaryPassword, CollectorTest.BasicToken })
            {
                // Текст и его UTF-16-запись: секрет не спрятать ни кодировкой, ни регистром hex-дампа.
                Assert.DoesNotContain(secret, File.ReadAllText(file, System.Text.Encoding.UTF8), StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(secret)), text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Convert.ToHexString(System.Text.Encoding.Unicode.GetBytes(secret)), text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>
    /// Транспорт, который видит каждый запрос до передачи внутреннему транспорту: двигает часы, считает
    /// одновременные запросы, задерживает отдельные запросы до отмены.
    /// </summary>
    public sealed class ObserverTransport : ITransport
    {
        private readonly ITransport _inner;
        private readonly Action<HttpRequest> _observe;

        public ObserverTransport(ITransport inner, Action<HttpRequest> observe)
        {
            _inner = inner;
            _observe = observe;
        }

        /// <inheritdoc />
        public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
        {
            _observe(request);
            return await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Транспорт, который задерживает заданные запросы до сигнала теста, не занимая потока: так проверяется отмена
    /// во время зависшего запроса. Отмена токена освобождает ожидание исключением.
    /// </summary>
    public sealed class HoldingTransport : ITransport
    {
        private readonly ITransport _inner;
        private readonly Func<HttpRequest, bool> _hold;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HoldingTransport(ITransport inner, Func<HttpRequest, bool> hold)
        {
            _inner = inner;
            _hold = hold;
        }

        /// <summary>Завершается, когда первый задержанный запрос принят транспортом.</summary>
        public Task Entered => _entered.Task;

        /// <summary>Отпускает все задержанные запросы — текущие и будущие.</summary>
        public void Release() => _release.TrySetResult();

        /// <inheritdoc />
        public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
        {
            if (!_hold(request))
            {
                return await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Транспорт, который считает одновременные запросы к заданному виду ресурса и держит первый из них (и все
    /// последующие, пока счётчик не достигнет ожидаемого максимума) до сигнала теста. Так проверяется предел
    /// параллелизма без реального ожидания: тест отпускает запросы, когда максимум достигнут.
    /// </summary>
    public sealed class GatedTransport : ITransport
    {
        private readonly ITransport _inner;
        private readonly Func<HttpRequest, bool> _gate;
        private readonly int _expectedMaximum;
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _hold = new(0);
        private int _inFlight;
        private int _maxInFlight;

        public GatedTransport(ITransport inner, Func<HttpRequest, bool> gate, int expectedMaximum)
        {
            _inner = inner;
            _gate = gate;
            _expectedMaximum = expectedMaximum;
        }

        /// <summary>Завершается, когда число одновременных запросов впервые достигло ожидаемого максимума.</summary>
        public Task Reached => _reached.Task;

        /// <summary>Наибольшее число одновременных запросов за всё время.</summary>
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        /// <summary>Отпускает все задержанные запросы — текущие и будущие.</summary>
        public void ReleaseAll() => _hold.Release(int.MaxValue / 2);

        // Максимум обновляется атомарно: параллельные запросы не затирают большее значение меньшим.
        private void Observe(int inFlight)
        {
            int observed;
            var current = Volatile.Read(ref _maxInFlight);
            while (inFlight > (observed = current))
            {
                current = Interlocked.CompareExchange(ref _maxInFlight, inFlight, observed);
                if (current == observed)
                {
                    return;
                }
            }
        }

        /// <inheritdoc />
        public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
        {
            if (!_gate(request))
            {
                return await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var inFlight = Interlocked.Increment(ref _inFlight);
            Observe(inFlight);
            if (inFlight >= _expectedMaximum)
            {
                _reached.TrySetResult();
            }

            // Держим запрос, пока тест не отпустит: с учётом отмены и без реального ожидания в успешном сценарии.
            await _hold.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
