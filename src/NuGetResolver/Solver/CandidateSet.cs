using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Почему домен кандидатов ID в диапазоне опустел (задача 2, п. 2: «причина сохраняется, а не безликое
/// "версий нет"»). Причина — первый этап воронки, после которого не осталось пригодных версий.
/// </summary>
public enum CandidateExhaustionKind
{
    /// <summary>Пересечение самих диапазонов пусто (NoIntersectingVersions) — конфликт диапазонов.</summary>
    NoIntersectingVersions = 0,

    /// <summary>Ни одна версия ни одного применимого источника не входит в пересечение (NoCandidateInRange).</summary>
    NoCandidateInRange = 1,

    /// <summary>Пакета нет ни в одном разрешённом источнике при полных индексах (NoCandidateInRange); доказанный факт.</summary>
    PackageAbsent = 2,

    /// <summary>
    /// Все версии в диапазоне — prerelease и отсечены правилом prerelease (PrereleaseExcluded): политикой
    /// (<c>allowPrerelease = false</c>) либо, при разрешающей политике, отсутствием prerelease-границы у диапазона
    /// зависимости — такую версию restore не рассмотрит (правило NuGet).
    /// </summary>
    PrereleaseExcluded = 3,

    /// <summary>Все версии в диапазоне несовместимы с целевым TFM по assets (FrameworkIncompatible).</summary>
    FrameworkIncompatible = 4,

    /// <summary>Неоднозначный выбор источника для версии (SourceConflict).</summary>
    SourceConflict = 5,

    /// <summary>Все версии в диапазоне подтверждённо недоступны (VersionUnavailable); доказанный факт.</summary>
    VersionUnavailable = 6,

    /// <summary>Пригодных версий нет, а часть версий не проверена: домен не полон (MetadataMissing или AvailabilityUnknown).</summary>
    IncompleteMetadata = 7,
}

/// <summary>Причина пустого домена: вид и диагностика с адресом.</summary>
/// <param name="Kind">Вид причины.</param>
/// <param name="Diagnostic">Диагностика: код <see cref="DiagnosticCode"/>, пакет, диапазон, вывод.</param>
public sealed record CandidateExhaustion(CandidateExhaustionKind Kind, Diagnostic Diagnostic);

/// <summary>
/// Домен кандидатов ID в диапазоне по всем фильтрам естественного выбора (задача 2, п. 2; ТЗ §10.2 п. 2):
/// диапазон, политика prerelease, совместимость с TFM по метаданным, доступность. Та же реализация служит
/// и естественному разрешению, и поиску задачи 3 (ранги свежести, перебор pins, эталонный перебор).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="Eligible"/> — пригодные версии в порядке возрастания, каждая со своим источником
/// (подтверждённая доступность, известные метаданные, совместимость не опровергнута);</item>
/// <item><see cref="Exclusions"/> — подтверждённые исключения версий диапазона: недоступны, несовместимы,
/// конфликт источников, отсечены правилом prerelease (политикой либо отсутствием prerelease-границы диапазона);</item>
/// <item><see cref="Incompleteness"/> — непроверенные данные, которые могли бы изменить домен;</item>
/// <item><see cref="Exhaustion"/> — причина пустого домена или <see langword="null"/>, если пригодные версии есть;</item>
/// <item><see cref="IsComplete"/> — неполноты нет.</item>
/// </list>
/// Диагностические сообщения здесь — Warning: это факты о данных; блокирующая причина в результате разрешения
/// повторяется как Error в нарушении правила §6.1.
/// </remarks>
public sealed class CandidateSet : IEquatable<CandidateSet>
{
    /// <summary>Строит домен кандидатов.</summary>
    /// <exception cref="ArgumentException">Список содержит null.</exception>
    public CandidateSet(
        IReadOnlyList<SourcedPackageIdentity> eligible,
        IReadOnlyList<Diagnostic> exclusions,
        IReadOnlyList<IncompletenessItem> incompleteness,
        CandidateExhaustion? exhaustion)
    {
        Eligible = Copy(eligible, nameof(eligible));
        Exclusions = Copy(exclusions, nameof(exclusions));
        Incompleteness = Copy(incompleteness, nameof(incompleteness));
        Exhaustion = exhaustion;
        IsComplete = Incompleteness.Count == 0;
    }

    /// <summary>Пригодные версии в порядке возрастания: источник выбран политикой источников.</summary>
    public IReadOnlyList<SourcedPackageIdentity> Eligible { get; }

    /// <summary>Подтверждённые исключения версий диапазона (Warning).</summary>
    public IReadOnlyList<Diagnostic> Exclusions { get; }

    /// <summary>Непроверенные данные, влияющие на домен.</summary>
    public IReadOnlyList<IncompletenessItem> Incompleteness { get; }

    /// <summary>Причина пустого домена или <see langword="null"/>, если пригодные версии есть.</summary>
    public CandidateExhaustion? Exhaustion { get; }

    /// <summary>Неполноты нет.</summary>
    public bool IsComplete { get; }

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

    /// <inheritdoc />
    public bool Equals(CandidateSet? other) =>
        other is not null
        && ValueEquality.Same(Eligible, other.Eligible)
        && ValueEquality.Same(Exclusions, other.Exclusions)
        && ValueEquality.Same(Incompleteness, other.Incompleteness)
        && Equals(Exhaustion, other.Exhaustion);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is CandidateSet other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(ValueEquality.Hash(Eligible), ValueEquality.Hash(Exclusions), ValueEquality.Hash(Incompleteness), Exhaustion);

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() =>
        Exhaustion is null ? $"пригодных версий: {Eligible.Count}" : $"домен пуст: {Exhaustion.Kind}";
}
