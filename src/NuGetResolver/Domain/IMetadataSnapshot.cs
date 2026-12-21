namespace NuGetResolver.Domain;

/// <summary>
/// Контракт чтения метаданных (ТЗ §3 «Snapshot», §8, §9.3, §10.2): единственный канал, через который Solver
/// получает данные. Только чтение, только над стабильным snapshot, без сети.
/// </summary>
/// <remarks>
/// <para>Snapshot — фиксированный набор метаданных и политика источников, достаточные для воспроизводимого
/// вычисления: во время поиска данные не меняются. Реализации: in-memory (тесты Solver'а) и файловый кеш;
/// Solver от реализации не зависит.</para>
/// <para>Контракт намеренно не имеет ни одного метода, инициирующего запрос или запись: полностью offline-режим
/// выполняет ноль обращений к feeds даже при неполном кеше, а недостающие данные лишь сообщаются.</para>
/// <para>Отсутствие данных — не доказательство отсутствия: <see langword="null"/> от <see cref="GetVersionIndex"/>,
/// <see cref="PackageVersionMetadataState.Missing"/>, <see cref="CompletenessStatus.Incomplete"/>,
/// <see cref="SourceState.Unavailable"/> и <see cref="AvailabilityStatus.Unknown"/> означают неизвестность
/// (с нормализованной причиной) и учитываются при оценке полноты поиска.</para>
/// <para>Данные разных feeds для одного package identity никогда не смешиваются: всё адресуется парой
/// «источник + ID» или <see cref="SourcedPackageIdentity"/>.</para>
/// </remarks>
public interface IMetadataSnapshot
{
    /// <summary>
    /// Стабильный идентификатор snapshot (версия или хеш манифеста) — для отчёта и воспроизводимости результата.
    /// </summary>
    string SnapshotId { get; }

    /// <summary>
    /// Все источники snapshot в порядке <see cref="SourcePriority"/>.
    /// </summary>
    IReadOnlyList<PackageSource> Sources { get; }

    /// <summary>
    /// Политика выбора источника (ТЗ §4.3): задаёт ли порядок источников явный приоритет (<see cref="SourcePriorityPolicy.ExplicitPriority"/>)
    /// или источники равнозначны и неоднозначный выбор — конфликт (<see cref="SourcePriorityPolicy.Unordered"/>).
    /// </summary>
    SourcePriorityPolicy SourcePriority { get; }

    /// <summary>
    /// Источники, применимые к ID с учётом source mappings, в порядке <see cref="SourcePriority"/>. Для ID без
    /// mappings — все источники.
    /// </summary>
    IReadOnlyList<PackageSource> GetSources(PackageId id);

    /// <summary>
    /// Состояние источника: получены ли его данные, либо источник недоступен с нормализованной причиной
    /// (например, 403 на service index). Отличает «feed недоступен» от «пакет в этом feed не запрашивали».
    /// </summary>
    SourceState GetSourceState(PackageSource source);

    /// <summary>
    /// Индекс версий пакета в источнике или <see langword="null"/>, если данных о пакете в этом feed нет
    /// (не опрашивался); это не значит, что пакета нет. Причина недоступности самого feed —
    /// <see cref="GetSourceState"/>.
    /// </summary>
    PackageVersionIndex? GetVersionIndex(PackageSource source, PackageId id);

    /// <summary>
    /// Метаданные конкретной версии: dependency groups по всем TFM, assets, listed-статус.
    /// </summary>
    PackageVersionMetadataState GetVersionMetadata(SourcedPackageIdentity identity);

    /// <summary>
    /// Результат проверки скачиваемости версии в feed. Если записи нет, реализация возвращает
    /// <see cref="DownloadAvailability.NotChecked(AccessContext)"/>: неподтверждённая версия не считается доступной.
    /// </summary>
    DownloadAvailability GetAvailability(SourcedPackageIdentity identity);
}
