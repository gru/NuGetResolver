using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;

namespace NuGetResolver.Collector;

/// <summary>
/// Сбор метаданных и подтверждений скачиваемости в файловый кеш (задача 4, этап 3; ТЗ §9.1–§9.6): service index
/// источников, замыкание от roots, цикл «собрать недостающее и пересчитать» и итоговый поиск по заново открытому
/// snapshot. Ходит в сеть только через <see cref="ITransport"/>, пишет только через <see cref="CacheWriter"/>,
/// читает — только через <see cref="IMetadataSnapshot"/>.
/// </summary>
/// <remarks>
/// <para>Шаги сбора: (1) манифест с источниками в порядке объявления; данные источника, чей адрес изменился против
/// кеша, удаляются — они собраны с другого feed'а; (2) service index каждого источника с retry и классификацией —
/// недоступный источник получает состояние в кеш и пропускается, остальные продолжаются; (3) замыкание от roots:
/// индекс версий (обновляется при каждом collect), метаданные перечисленных релевантных версий-кандидатов, которых
/// нет в кеше либо чей срок жизни истёк, затем индекс в кеш — после метаданных и без unlisted-версий; (4) раунды:
/// snapshot открывается заново, поиск перечисляет недостающее (<c>Incompleteness</c> с <c>IsCollectable</c>),
/// Collector его собирает — пока появляется новая работа и не исчерпаны <see cref="CollectorOptions.MaxRounds"/> и
/// <see cref="CollectorOptions.OverallTimeout"/>; (5) свежесть доступности: запись действует, пока
/// <c>checkedAt + AvailabilityTtl &gt;= now</c> и её контекст совпадает с контекстом запуска; (6) итог: snapshot
/// открывается заново, финальный поиск, отчёт.</para>
/// <para>Версии-кандидаты — те, что разрешение когда-либо сможет выбрать (ТЗ §9.1 «обоснованное отсечение
/// кандидатов»): политика prerelease их допускает, а для root они лежат в пересечении собственных диапазонов обеих
/// секций. Прочие перечисленные версии остаются в индексе без метаданных, пока требования не изменятся.</para>
/// <para>Прогрессивный сбор (ТЗ §9.1 п. 2: метаданные конкретных версий — по необходимости): в обходе запрашиваются
/// метаданные всех версий-кандидатов root и тех версий транзитивных пакетов, что лежат в диапазонах рёбер, по которым
/// пакет достигнут. Остальные версии транзитивного пакета (их может выбрать только pin) остаются в индексе без
/// метаданных, пока поиск не назовёт их недостающими — тогда их собирает очередной раунд.</para>
/// <para>Срок жизни метаданных (<see cref="CollectorOptions.MetadataTtl"/>, ТЗ §9.3): метаданные, полученные раньше
/// чем на срок, запрашиваются заново; устаревшие метаданные нерелевантной версии убираются из кеша и запрашиваются,
/// когда поиск их потребует. Индекс версий обновляется при каждом collect, поэтому unlisting замечается по списку
/// версий, а <c>listed</c>-статус и зависимости — по сроку жизни метаданных.</para>
/// <para>Ошибка одного пакета или источника никогда не останавливает остальные: неудачи попадают в отчёт
/// (<see cref="CollectReport.Failures"/>), а итоговый поиск учитывает их как неполноту. Пакетный 403 на списке версий
/// — подтверждённая недоступность пакета для этого feed (пустой полный индекс, ТЗ §9.5), если тот же источник после
/// этого 403 отдал другой список (при необходимости — по повторному запросу списка-свидетеля); пока
/// работоспособность endpoint'а после 403 не подтверждена — неполнота.
/// Отмена вызывающего кода — <see cref="OperationCanceledException"/>; уже записанный кеш остаётся целым (записи
/// атомарны), в том числе прежние записи состояния источников, до которых сбор не дошёл. Пробы по записи
/// «доступность не подтверждена» назначаются и естественной версии, нарушающей пользовательское ограничение: без её
/// доступности Solver не выберет между естественным графом и pin-ом (ТЗ §6.3; §13 T06–T08, T11, T12).</para>
/// <para>Никаких секретов в кеше, отчёте и сообщениях: учётные данные знает только <see cref="RequestAuthenticator"/>,
/// отчёт содержит лишь безопасные описания неудач и журнал обменов с повторами (<see cref="CollectReport.Log"/>).</para>
/// </remarks>
public static class Collector
{
    /// <summary>
    /// Собирает в кеш всё недостающее для требований и возвращает отчёт с итоговым результатом поиска.
    /// </summary>
    /// <param name="requirements">Требования запуска: roots, условные ограничения, целевой TFM, политика prerelease.</param>
    /// <param name="options">Настройки сбора: кеш, источники в порядке приоритета, транспорт, учётные данные, пределы.</param>
    /// <param name="cancellationToken">Токен отмены: прекращает и запросы, и ожидания повторов.</param>
    /// <returns>Отчёт сбора: состояние источников, запросы по видам, счётчики доступности, число раундов, повреждённые
    /// файлы и итоговый <see cref="SearchResult"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="requirements"/> или <paramref name="options"/> равен null.</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён вызывающим кодом; отчёт не выдаётся.</exception>
    /// <exception cref="CacheException">Каталог кеша непригоден (не кеш, другая схема, конфликт имён) либо запись в кеш
    /// невозможна целиком.</exception>
    public static async Task<CollectReport> Collect(
        Requirements requirements,
        CollectorOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        using var run = new CollectRun(requirements, options, cancellationToken);
        return await run.CollectAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Вид ресурса текущего логического запроса к feeds. Collector помечает каждую свою операцию (service index,
/// метаданные, содержимое), а учётный транспорт относит каждый HTTP-запрос — с повторами и переходами
/// перенаправления — к виду операции, в ходе которой он отправлен. Асинхронно-локальное значение: параллельные
/// задачи сбора не видят пометок друг друга.
/// </summary>
internal static class RequestKind
{
    private static readonly AsyncLocal<HttpEndpointKind?> Current = new();

    /// <summary>Вид текущей операции или <see langword="null"/>, если операция не помечена.</summary>
    public static HttpEndpointKind? CurrentKind => Current.Value;

    /// <summary>Помечает текущую операцию; пометка действует до освобождения возвращённого значения.</summary>
    public static IDisposable Enter(HttpEndpointKind kind)
    {
        var previous = Current.Value;
        Current.Value = kind;
        return new Restore(previous);
    }

    private sealed class Restore(HttpEndpointKind? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// Транспорт сбора: обёртка над транспортом вызывающего кода, которая ограничивает одновременные HTTP-запросы
/// (<see cref="SemaphoreSlim"/>, ТЗ §9.6: «настраиваемое ограничение параллелизма запросов») и считает запросы по
/// видам endpoint для отчёта. Слоты занимаются на время одного запроса — ожидание повтора слот не держит, поэтому
/// независимая работа идёт, пока одни обмены ждут своей задержки.
/// </summary>
internal sealed class MeteredTransport : ITransport
{
    private readonly ITransport _inner;
    private readonly SemaphoreSlim _gate;
    private int _serviceIndex;
    private int _packageMetadata;
    private int _packageContent;

    public MeteredTransport(ITransport inner, int maxParallelism)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = new SemaphoreSlim(maxParallelism, maxParallelism);
    }

    /// <summary>Число отправленных HTTP-запросов по видам endpoint.</summary>
    public RequestCounts Counts =>
        new(Volatile.Read(ref _serviceIndex), Volatile.Read(ref _packageMetadata), Volatile.Read(ref _packageContent));

    /// <inheritdoc />
    public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Запрос считается отправленным, даже если транспорт на нём сбойнул: обращение к feed было.
            switch (RequestKind.CurrentKind ?? HttpEndpointKind.PackageMetadata)
            {
                case HttpEndpointKind.ServiceIndex:
                    Interlocked.Increment(ref _serviceIndex);
                    break;
                case HttpEndpointKind.PackageContent:
                    Interlocked.Increment(ref _packageContent);
                    break;
                default:
                    Interlocked.Increment(ref _packageMetadata);
                    break;
            }

            return await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>Работа одного раунда: что запросить у feeds, — в порядке неполноты результата поиска; повторяющиеся адреса
/// снимаются при исполнении.</summary>
internal sealed class WorkPlan
{
    public List<(PackageSource Source, PackageId Id)> Indexes { get; } = [];

    public List<SourcedPackageIdentity> Metadata { get; } = [];

    public List<SourcedPackageIdentity> Probes { get; } = [];

    public bool IsEmpty => Indexes.Count == 0 && Metadata.Count == 0 && Probes.Count == 0;
}

/// <summary>
/// Один запуск <see cref="Collector.Collect"/>: общие для задач сбора компоненты и состояние «что уже сделано в этом
/// запуске». Каждый адрес (индекс, метаданные версии, проба содержимого) обрабатывается не более одного раза за
/// запуск: неудачная попытка не повторяется в следующих раундах — иначе постоянно отказывающий ресурс держал бы сбор
/// до предела раундов сериями повторов (ТЗ §9.6: «избегать лавины повторных запросов»). Следующий collect повторит
/// попытку: Unavailable и Unknown перепровериваются при каждом collect.
/// </summary>
internal sealed class CollectRun : IDisposable
{
    private const string CacheWriteFailed = "CacheWriteFailed";

    private readonly Requirements _requirements;
    private readonly CollectorOptions _options;
    private readonly CancellationToken _callerToken;
    private readonly CancellationTokenSource _timeout;
    private readonly MeteredTransport _transport;
    private readonly NuGetV3Client _client;
    private readonly ContentProber _prober;

    // Состояние запуска под одной блокировкой: задачи сбора параллельны, а критические участки коротки.
    private readonly object _sync = new();
    private readonly HashSet<PackageSource> _availableSources = [];
    private readonly Dictionary<PackageSource, SourceState> _sourceStates = [];
    private readonly HashSet<PackageId> _visited = [];
    private readonly HashSet<(PackageSource Source, PackageId Id)> _refreshed = [];
    private readonly Dictionary<(PackageSource Source, PackageId Id), IReadOnlyList<PackageVersion>> _enumerated = [];
    private readonly HashSet<SourcedPackageIdentity> _metadataAttempted = [];
    private readonly HashSet<SourcedPackageIdentity> _metadataUnavailable = [];
    private readonly Dictionary<SourcedPackageIdentity, PackageVersionMetadata> _metadata = [];
    private readonly HashSet<SourcedPackageIdentity> _probed = [];
    private readonly List<CollectFailure> _failures = [];

    // Прогрессивный сбор: диапазоны рёбер, по которым пакет достигнут в этом запуске, и метаданные, убранные из кеша
    // как устаревшие и нерелевантные (их запросит поиск, когда они понадобятся).
    private readonly Dictionary<PackageId, List<PackageVersionRange>> _incoming = [];
    private readonly HashSet<SourcedPackageIdentity> _metadataStale = [];

    // Пакетный 403 на списке версий: решение отложено. Работоспособность endpoint'а списков источника подтверждает
    // список того же источника, полученный ПОСЛЕ этого 403 (по номеру завершения запроса): доступ мог быть потерян
    // посреди запуска, и более ранний успех ничего не доказывает. Поэтому запоминаются номера завершения удачных
    // списков каждого источника, номер каждого 403 и пакет-свидетель — успешно прочитанный список источника, который
    // при необходимости перезапрашивается после 403.
    private int _sequence;
    private readonly Dictionary<PackageSource, List<int>> _indexReadAt = [];
    private readonly Dictionary<PackageSource, PackageId> _indexWitness = [];
    private readonly Dictionary<(PackageSource Source, PackageId Id), int> _indexForbidden = [];

    private readonly object _logGate = new();
    private readonly List<CollectLogEntry> _log = [];

    private CacheWriter _writer = null!;
    private FileMetadataSnapshot _baseline = null!;
    private DateTimeOffset _startedAt;
    private int _rounds;

    public CollectRun(Requirements requirements, CollectorOptions options, CancellationToken callerToken)
    {
        _requirements = requirements;
        _options = options;
        _callerToken = callerToken;

        // Предел времени всего сбора: связанный токен отменяет и запросы, и ожидания повторов; по часам настройках
        // тот же предел проверяется между работами (в тестах часы управляемые).
        _timeout = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        if (options.OverallTimeout != Timeout.InfiniteTimeSpan)
        {
            _timeout.CancelAfter(options.OverallTimeout);
        }

        _transport = new MeteredTransport(options.Transport, options.MaxParallelism);
        var urls = options.Sources.Select(static source => source.Url).ToArray();
        var authenticator = new RequestAuthenticator(
            options.Credentials,
            urls,
            options.Sources.Where(static source => source.Authenticated).Select(static source => source.Url));
        _client = new NuGetV3Client(_transport, authenticator, options.RetryPolicy, options.Now, Record);
        _prober = new ContentProber(_transport, authenticator, options.RetryPolicy, options.Now, Record);
    }

    private CancellationToken Token => _timeout.Token;

    public void Dispose() => _timeout.Dispose();

    public async Task<CollectReport> CollectAsync()
    {
        _startedAt = _options.Now();
        var stop = CollectStopReason.Completed;
        try
        {
            // Шаги 1–2: манифест и service index источников.
            _writer = CacheWriter.Open(_options.CachePath);

            // Данные источника лежат под ключом его имени. Если адрес источника изменился, в кеше — данные другого
            // feed'а: они удаляются до перезаписи манифеста и записи состояния, чтобы никакая запись не назвала новым
            // адресом старые данные (ТЗ §9.4 п. 1, 5: проверка из того же feed'а, откуда взяты метаданные).
            foreach (var source in _options.PackageSources)
            {
                if (_writer.HasSourceAddressChanged(source))
                {
                    _writer.RemoveSourceData(source);
                }
            }

            _writer.WriteManifest(new CacheManifest(
                _options.Now(),
                SourcePriorityPolicy.ExplicitPriority,
                [.. _options.Sources.Select((source, index) => new CacheSourceEntry(_options.PackageSources[index], index, source.Authenticated))]));
            await RunAsync(_options.PackageSources, CollectSourceAsync).ConfigureAwait(false);

            // Шаг 3: замыкание от roots — по кешу на начало запуска решается, чего в кеше нет.
            _baseline = OpenSnapshot();
            await CollectClosureAsync(_requirements.Roots.Select(static root => root.Id)).ConfigureAwait(false);
            await ResolveForbiddenIndexesAsync().ConfigureAwait(false);
            ResolveForbiddenIndexes();

            // Шаг 4: раунды «собрать недостающее и пересчитать».
            stop = await CollectRoundsAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsTimedOut())
        {
            // Предел времени — не отмена вызывающего кода: сбор останавливается, кеш цел, итог подводится по собранному.
            stop = CollectStopReason.TimedOut;
            MarkUnprobedSources("источник не опрошен: предел времени сбора исчерпан");
        }
        catch (OperationCanceledException)
        {
            // Отмена вызывающего кода: уже записанный кеш остаётся целым и согласованным — у каждого источника
            // манифеста есть запись состояния.
            MarkUnprobedSources("источник не опрошен: сбор отменён");
            throw;
        }

        // Шаг 6: snapshot открывается заново, финальный поиск, отчёт. Отмена вызывающего кода действует и здесь.
        // Отложенные решения по пакетным 403 подводятся по сведениям, собранным до остановки (после замыкания это уже
        // сделано; здесь — запуск, остановленный пределом времени или отменой посреди замыкания).
        ResolveForbiddenIndexes();
        var final = OpenSnapshot();
        var result = Search(final, _callerToken);
        return BuildReport(final, result, stop);
    }

    // ---- Шаг 2: источники ----

    // Источники, до которых сбор не дошёл, получают запись состояния, только если в кеше её нет: манифест
    // перечисляет их, а источник без записи читался бы из кеша как повреждённый. Прежняя запись источника не
    // перезаписывается выдуманной причиной (ТЗ §9.5: «отмена … сохранить уже корректно записанный кеш») — иначе
    // действующий кеш после отмены давал бы Feasible вместо Optimal. Запись выполняется по возможности: её неудача не
    // должна заслонять причину остановки (отмену или предел времени).
    private void MarkUnprobedSources(string detail)
    {
        foreach (var source in _options.PackageSources)
        {
            lock (_sync)
            {
                if (_sourceStates.ContainsKey(source))
                {
                    continue;
                }
            }

            if (_writer.HasSourceState(source))
            {
                continue;
            }

            var state = SourceState.IsUnavailable(MetadataUnavailableReason.TemporaryFailure, detail);
            try
            {
                _writer.WriteSourceState(source, state, _options.Now());
            }
            catch (CacheException)
            {
                return;
            }

            lock (_sync)
            {
                _sourceStates.TryAdd(source, state);
            }
        }
    }

    private async Task CollectSourceAsync(PackageSource source)
    {
        EnsureWithinBudget();
        ServiceIndexResult serviceIndex;
        using (RequestKind.Enter(HttpEndpointKind.ServiceIndex))
        {
            serviceIndex = await _client.GetServiceIndexAsync(source, Token).ConfigureAwait(false);
        }

        var state = serviceIndex.ToSourceState();
        _writer.WriteSourceState(source, state, _options.Now());
        lock (_sync)
        {
            _sourceStates[source] = state;
            if (state is SourceState.Available)
            {
                _availableSources.Add(source);
            }
        }

        if (serviceIndex is ServiceIndexResult.Unavailable unavailable)
        {
            RecordFailure(CollectStage.ServiceIndex, source, null, null, unavailable.Failure);
        }
    }

    // ---- Шаг 3: замыкание от roots ----

    /// <summary>
    /// Обходит пакеты от <paramref name="seeds"/> уровнями: на каждом уровне — индексы версий в каждом доступном
    /// источнике, метаданные перечисленных версий, которых нет в кеше, затем индекс в кеш и зависимости применимых
    /// групп целевого TFM. Constraint-only корнем обхода не является: в <paramref name="seeds"/> попадают только
    /// roots и зависимости, реально встретившиеся в метаданных.
    /// </summary>
    private async Task CollectClosureAsync(IEnumerable<PackageId> seeds)
    {
        var frontier = Fresh(seeds);
        while (frontier.Count > 0)
        {
            EnsureWithinBudget();
            var pairs = frontier
                .SelectMany(id => AvailableSources().Select(source => (Source: source, Id: id)))
                .Where(pair => !IsRefreshed(pair.Source, pair.Id))
                .ToArray();

            await RunAsync(pairs, pair => RefreshIndexAsync(pair.Source, pair.Id)).ConfigureAwait(false);
            await FetchMetadataOfAsync(pairs).ConfigureAwait(false);

            frontier = Fresh(await FinalizeLevelAsync(pairs).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Пишет индексы уровня (после метаданных, без unlisted-версий), перепроверяет прежде подтверждённо
    /// недоступные версии и возвращает зависимости применимых групп целевого TFM — следующий уровень обхода.
    /// </summary>
    private async Task<IReadOnlyList<PackageId>> FinalizeLevelAsync(IReadOnlyList<(PackageSource Source, PackageId Id)> pairs)
    {
        var dependencies = new List<PackageId>();
        var rechecks = new List<SourcedPackageIdentity>();
        foreach (var pair in pairs)
        {
            var (listed, discovered) = FinalizeIndex(pair.Source, pair.Id);
            dependencies.AddRange(discovered);

            // Unavailable перепроверивается при каждом collect, в том числе «ранее недоступные версии» (ТЗ §9.4 п. 7):
            // Solver читает такую запись как подтверждённое исключение и не назвывает её неполнотой, поэтому
            // перепроверку назначает сам сбор, а не цикл раундов.
            rechecks.AddRange(listed
                .Where(version => IsCandidate(pair.Id, version))
                .Where(version => LookupMetadata(new SourcedPackageIdentity(pair.Source, pair.Id, version), out _) is not null)
                .Where(version => _baseline.GetAvailability(new SourcedPackageIdentity(pair.Source, pair.Id, version)) is { Status: AvailabilityStatus.Unavailable })
                .Select(version => new SourcedPackageIdentity(pair.Source, pair.Id, version)));
        }

        await RunAsync(rechecks, ProbeAsync).ConfigureAwait(false);
        return dependencies;
    }

    private async Task RefreshIndexAsync(PackageSource source, PackageId id)
    {
        lock (_sync)
        {
            if (!_refreshed.Add((source, id)))
            {
                return;
            }
        }

        EnsureWithinBudget();
        VersionIndexResult result;
        using (RequestKind.Enter(HttpEndpointKind.PackageMetadata))
        {
            result = await _client.GetVersionIndexAsync(source, id, Token).ConfigureAwait(false);
        }

        if (result is VersionIndexResult.Found found)
        {
            lock (_sync)
            {
                _enumerated[(source, id)] = found.Versions;
                NoteIndexRead(source);
                if (!_indexWitness.TryGetValue(source, out var witness) || id.CompareTo(witness) < 0)
                {
                    _indexWitness[source] = id;
                }
            }

            return;
        }

        var failure = ((VersionIndexResult.Failed)result).Failure;
        var verdict = failure.Verdict;
        if (verdict is HttpVerdict.Unavailable { Reason: AvailabilityReason.NotFound or AvailabilityReason.Gone })
        {
            // Подтверждённое отсутствие пакета в feed: пустой полный индекс.
            WriteIndex(source, id, [], Completeness.Complete);
            return;
        }

        // Список не получен. Пакетный 403 — подтверждённый отказ этому пакету: прежние версии не удерживаются;
        // окончательное решение (недоступность пакета либо неполнота данных) отложено до ResolveForbiddenIndexes.
        // Прочие причины (временный сбой, 401, ошибка протокола) — известные версии остаются данными, но список
        // неполон, и Solver не доказывает на нём оптимальность или отсутствие решения (ТЗ §9.3, §9.5).
        var forbidden = verdict is HttpVerdict.Unavailable { Reason: AvailabilityReason.Forbidden };
        var known = forbidden ? null : _baseline.GetVersionIndex(source, id);
        WriteIndex(source, id, known?.Versions ?? [], Completeness.Incomplete(IndexReasonOf(verdict), failure.Describe()));
        if (forbidden)
        {
            lock (_sync)
            {
                _indexForbidden[(source, id)] = ++_sequence;
            }
        }

        RecordFailure(CollectStage.VersionIndex, source, id, null, failure);
    }

    // Номер завершения удачного списка версий источника — под блокировкой, т.е. в порядке завершения запросов.
    private void NoteIndexRead(PackageSource source)
    {
        if (!_indexReadAt.TryGetValue(source, out var reads))
        {
            reads = [];
            _indexReadAt[source] = reads;
        }

        reads.Add(++_sequence);
    }

    // Подтверждение работоспособности endpoint'а списков источника после 403: если после последнего 403 этого
    // источника в запуске не было удачного списка, перезапрашивается один уже прочитанный список этого источника
    // (пакет-свидетель) — единственное повторное обращение к адресу за запуск, один запрос на источник. Успех
    // свидетеля, полученный после 403, доказывает, что 403 относится к пакету, а не к endpoint'у целиком; неудача —
    // что подтвердить работоспособность нельзя, и тогда списки с 403 остаются неполнотой (ТЗ §9.5).
    private async Task ResolveForbiddenIndexesAsync()
    {
        (PackageSource Source, PackageId Id)[] witnesses;
        lock (_sync)
        {
            witnesses = [.. _indexForbidden
                .GroupBy(static pair => pair.Key.Source)
                .Where(group => _indexWitness.ContainsKey(group.Key)
                    && group.Any(pair => !_indexReadAt.TryGetValue(pair.Key.Source, out var reads) || reads.All(read => read < pair.Value)))
                .Select(group => (group.Key, _indexWitness[group.Key]))];
        }

        foreach (var (source, id) in witnesses.OrderBy(static witness => witness.Source.Name, StringComparer.Ordinal))
        {
            EnsureWithinBudget();
            VersionIndexResult result;
            using (RequestKind.Enter(HttpEndpointKind.PackageMetadata))
            {
                result = await _client.GetVersionIndexAsync(source, id, Token).ConfigureAwait(false);
            }

            if (result is VersionIndexResult.Found)
            {
                lock (_sync)
                {
                    NoteIndexRead(source);
                }
            }
            else
            {
                // Список, который источник только что отдавал, больше не отдаётся: честная неудача в отчёте.
                RecordFailure(CollectStage.VersionIndex, source, id, null, ((VersionIndexResult.Failed)result).Failure);
            }
        }
    }

    // Пакетный 403 на списке версий (ТЗ §9.5: «403 Forbidden при запросе … ресурса конкретного пакета в доступном
    // внутреннем feed → Unavailable: этот пакет/версия недоступен из данного источника при текущем контексте доступа.
    // Исключить кандидат для этого feed»; «если … невозможно подтвердить его работоспособность, не утверждать, что
    // пакет отсутствует»). По одному ответу пакетный 403 не отличить от отказа всего endpoint'а списков, поэтому
    // решение отложено: 403 пакетный, если тот же источник ПОСЛЕ него (по завершению запроса) отдал другой список
    // версий — endpoint работоспособен после этого 403, и пакет подтверждённо недоступен в этом feed (пустой полный
    // индекс). Успех, предшествовавший 403, не доказывает ничего: доступ мог быть потерян посреди запуска (истёкший
    // токен, отвечающий 403 на всё), и тогда список остаётся неполным (SourceAccessDenied) — доказанные статусы на
    // нём не присваиваются.
    private void ResolveForbiddenIndexes()
    {
        ((PackageSource Source, PackageId Id) Key, int At)[] pending;
        lock (_sync)
        {
            pending = [.. _indexForbidden.Select(static pair => (pair.Key, pair.Value))];
            foreach (var (key, _) in pending)
            {
                _indexForbidden.Remove(key);
            }
        }

        foreach (var ((source, id), at) in pending)
        {
            bool confirmed;
            lock (_sync)
            {
                confirmed = _indexReadAt.TryGetValue(source, out var reads) && reads.Any(read => read > at);
            }

            if (confirmed)
            {
                WriteIndex(source, id, [], Completeness.Complete);
            }
        }
    }

    /// <summary>
    /// Запрашивает метаданные перечисленных версий, которых нет в кеше в пригодном виде, — только релевантных
    /// (прогрессивный сбор, ТЗ §9.1 п. 2); устаревшие метаданные нерелевантных версий убирает из кеша.
    /// </summary>
    private async Task FetchMetadataOfAsync(IReadOnlyList<(PackageSource Source, PackageId Id)> pairs)
    {
        var fetches = new List<SourcedPackageIdentity>();
        foreach (var (source, id) in pairs)
        {
            if (!TryGetEnumerated(source, id, out var versions))
            {
                continue;
            }

            foreach (var version in versions)
            {
                if (!IsCandidate(id, version))
                {
                    continue;
                }

                var identity = new SourcedPackageIdentity(source, id, version);
                if (HasUsableMetadata(identity))
                {
                    continue;
                }

                if (IsRelevant(id, version))
                {
                    fetches.Add(identity);
                }
                else if (_baseline.GetVersionMetadata(identity) is PackageVersionMetadataState.Found)
                {
                    // Непригодные метаданные (устаревшие по сроку либо с неизвестными группами) версии, которая сейчас
                    // не нужна: убрать из кеша, чтобы поиск не строил по ним граф, а запросил заново, когда понадобится.
                    lock (_sync)
                    {
                        _metadataStale.Add(identity);
                    }

                    TryWrite(CollectStage.VersionMetadata, identity, () => _writer.RemoveVersionMetadata(identity));
                }
            }
        }

        await RunAsync(fetches, FetchMetadataAsync).ConfigureAwait(false);
    }

    // Пригодны ли метаданные версии для переиспользования: известны dependency groups и срок жизни метаданных не истёк
    // (ТЗ §9.3; unlisted-версия пригодна — её файл сохраняется, а из индекса она исключается при записи индекса).
    private bool HasUsableMetadata(SourcedPackageIdentity identity) =>
        _baseline.GetVersionMetadata(identity) is PackageVersionMetadataState.Found { Metadata: var metadata }
        && metadata.DependencyGroups is DependencyGroupSet.Known
        && !IsExpired(metadata);

    // Истёк ли срок жизни метаданных: время получения не известно, лежит в будущем относительно начала запуска (часы
    // откатились — такая метка ничего не доказывает о свежести, даже при нулевом сроке) либо отстоит от начала запуска
    // не меньше чем на срок.
    private bool IsExpired(PackageVersionMetadata metadata) =>
        _options.MetadataTtl != Timeout.InfiniteTimeSpan
        && !(metadata.RetrievedAt is { } retrievedAt && retrievedAt <= _startedAt && _startedAt - retrievedAt < _options.MetadataTtl);

    // Нужны ли метаданные версии в обходе (ТЗ §9.1 п. 2, прогрессивный сбор): у root — любой версии-кандидат (её
    // выбирает диапазон root, ранг считается по всем); у транзитивного пакета — версии в диапазонах рёбер, по которым
    // он достигнут: только их может выбрать естественное разрешение, и только они — кандидаты в pins, пока родители
    // зафиксированы. Прочие версии выбирает лишь pin при незафиксированном родителе — их запросит раунд, когда поиск
    // назовёт их недостающими. Пакет без известных рёбер (ещё не достигнут) собирается целиком.
    private bool IsRelevant(PackageId id, PackageVersion version)
    {
        if (_requirements.TryGetRoot(id, out _))
        {
            return true;
        }

        List<PackageVersionRange> ranges;
        lock (_sync)
        {
            if (!_incoming.TryGetValue(id, out ranges!))
            {
                return true;
            }
        }

        return ranges.Count == 0 || ranges.Any(range => range.Satisfies(version));
    }

    /// <summary>
    /// Может ли разрешение когда-либо выбрать версию — обоснованное отсечение кандидатов (ТЗ §9.1): политика
    /// prerelease не допускает её ни как root, ни как зависимость, ни как pin; для root версия вне пересечения
    /// собственных диапазонов обеих секций не выбирается никогда, а pin на root невозможен. Такие версии остаются в
    /// индексе (feed их перечисляет), но их метаданные и содержимое не запрашиваются, пока требования не изменятся.
    /// </summary>
    private bool IsCandidate(PackageId id, PackageVersion version) =>
        _requirements.Prerelease.Allows(version)
        && (!_requirements.TryGetRoot(id, out var root)
            || (root.Range.Satisfies(version) && (root.ConstraintRange is null || root.ConstraintRange.Satisfies(version))));

    private async Task FetchMetadataAsync(SourcedPackageIdentity identity)
    {
        lock (_sync)
        {
            if (!_metadataAttempted.Add(identity))
            {
                return;
            }
        }

        EnsureWithinBudget();
        VersionMetadataResult result;
        using (RequestKind.Enter(HttpEndpointKind.PackageMetadata))
        {
            result = await _client.GetVersionMetadataAsync(identity.Source, identity, Token).ConfigureAwait(false);
        }

        if (result is VersionMetadataResult.Found found)
        {
            if (TryWrite(CollectStage.VersionMetadata, identity, () => _writer.WriteVersionMetadata(found.Metadata)))
            {
                lock (_sync)
                {
                    _metadata[identity] = found.Metadata;
                    _metadataUnavailable.Remove(identity);
                }
            }

            return;
        }

        var failure = ((VersionMetadataResult.Failed)result).Failure;
        if (failure.Verdict is HttpVerdict.Unavailable)
        {
            // Feed подтверждённо не предоставляет ресурс этой версии (403, 404, 410): кандидат исключается для
            // этого feed — версия не попадает в индекс.
            lock (_sync)
            {
                _metadataUnavailable.Add(identity);
            }
        }

        RecordFailure(CollectStage.VersionMetadata, identity, failure);
    }

    /// <summary>
    /// Пишет индекс пакета — после метаданных и без unlisted-версий и версий, чьи метаданные feed подтверждённо не
    /// предоставляет, — и возвращает перечисленные в нём версии и зависимости применимых групп целевого TFM. Для
    /// обхода берётся одна совместимая группа по правилам NuGet (<see cref="ApplicableGroupSelector"/>); в кеше
    /// лежат группы всех TFM.
    /// </summary>
    private (IReadOnlyList<PackageVersion> Listed, IReadOnlyList<PackageId> Dependencies) FinalizeIndex(PackageSource source, PackageId id)
    {
        if (!TryGetEnumerated(source, id, out var versions))
        {
            // Индекс не получен — уже записан как подтверждённо пустой либо неполный.
            return ([], []);
        }

        var listed = new List<PackageVersion>();
        var dependencies = new List<PackageId>();
        foreach (var version in versions)
        {
            var identity = new SourcedPackageIdentity(source, id, version);
            var metadata = LookupMetadata(identity, out var excluded);
            if (excluded || metadata?.Listed == ListedStatus.Unlisted)
            {
                continue;
            }

            listed.Add(version);

            // Обход зависит от релевантных версий (прогрессивный сбор: их метаданные запрашивает обход) и от тех, чьи
            // метаданные запросил в этом запуске сам поиск — по ним он и придёт к их зависимостям, если они понадобятся.
            if ((IsRelevant(id, version) || WasFetched(identity))
                && IsCandidate(id, version)
                && metadata?.DependencyGroups is DependencyGroupSet.Known
                && ApplicableGroupSelector.Select(metadata, _requirements.TargetFramework).Group is ApplicableDependencyGroup.WithDependencies group)
            {
                dependencies.AddRange(group.Dependencies.Select(static dependency => dependency.Id));
                lock (_sync)
                {
                    // Диапазоны рёбер в каждую цель — по ним отбираются релевантные версии её метаданных.
                    foreach (var dependency in group.Dependencies)
                    {
                        if (!_incoming.TryGetValue(dependency.Id, out var ranges))
                        {
                            ranges = [];
                            _incoming[dependency.Id] = ranges;
                        }

                        if (!ranges.Contains(dependency.Range))
                        {
                            ranges.Add(dependency.Range);
                        }
                    }
                }
            }
        }

        WriteIndex(source, id, listed, Completeness.Complete);
        return (listed, dependencies);
    }

    // Метаданные этого запуска; иначе — кеш на начало запуска; null — метаданных нет (не получены либо feed их не предоставляет).
    private PackageVersionMetadata? LookupMetadata(SourcedPackageIdentity identity, out bool excluded)
    {
        if (WasFetched(identity))
        {
            excluded = false;
            return _metadata[identity];
        }

        lock (_sync)
        {
            excluded = _metadataUnavailable.Contains(identity);
            if (_metadataStale.Contains(identity))
            {
                // Устаревшие метаданные убраны из кеша; snapshot на начало запуска их ещё видит.
                return null;
            }
        }

        return (_baseline.GetVersionMetadata(identity) as PackageVersionMetadataState.Found)?.Metadata;
    }

    private void WriteIndex(PackageSource source, PackageId id, IReadOnlyList<PackageVersion> versions, Completeness completeness) =>
        TryWrite(CollectStage.VersionIndex, source, id, null, () =>
            _writer.WriteVersionIndex(new PackageVersionIndex(source, id, versions, completeness, _options.Now())));

    // ---- Шаг 4: раунды «собрать недостающее и пересчитать» ----

    private async Task<CollectStopReason> CollectRoundsAsync()
    {
        while (true)
        {
            EnsureWithinBudget();

            // После каждого раунда snapshot открывается заново: прежний не видит новых записей.
            var snapshot = OpenSnapshot();
            var result = Search(snapshot, Token);
            var plan = Plan(result, snapshot);
            if (plan.IsEmpty)
            {
                return CollectStopReason.Completed;
            }

            if (_rounds >= _options.MaxRounds)
            {
                return CollectStopReason.RoundLimit;
            }

            _rounds++;
            await ExecutePlanAsync(plan).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Превращает коллектируемую неполноту результата поиска в работу: отсутствует индекс или метаданные — запросить;
    /// доступность не подтверждена — пробный GET названной в записи версии и каждой перечисленной в индексе версии
    /// этого пакета в этом источнике, которая может быть выбрана естественным разрешением либо стать pin-ом
    /// (<see cref="IsProbeTarget"/>). Адрес, уже обработанный в этом запуске, повторно не обрабатывается.
    /// </summary>
    private WorkPlan Plan(SearchResult result, FileMetadataSnapshot snapshot)
    {
        var plan = new WorkPlan();
        foreach (var item in result.Incompleteness)
        {
            if (!item.IsCollectable)
            {
                continue;
            }

            var diagnostic = item.Diagnostic;
            switch (item.Kind)
            {
                case IncompletenessKind.IndexNotCollected:
                case IncompletenessKind.VersionListIncomplete:
                case IncompletenessKind.SourceUnavailable:
                    if (diagnostic.Source is { } source && diagnostic.Package is { } package && IsAvailable(source) && !IsRefreshed(source, package))
                    {
                        plan.Indexes.Add((source, package));
                    }

                    break;

                case IncompletenessKind.VersionMetadataMissing:
                case IncompletenessKind.DependencyGroupsUnknown:
                    if (diagnostic.Version is { } identity && CanFetchMetadata(identity))
                    {
                        plan.Metadata.Add(identity);
                    }

                    break;

                case IncompletenessKind.AvailabilityUnknown:
                    if (diagnostic.Version is { } address && IsAvailable(address.Source))
                    {
                        // Диапазоны записи — двумя группами: рёбра (диапазоны зависимостей родителей) и пользовательские
                        // диапазоны (обе секции requirements.json). Естественная версия пакета может нарушать
                        // пользовательское ограничение — тогда она не проходит все диапазоны сразу, но Solver'у нужна
                        // именно её доступность: без неё не решить, нужен ли pin (ТЗ §6.3, §13 T06–T08, T11, T12).
                        var constraints = diagnostic.Constraints.Where(constraint => constraint.TargetId.Equals(address.Id)).ToArray();
                        var edges = constraints
                            .Where(static constraint => constraint.Source is ConstraintSource.FromDependency)
                            .Select(static constraint => constraint.Range)
                            .ToArray();
                        var user = constraints
                            .Where(static constraint => constraint.Source is ConstraintSource.FromRequirements)
                            .Select(static constraint => constraint.Range)
                            .ToArray();
                        foreach (var version in snapshot.GetVersionIndex(address.Source, address.Id)?.Versions ?? [])
                        {
                            var candidate = new SourcedPackageIdentity(address.Source, address.Id, version);
                            if (IsProbeTarget(version, address.Version, edges, user)
                                && _requirements.Prerelease.Allows(version)
                                && NeedsProbe(candidate, snapshot))
                            {
                                plan.Probes.Add(candidate);
                            }
                        }
                    }

                    break;
            }
        }

        return plan;
    }

    // Нужна ли проба перечисленной версии пакета по записи «доступность не подтверждена». Версия из самой записи —
    // всегда: Solver назвал её, и без её доступности не выбрать между естественным графом и pin-ом. Остальные версии
    // запрашиваются впрок, чтобы не тратить на них раунды: кандидаты естественного выбора — те, что удовлетворяют
    // всем рёбрам записи; кандидаты в pins — те, что удовлетворяют всем пользовательским диапазонам записи (pin
    // обязан их удовлетворять). Когда групп диапазонов нет вовсе, пробуются все версии. Прежнее правило «все
    // диапазоны записи сразу» исключало естественную версию, нарушающую пользовательское ограничение: сценарии
    // с pins (ТЗ §13 T06, T07, T08, T11, T12) сквозным Collector'ом навсегда оставались Feasible с каталогом без
    // нужного pin-а при Completed и нуле неудач.
    private static bool IsProbeTarget(PackageVersion version, PackageVersion reported, IReadOnlyList<PackageVersionRange> edges, IReadOnlyList<PackageVersionRange> user) =>
        version.Equals(reported)
        || (edges.Count == 0 && user.Count == 0)
        || (edges.Count > 0 && edges.All(range => range.Satisfies(version)))
        || (user.Count > 0 && user.All(range => range.Satisfies(version)));

    private bool CanFetchMetadata(SourcedPackageIdentity identity)
    {
        lock (_sync)
        {
            if (_metadataAttempted.Contains(identity))
            {
                return false;
            }
        }

        // Только версия-кандидат, которую feed перечисляет в этом запуске: исключённую из индекса версию не запрашивают.
        return IsCandidate(identity.Id, identity.Version)
            && IsAvailable(identity.Source)
            && TryGetEnumerated(identity.Source, identity.Id, out var versions)
            && versions.Contains(identity.Version);
    }

    // Проба нужна, если её не делали в этом запуске и в snapshot нет действующего подтверждения: запись другого
    // контекста доступа и истёкшая по сроку читаются как Unknown; Unavailable и Unknown перепровериваются каждый collect.
    private bool NeedsProbe(SourcedPackageIdentity identity, FileMetadataSnapshot snapshot)
    {
        lock (_sync)
        {
            if (_probed.Contains(identity))
            {
                return false;
            }
        }

        return snapshot.GetVersionMetadata(identity) is PackageVersionMetadataState.Found
            && !snapshot.GetAvailability(identity).IsConfirmed;
    }

    private async Task ExecutePlanAsync(WorkPlan plan)
    {
        if (plan.Indexes.Count > 0)
        {
            var pairs = plan.Indexes.Distinct().ToArray();
            await RunAsync(pairs, pair => RefreshIndexAsync(pair.Source, pair.Id)).ConfigureAwait(false);
            await FetchMetadataOfAsync(pairs).ConfigureAwait(false);

            // Метаданные могли привести к пакетам, которых в обходе ещё не было.
            await CollectClosureAsync(await FinalizeLevelAsync(pairs).ConfigureAwait(false)).ConfigureAwait(false);
        }

        if (plan.Metadata.Count > 0)
        {
            var identities = plan.Metadata.Distinct().ToArray();
            await RunAsync(identities, FetchMetadataAsync).ConfigureAwait(false);
            var dependencies = new List<PackageId>();
            foreach (var pair in identities.Select(identity => (Source: identity.Source, Id: identity.Id)).Distinct())
            {
                dependencies.AddRange(FinalizeIndex(pair.Source, pair.Id).Dependencies);
            }

            await CollectClosureAsync(dependencies).ConfigureAwait(false);
        }

        if (plan.Probes.Count > 0)
        {
            await RunAsync(plan.Probes.Distinct().ToArray(), ProbeAsync).ConfigureAwait(false);
        }
    }

    private async Task ProbeAsync(SourcedPackageIdentity identity)
    {
        lock (_sync)
        {
            if (!_probed.Add(identity))
            {
                return;
            }
        }

        EnsureWithinBudget();
        DownloadAvailability availability;
        using (RequestKind.Enter(HttpEndpointKind.PackageContent))
        {
            var uri = _client.CreatePackageContentUri(identity.Source, identity, Token);
            availability = await _prober.ProbeAsync(uri, _options.AccessContext, Token).ConfigureAwait(false);
        }

        TryWrite(CollectStage.ContentProbe, identity, () => _writer.WriteAvailability(identity, availability));
        if (availability.Status == AvailabilityStatus.Unknown)
        {
            AddFailure(new CollectFailure(
                CollectStage.ContentProbe,
                identity.Source,
                identity.Id,
                identity.Version,
                availability.Reason.ToString(),
                availability.HttpStatus,
                availability.Attempts,
                $"{availability.Status}/{availability.Reason}"));
        }
    }

    // ---- Итог ----

    private CollectReport BuildReport(FileMetadataSnapshot final, SearchResult result, CollectStopReason stop)
    {
        var sources = _options.Sources.Select(config => new SourceReport(config, StateOf(config, final))).ToArray();

        var available = 0;
        var unavailable = 0;
        var unknown = 0;
        foreach (var (source, id) in RefreshedPairs())
        {
            if (final.GetVersionIndex(source, id) is not { } index)
            {
                continue;
            }

            // Считаются версии-кандидаты: разрешение не смотрит на прочие, и их «Unknown» ничего не говорит о сборе.
            foreach (var version in index.Versions.Where(version => IsCandidate(index.Id, version)))
            {
                switch (final.GetAvailability(new SourcedPackageIdentity(source, index.Id, version)).Status)
                {
                    case AvailabilityStatus.Available:
                        available++;
                        break;
                    case AvailabilityStatus.Unavailable:
                        unavailable++;
                        break;
                    default:
                        unknown++;
                        break;
                }
            }
        }

        IReadOnlyList<CollectFailure> failures;
        lock (_sync)
        {
            failures = [.. _failures.OrderBy(static failure => failure, CollectFailureOrder.Default)];
        }

        return new CollectReport(
            sources,
            _transport.Counts,
            new AvailabilityCounts(available, unavailable, unknown),
            _rounds,
            stop,
            final.CorruptedFiles,
            failures,
            final.SnapshotId,
            result,
            ReadLog());
    }

    // Состояние источника этого запуска — то, что записано в кеше: опрошенный в этом запуске источник даёт состояние
    // своего запроса; источник, до которого сбор не дошёл, — прежнюю запись, если она была (её отмена и предел времени
    // не портят), либо запись «источник не опрошен».
    private SourceState StateOf(SourceConfig config, FileMetadataSnapshot final)
    {
        var source = config.ToSource();
        lock (_sync)
        {
            if (_sourceStates.TryGetValue(source, out var state))
            {
                return state;
            }
        }

        return final.GetSourceState(source);
    }

    // Строка журнала обмена (ТЗ §9.6): в отчёт и внешнему приёмнику — по одной за раз, в порядке наступления.
    // Приёмник — сторонний наблюдатель: его исключение не прерывает сбор и не выходит за пределы контракта
    // <see cref="Collector.Collect"/> (строка в любом случае остаётся в отчёте).
    private void Record(CollectLogEntry entry)
    {
        lock (_logGate)
        {
            _log.Add(entry);
            if (_options.LogSink is { } sink)
            {
                try
                {
                    sink(entry);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Приёмник сломался — диагностика не должна ломать сбор данных.
                }
            }
        }
    }

    private IReadOnlyList<CollectLogEntry> ReadLog()
    {
        lock (_logGate)
        {
            return [.. _log];
        }
    }

    // ---- Параллельная работа ----

    /// <summary>
    /// Обрабатывает элементы не более чем <see cref="CollectorOptions.MaxParallelism"/> работниками. Первая
    /// неисправность останавливает разбор остальных элементов (текущие завершаются), после чего исключение уходит
    /// вызывающему коду; неудачи feeds таковыми не являются — их обработчики не бросают.
    /// </summary>
    private async Task RunAsync<T>(IReadOnlyList<T> items, Func<T, Task> action)
    {
        if (items.Count == 0)
        {
            return;
        }

        var next = 0;
        var failed = 0;
        var workers = new Task[Math.Min(_options.MaxParallelism, items.Count)];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Worker();
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return;

        async Task Worker()
        {
            while (Volatile.Read(ref failed) == 0)
            {
                var index = Interlocked.Increment(ref next) - 1;
                if (index >= items.Count)
                {
                    return;
                }

                try
                {
                    await action(items[index]).ConfigureAwait(false);
                }
                catch
                {
                    Interlocked.Exchange(ref failed, 1);
                    throw;
                }
            }
        }
    }

    // ---- Состояние запуска ----

    private bool IsTimedOut() => _timeout.IsCancellationRequested && !_callerToken.IsCancellationRequested;

    // Предел времени по часам настроек — между работами; реальный таймер связанного токена останавливает и зависший запрос.
    private void EnsureWithinBudget()
    {
        Token.ThrowIfCancellationRequested();
        if (_options.OverallTimeout != Timeout.InfiniteTimeSpan && _options.Now() - _startedAt >= _options.OverallTimeout)
        {
            _timeout.Cancel();
            Token.ThrowIfCancellationRequested();
        }
    }

    private FileMetadataSnapshot OpenSnapshot() => CacheStore.OpenSnapshot(_options.CachePath, _options.CreateSnapshotPolicy());

    private SearchResult Search(IMetadataSnapshot snapshot, CancellationToken cancellationToken) =>
        new SearchResolver(snapshot, _requirements.TargetFramework, _requirements.Prerelease, _options.SearchOptions)
            .Search(_requirements, cancellationToken);

    private bool IsAvailable(PackageSource source)
    {
        lock (_sync)
        {
            return _availableSources.Contains(source);
        }
    }

    private bool IsRefreshed(PackageSource source, PackageId id)
    {
        lock (_sync)
        {
            return _refreshed.Contains((source, id));
        }
    }

    private bool TryGetEnumerated(PackageSource source, PackageId id, out IReadOnlyList<PackageVersion> versions)
    {
        lock (_sync)
        {
            return _enumerated.TryGetValue((source, id), out versions!);
        }
    }

    // Получены ли метаданные версии в этом запуске (а не взяты из кеша на начало запуска).
    private bool WasFetched(SourcedPackageIdentity identity)
    {
        lock (_sync)
        {
            return _metadata.ContainsKey(identity);
        }
    }

    private IReadOnlyList<PackageSource> AvailableSources()
    {
        lock (_sync)
        {
            return _options.PackageSources.Where(_availableSources.Contains).ToArray();
        }
    }

    private IReadOnlyList<(PackageSource Source, PackageId Id)> RefreshedPairs()
    {
        lock (_sync)
        {
            return [.. _refreshed.OrderBy(static pair => pair.Id).ThenBy(static pair => pair.Source.Name, StringComparer.Ordinal)];
        }
    }

    // Новый уровень обхода: ID, которых ещё не посещали, в стабильном порядке.
    private List<PackageId> Fresh(IEnumerable<PackageId> ids)
    {
        lock (_sync)
        {
            return [.. ids.Distinct().Where(_visited.Add).OrderBy(static id => id)];
        }
    }

    // ---- Неудачи и запись ----

    private bool TryWrite(CollectStage stage, PackageSource source, PackageId? id, PackageVersion? version, Action write)
    {
        try
        {
            write();
            return true;
        }
        catch (CacheException exception) when (exception.Path is not null)
        {
            // Одну запись кеша записать не удалось (например, платформа, не сохраняемая схемой): остальные целы,
            // сбор продолжается, а версия остаётся неполнотой для итогового поиска.
            AddFailure(new CollectFailure(stage, source, id, version, CacheWriteFailed, null, 0, exception.Message));
            return false;
        }
    }

    private bool TryWrite(CollectStage stage, SourcedPackageIdentity identity, Action write) =>
        TryWrite(stage, identity.Source, identity.Id, identity.Version, write);

    private void RecordFailure(CollectStage stage, PackageSource source, PackageId? id, PackageVersion? version, HttpFailure failure) =>
        AddFailure(new CollectFailure(stage, source, id, version, ReasonOf(failure), failure.HttpStatus, failure.Attempts, failure.Describe()));

    private void RecordFailure(CollectStage stage, SourcedPackageIdentity identity, HttpFailure failure) =>
        RecordFailure(stage, identity.Source, identity.Id, identity.Version, failure);

    private void AddFailure(CollectFailure failure)
    {
        lock (_sync)
        {
            _failures.Add(failure);
        }
    }

    // Нормализованная причина отсутствия списка версий по итогу обмена.
    private static MetadataUnavailableReason IndexReasonOf(HttpVerdict verdict) => verdict switch
    {
        HttpVerdict.SourceUnavailable source => source.Reason,
        HttpVerdict.AuthenticationFailed => MetadataUnavailableReason.AuthenticationFailed,
        HttpVerdict.Retry => MetadataUnavailableReason.TemporaryFailure,
        HttpVerdict.Unavailable { Reason: AvailabilityReason.Forbidden } => MetadataUnavailableReason.SourceAccessDenied,
        _ => MetadataUnavailableReason.SourceError,
    };

    // Имя причины итога обмена — та, что попадает в кеш: для недоступного источника и временного сбоя — причина
    // метаданных (<see cref="HttpFailure.MetadataReason"/>), для подтверждённой недоступности пакетного ресурса —
    // причина доступности (у записи метаданных такого состояния нет).
    private static string ReasonOf(HttpFailure failure) => failure.Verdict switch
    {
        HttpVerdict.Unavailable unavailable => unavailable.Reason.ToString(),
        _ => failure.MetadataReason.ToString(),
    };

    /// <summary>Детерминированный порядок неудач: этап, источник, пакет, версия, причина.</summary>
    private sealed class CollectFailureOrder : IComparer<CollectFailure>
    {
        public static readonly CollectFailureOrder Default = new();

        public int Compare(CollectFailure? left, CollectFailure? right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left is null || right is null)
            {
                return left is null ? -1 : 1;
            }

            var byStage = left.Stage.CompareTo(right.Stage);
            if (byStage != 0)
            {
                return byStage;
            }

            var bySource = string.Compare(left.Source?.Name, right.Source?.Name, StringComparison.Ordinal);
            if (bySource != 0)
            {
                return bySource;
            }

            var byPackage = left.Package is { } package && right.Package is { } otherPackage
                ? package.CompareTo(otherPackage)
                : (left.Package is null ? 0 : 1) - (right.Package is null ? 0 : 1);
            if (byPackage != 0)
            {
                return byPackage;
            }

            var byVersion = left.Version is { } version && right.Version is { } otherVersion
                ? version.CompareTo(otherVersion)
                : (left.Version is null ? 0 : 1) - (right.Version is null ? 0 : 1);
            return byVersion != 0 ? byVersion : string.CompareOrdinal(left.Reason, right.Reason);
        }
    }
}
