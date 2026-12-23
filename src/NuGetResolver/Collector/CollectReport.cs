using NuGetResolver.Domain;
using NuGetResolver.Solver;

namespace NuGetResolver.Collector;

/// <summary>
/// Этап сбора, на котором встречена неудача (для отчёта): к какому ресурсу шёл запрос.
/// </summary>
public enum CollectStage
{
    /// <summary>Service index источника.</summary>
    ServiceIndex = 0,

    /// <summary>Список версий пакета (flat container).</summary>
    VersionIndex = 1,

    /// <summary>Метаданные версии (registration).</summary>
    VersionMetadata = 2,

    /// <summary>Пробный GET содержимого пакета.</summary>
    ContentProbe = 3,
}

/// <summary>
/// Чем закончился цикл «собрать недостающее и пересчитать» (ТЗ §9.1, §9.6): сбор останавливается, когда новой работы
/// нет либо исчерпан один из пределов; в итоге всегда есть результат поиска по заново открытому snapshot.
/// </summary>
public enum CollectStopReason
{
    /// <summary>Коллектируемой работы не осталось: следующий раунд не нашёл бы ни одного недостающего ресурса.</summary>
    Completed = 0,

    /// <summary>Предел раундов исчерпан: недостающая работа ещё была, но раундов больше нет.</summary>
    RoundLimit = 1,

    /// <summary>Предел времени всего сбора исчерпан: работа остановлена, кеш цел.</summary>
    TimedOut = 2,
}

/// <summary>
/// Вид строки журнала обмена с feed (ТЗ §9.6: «логировать попытки, задержки, номер попытки и окончательный результат
/// без раскрытия credentials»). Обмен, успешный с первой попытки, в журнал не попадает.
/// </summary>
public enum CollectLogKind
{
    /// <summary>Попытка окончилась временной ошибкой; после задержки <c>Delay</c> будет следующая попытка.</summary>
    Retry = 0,

    /// <summary>Попытка окончилась ответом 401; следующая попытка выполняется с общими credentials, без задержки.</summary>
    Credentials = 1,

    /// <summary>Попытка окончилась отказом от Range (416/405); следующая попытка — обычный GET без задержки.</summary>
    PlainGet = 2,

    /// <summary>Обмен завершён успешно — не с первой попытки либо после запроса с credentials или обычного GET.</summary>
    Completed = 3,

    /// <summary>Обмен после повторов окончился неудачей; <c>Detail</c> — безопасный итог.</summary>
    Failed = 4,

    /// <summary>Обмен прерван отменой после того, как в нём уже были повторы: строка повтора не остаётся без итога.</summary>
    Cancelled = 5,
}

/// <summary>
/// Одна строка журнала обмена с feed: что произошло на попытке <paramref name="Attempt"/>, какая задержка выдержана
/// и чем обмен закончился. Никаких секретов: адрес — без userinfo, query и fragment; заголовков запись не содержит.
/// </summary>
/// <param name="Kind">Что произошло.</param>
/// <param name="Endpoint">Тип endpoint, к которому шёл обмен.</param>
/// <param name="Attempt">Номер попытки в обмене, начиная с 1.</param>
/// <param name="HttpStatus">Статус ответа этой попытки или <see langword="null"/>, если ответа не было (таймаут, сбой сети, TLS).</param>
/// <param name="Delay">Задержка перед следующей попыткой или <see langword="null"/>, если попытка идёт без задержки либо обмен завершён.</param>
/// <param name="Address">Исходный адрес обмена без userinfo, query и fragment.</param>
/// <param name="Detail">Безопасная деталь итога неудачного обмена или <see langword="null"/>.</param>
public sealed record CollectLogEntry(
    CollectLogKind Kind,
    HttpEndpointKind Endpoint,
    int Attempt,
    int? HttpStatus,
    TimeSpan? Delay,
    string Address,
    string? Detail)
{
    /// <summary>Краткая запись для журналов — без секретов.</summary>
    public override string ToString() =>
        $"[{Endpoint}] попытка {Attempt}: {(HttpStatus is { } status ? $"HTTP {status}" : "нет ответа")} — {Text}" +
        (Delay is { } delay ? $", задержка {delay.TotalMilliseconds:0.#} мс" : string.Empty) +
        $", {Address}" +
        (Detail is null ? string.Empty : $" — {Detail}");

    private string Text => Kind switch
    {
        CollectLogKind.Retry => "временная ошибка, повтор",
        CollectLogKind.Credentials => "401, повтор с credentials",
        CollectLogKind.PlainGet => "Range отклонён, обычный GET",
        CollectLogKind.Completed => "успех",
        CollectLogKind.Cancelled => "отменено",
        _ => "неудача",
    };
}

/// <summary>Состояние источника после сбора: доступен либо недоступен с нормализованной причиной (ТЗ §9.5).</summary>
/// <param name="Source">Источник в настройках сбора.</param>
/// <param name="State">Состояние источника — то же, что записано в кеш.</param>
public sealed record SourceReport(SourceConfig Source, SourceState State);

/// <summary>
/// Число HTTP-запросов к feeds по виду endpoint — вместе с повторами, попыткой с учётными данными после 401 и
/// переходами перенаправления.
/// </summary>
/// <param name="ServiceIndex">Запросы service index.</param>
/// <param name="PackageMetadata">Запросы списков версий и registration.</param>
/// <param name="PackageContent">Пробные GET содержимого пакета.</param>
public sealed record RequestCounts(int ServiceIndex, int PackageMetadata, int PackageContent)
{
    /// <summary>Все запросы к feeds.</summary>
    public int Total => ServiceIndex + PackageMetadata + PackageContent;
}

/// <summary>
/// Счётчики результатов проверки скачиваемости в итоговом snapshot — по каждой перечисленной в индексах
/// версии-кандидате (ту, что разрешение может выбрать по требованиям запуска) в каждом источнике (ТЗ §9.5:
/// нормализованные состояния кеша).
/// </summary>
/// <param name="Available">Версии с подтверждённой скачиваемостью.</param>
/// <param name="Unavailable">Версии, подтверждённо недоступные в своём feed при данном контексте доступа.</param>
/// <param name="Unknown">Версии без подтверждения: проверка не выполнялась, не завершилась достоверно или устарела.</param>
public sealed record AvailabilityCounts(int Available, int Unavailable, int Unknown)
{
    /// <summary>Все учтённые версии.</summary>
    public int Total => Available + Unavailable + Unknown;
}

/// <summary>
/// Неудача сбора одного ресурса (ТЗ §9.5–9.6: «Ошибки одного пакета или источника не должны прерывать обработку
/// других»): что не удалось получить, с нормализованной причиной и безопасной деталью. Неудача не означает, что
/// пакет отсутствует; итоговый поиск учитывает её как неполноту.
/// </summary>
/// <param name="Stage">Этап, на котором встречена неудача.</param>
/// <param name="Source">Источник или <see langword="null"/>.</param>
/// <param name="Package">ID пакета или <see langword="null"/>, если неудача относится к источнику целиком.</param>
/// <param name="Version">Версия или <see langword="null"/>, если неудача не о конкретной версии.</param>
/// <param name="Reason">Нормализованная причина: имя <see cref="MetadataUnavailableReason"/> либо <see cref="AvailabilityReason"/>.</param>
/// <param name="HttpStatus">HTTP-статус последней попытки или <see langword="null"/> (таймаут, сбой сети, TLS).</param>
/// <param name="Attempts">Число HTTP-запросов обмена.</param>
/// <param name="Detail">Безопасный текст детали — без userinfo, query, fragment и заголовков.</param>
public sealed record CollectFailure(
    CollectStage Stage,
    PackageSource? Source,
    PackageId? Package,
    PackageVersion? Version,
    string Reason,
    int? HttpStatus,
    int Attempts,
    string Detail);

/// <summary>
/// Итог одного сбора (задача 4, этап 3; контракт <c>Collector.Collect</c>): состояние каждого источника, число
/// запросов по видам, счётчики доступности, число раундов, повреждённые файлы и итоговый результат поиска по заново
/// открытому snapshot.
/// </summary>
/// <remarks>
/// <para>Никаких секретов: в отчёте нет учётных данных, заголовков и адресов с userinfo, query или fragment; тексты
/// деталей берутся из безопасных описаний итогов обмена.</para>
/// <para>Итоговый <see cref="Result"/> вычислен по snapshot, открытому после всей записи в кеш: ни одна выбранная
/// версия не считается подтверждённой без успешной записи в этом snapshot (ТЗ §9.4 п. 6).</para>
/// </remarks>
public sealed class CollectReport
{
    /// <summary>
    /// Создаёт отчёт.
    /// </summary>
    /// <param name="sources">Состояние каждого источника в порядке приоритета.</param>
    /// <param name="requests">Число запросов по видам.</param>
    /// <param name="availability">Счётчики доступности в итоговом snapshot.</param>
    /// <param name="rounds">Число выполненных раундов «собрать недостающее и пересчитать».</param>
    /// <param name="stopReason">Чем закончился цикл раундов.</param>
    /// <param name="corruptedFiles">Повреждённые записи кеша, оставшиеся в итоговом snapshot: относительные пути с «/».</param>
    /// <param name="failures">Неудачи сбора, в детерминированном порядке.</param>
    /// <param name="snapshotId">Идентификатор итогового snapshot.</param>
    /// <param name="result">Итоговый результат поиска.</param>
    /// <param name="log">Журнал обменов с повторами в порядке наступления или <see langword="null"/> — пустой журнал.</param>
    /// <exception cref="ArgumentNullException">Какой-либо аргумент равен null.</exception>
    /// <exception cref="ArgumentException">Список содержит null, счётчики или число раундов отрицательны.</exception>
    public CollectReport(
        IReadOnlyList<SourceReport> sources,
        RequestCounts requests,
        AvailabilityCounts availability,
        int rounds,
        CollectStopReason stopReason,
        IReadOnlyList<string> corruptedFiles,
        IReadOnlyList<CollectFailure> failures,
        string snapshotId,
        SearchResult result,
        IReadOnlyList<CollectLogEntry>? log = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(availability);
        ArgumentNullException.ThrowIfNull(snapshotId);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentOutOfRangeException.ThrowIfNegative(rounds);
        ArgumentOutOfRangeException.ThrowIfNegative(requests.ServiceIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(requests.PackageMetadata);
        ArgumentOutOfRangeException.ThrowIfNegative(requests.PackageContent);
        ArgumentOutOfRangeException.ThrowIfNegative(availability.Available);
        ArgumentOutOfRangeException.ThrowIfNegative(availability.Unavailable);
        ArgumentOutOfRangeException.ThrowIfNegative(availability.Unknown);
        if (!Enum.IsDefined(stopReason))
        {
            throw new ArgumentOutOfRangeException(nameof(stopReason), stopReason, "Неизвестная причина остановки сбора.");
        }

        Sources = Copy(sources, nameof(sources));
        CorruptedFiles = Copy(corruptedFiles, nameof(corruptedFiles));
        Failures = Copy(failures, nameof(failures));
        Log = Copy(log ?? [], nameof(log));
        Requests = requests;
        Availability = availability;
        Rounds = rounds;
        StopReason = stopReason;
        SnapshotId = snapshotId;
        Result = result;
    }

    /// <summary>Состояние каждого источника в порядке приоритета.</summary>
    public IReadOnlyList<SourceReport> Sources { get; }

    /// <summary>Число запросов к feeds по видам endpoint.</summary>
    public RequestCounts Requests { get; }

    /// <summary>Счётчики доступности в итоговом snapshot.</summary>
    public AvailabilityCounts Availability { get; }

    /// <summary>Число выполненных раундов «собрать недостающее и пересчитать».</summary>
    public int Rounds { get; }

    /// <summary>Чем закончился цикл раундов: работа кончилась, предел раундов или предел времени.</summary>
    public CollectStopReason StopReason { get; }

    /// <summary>Повреждённые записи кеша в итоговом snapshot — относительные пути с «/», в ординальном порядке.</summary>
    public IReadOnlyList<string> CorruptedFiles { get; }

    /// <summary>Неудачи сбора — что не удалось получить и почему; пусто, если всё получено.</summary>
    public IReadOnlyList<CollectFailure> Failures { get; }

    /// <summary>Идентификатор итогового snapshot.</summary>
    public string SnapshotId { get; }

    /// <summary>Итоговый результат поиска по заново открытому snapshot.</summary>
    public SearchResult Result { get; }

    /// <summary>
    /// Журнал обменов с feed, шедших не с первой попытки (ТЗ §9.6): попытки, их номера, задержки и окончательный
    /// результат — без секретов, в порядке наступления. Пуст, если каждый обмен удался с первой попытки.
    /// </summary>
    public IReadOnlyList<CollectLogEntry> Log { get; }

    /// <summary>Краткая запись для журналов — без адресов и секретов.</summary>
    public override string ToString() =>
        $"Сбор: {StopName(StopReason)}; раундов {Rounds}; источников {Sources.Count}, доступных {Sources.Count(static report => report.State is SourceState.Available)}; " +
        $"запросов {Requests.Total} (service index {Requests.ServiceIndex}, метаданные {Requests.PackageMetadata}, содержимое {Requests.PackageContent}); " +
        $"доступность: Available {Availability.Available}, Unavailable {Availability.Unavailable}, Unknown {Availability.Unknown}; " +
        $"неудач сбора {Failures.Count}, повреждённых файлов {CorruptedFiles.Count}; поиск: {Result}.";

    private static string StopName(CollectStopReason reason) => reason switch
    {
        CollectStopReason.RoundLimit => "остановлен по пределу раундов",
        CollectStopReason.TimedOut => "остановлен по пределу времени",
        _ => "завершён",
    };

    private static IReadOnlyList<T> Copy<T>(IReadOnlyList<T> items, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(items, parameterName);
        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            copy[i] = items[i] ?? throw new ArgumentException("Список содержит null.", parameterName);
        }

        return copy;
    }
}
