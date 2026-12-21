using System.Diagnostics.CodeAnalysis;
using NuGet.Versioning;

namespace NuGetResolver.Domain;

/// <summary>
/// Диапазон версий пакета — обёртка над NuGet <see cref="VersionRange"/> (ТЗ §4.2).
/// </summary>
/// <remarks>
/// <para>Семантика границ и принадлежности — целиком NuGet <see cref="VersionRange"/>; собственных строковых
/// сравнений версий нет.</para>
/// <para>Инварианты типа: диапазон всегда непустой (существует хотя бы одна удовлетворяющая его версия) и никогда
/// не floating. Единственное допустимое floating-выражение входного формата — «<c>*</c>», оно отображается
/// в <see cref="All"/> («любая версия», каноническая запись «<c>(, )</c>»). Прочие floating ranges
/// («<c>1.*</c>», «<c>1.0.0-*</c>») отклоняются явно.</para>
/// <para>Канонический вывод (<see cref="ToString"/>) — нормализованная строка NuGet с пробелом после запятой
/// и release-метками в нижнем регистре: «[2.10.0, )», «(, 3.0.0)», «[2.10.0, 2.10.0]», «(, )». Равные диапазоны
/// печатаются одинаково.</para>
/// </remarks>
public sealed class PackageVersionRange : IEquatable<PackageVersionRange>
{
    /// <summary>
    /// Единственное допустимое floating-выражение входного формата — «любая версия».
    /// </summary>
    public const string AnyVersionText = "*";

    private readonly VersionRange _range;

    private PackageVersionRange(VersionRange range)
    {
        _range = range;
        MinVersion = range.HasLowerBound ? PackageVersion.FromNuGetVersion(range.MinVersion) : null;
        MaxVersion = range.HasUpperBound ? PackageVersion.FromNuGetVersion(range.MaxVersion) : null;
    }

    /// <summary>
    /// Любая версия, включая prerelease (исключение prerelease — отдельная политика, не свойство диапазона).
    /// </summary>
    public static PackageVersionRange All { get; } = new(VersionRange.All);

    /// <summary>
    /// Исходный NuGet-диапазон.
    /// </summary>
    public VersionRange Value => _range;

    /// <summary>
    /// Нижняя граница или <see langword="null"/>, если её нет.
    /// </summary>
    public PackageVersion? MinVersion { get; }

    /// <summary>
    /// Верхняя граница или <see langword="null"/>, если её нет.
    /// </summary>
    public PackageVersion? MaxVersion { get; }

    /// <summary>Признак наличия нижней границы.</summary>
    public bool HasMinimum => MinVersion is not null;

    /// <summary>Признак наличия верхней границы.</summary>
    public bool HasMaximum => MaxVersion is not null;

    /// <summary>Входит ли нижняя граница в диапазон (при отсутствии границы — <see langword="false"/>).</summary>
    public bool IsMinInclusive => HasMinimum && _range.IsMinInclusive;

    /// <summary>Входит ли верхняя граница в диапазон (при отсутствии границы — <see langword="false"/>).</summary>
    public bool IsMaxInclusive => HasMaximum && _range.IsMaxInclusive;

    /// <summary>
    /// Диапазон «любая версия» — без границ.
    /// </summary>
    public bool IsAll => !HasMinimum && !HasMaximum;

    /// <summary>
    /// Диапазон задаёт ровно одну версию: совпадающие включённые границы.
    /// </summary>
    public bool IsExact =>
        HasMinimum && HasMaximum && IsMinInclusive && IsMaxInclusive && MinVersion!.Equals(MaxVersion);

    /// <summary>
    /// Единственная версия точного диапазона (<see cref="IsExact"/>) или <see langword="null"/>.
    /// </summary>
    public PackageVersion? ExactVersion => IsExact ? MinVersion : null;

    /// <summary>
    /// Запрашивает ли диапазон prerelease-версии: нижняя или верхняя граница — prerelease. По правилу NuGet
    /// prerelease-версии зависимости рассматриваются, только если родитель запросил prerelease в диапазоне
    /// (<see cref="SatisfiesAsDependency"/>): диапазон без prerelease-границ («[1.0.0,2.0.0)», «*») рассматривает
    /// только стабильные. Для root-диапазонов достаточно одной политики (<see cref="SatisfiesAsRoot"/>).
    /// Совпадает с внутренним <c>VersionRangeBase.HasPrereleaseBounds</c> NuGet.
    /// </summary>
    public bool HasPrereleaseBounds =>
        (MinVersion is { IsPrerelease: true }) || (MaxVersion is { IsPrerelease: true });

    /// <summary>
    /// Допускает ли диапазон хотя бы одну стабильную версию (без release-меток). Ложен только для диапазонов, в
    /// которых стабильных версий нет вовсе: «[5.0.0-beta,5.0.0)», «[5.0.0-beta,5.0.0-rc]», «(1.0.0,1.0.0.1)».
    /// Стабильные версии идут без промежутков от 0.0.0 вверх, поэтому достаточно найти наименьшую из тех, что не
    /// ниже нижней границы, и сравнить её с верхней.
    /// </summary>
    public bool AdmitsAnyStableVersion
    {
        get
        {
            var lowest = MinVersion?.Value is { } minimum ? LowestStableFrom(minimum, IsMinInclusive) : Zero;
            return lowest is not null
                && (MaxVersion?.Value is not { } maximum
                    || lowest.CompareTo(maximum) < 0
                    || (lowest.CompareTo(maximum) == 0 && IsMaxInclusive));
        }
    }

    /// <summary>
    /// Парсит выражение диапазона по правилам NuGet <see cref="VersionRange"/>: «*», «[2.10.0]», «[2.10.0,)»,
    /// «(2.0.0,)», «(,3.0.0)», «[2.0.0,3.0.0)», bare version («1.0.0» → «[1.0.0, )», минимум включительно,
    /// а не точная версия).
    /// </summary>
    /// <exception cref="FormatException">
    /// Некорректное выражение, floating range кроме «*», пустой диапазон или пробельные символы по краям.
    /// </exception>
    public static PackageVersionRange Parse(string? text)
    {
        if (!PackageVersion.HasNoEdgeWhiteSpace(text))
        {
            throw new FormatException(
                $"Диапазон версий должен быть непустой строкой без пробельных символов по краям, получено: {DiagnosticText.Quote(text)}.");
        }

        if (text == AnyVersionText)
        {
            return All;
        }

        if (!VersionRange.TryParse(text, out var parsed))
        {
            throw new FormatException($"{DiagnosticText.Quote(text)} — не является корректным диапазоном версий NuGet.");
        }

        if (parsed.IsFloating)
        {
            throw new FormatException(
                $"{DiagnosticText.Quote(text)} — floating range; поддерживается только специальное значение \"{AnyVersionText}\".");
        }

        if (IsEmpty(parsed))
        {
            throw new FormatException($"{DiagnosticText.Quote(text)} — пустой диапазон: ни одна версия ему не удовлетворяет.");
        }

        return WithoutBounds(parsed) ? All : new PackageVersionRange(parsed);
    }

    /// <summary>
    /// Пробует парсить диапазон; <see langword="false"/> для любого значения, которое отклоняет <see cref="Parse"/>.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out PackageVersionRange? range)
    {
        range = null;
        if (!PackageVersion.HasNoEdgeWhiteSpace(text))
        {
            return false;
        }

        if (text == AnyVersionText)
        {
            range = All;
            return true;
        }

        if (!VersionRange.TryParse(text, out var parsed) || parsed.IsFloating || IsEmpty(parsed))
        {
            return false;
        }

        range = WithoutBounds(parsed) ? All : new PackageVersionRange(parsed);
        return true;
    }

    /// <summary>
    /// Диапазон из границ. Отсутствие границы — <see langword="null"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Диапазон пуст: ни одна версия ему не удовлетворяет.</exception>
    public static PackageVersionRange Create(
        PackageVersion? min,
        bool minInclusive,
        PackageVersion? max,
        bool maxInclusive)
    {
        if (IsEmpty(min, minInclusive, max, maxInclusive))
        {
            throw new ArgumentException(
                $"Диапазон [{Describe(min, minInclusive, max, maxInclusive)}] пуст: ни одна версия ему не удовлетворяет.");
        }

        // Без границ — это «любая версия», единый экземпляр.
        return min is null && max is null
            ? All
            : new PackageVersionRange(new VersionRange(
                min?.Value,
                minInclusive,
                max?.Value,
                maxInclusive,
                floatRange: null,
                originalString: null));
    }

    /// <summary>
    /// Диапазон «ровно эта версия»: «[1.0.0, 1.0.0]». Так фиксируются root-версии и pins.
    /// </summary>
    public static PackageVersionRange Exact(PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Create(version, minInclusive: true, version, maxInclusive: true);
    }

    /// <summary>
    /// Диапазон «не ниже этой версии»: «[1.0.0, )». Так читается bare version.
    /// </summary>
    public static PackageVersionRange AtLeast(PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Create(version, minInclusive: true, max: null, maxInclusive: false);
    }

    /// <summary>
    /// Проверяет принадлежность версии диапазону по правилам NuGet. Prerelease-версии не исключаются:
    /// «[1.0.0,2.0.0)» удовлетворяет 1.5.0-beta. Исключение prerelease — отдельная политика:
    /// <see cref="SatisfiesAsRoot"/> для root-диапазонов и <see cref="SatisfiesAsDependency"/> для диапазонов
    /// зависимостей.
    /// </summary>
    public bool Satisfies(PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return _range.Satisfies(version.Value);
    }

    /// <summary>
    /// Проверяет, может ли версия стать кандидатом на <b>root</b>-версию при заданной политике prerelease — для
    /// диапазонов из секций <c>packages</c> и <c>constraints</c> (ТЗ §7, §10.2 п.2: кандидаты root фильтруются
    /// собственным диапазоном, TFM и prerelease-политикой — тремя независимыми фильтрами). Стабильная версия проходит,
    /// если принадлежит диапазону; prerelease — если политика <see cref="PrereleasePolicy.Allowed"/>, без требования
    /// prerelease-границы: «*» (ТЗ §4.2 — «любая версия, допустимая остальными правилами») и «[1.0.0,)» допускают
    /// prerelease.
    /// </summary>
    /// <remarks>
    /// Правило иное, чем для диапазонов зависимостей (<see cref="SatisfiesAsDependency"/>): в
    /// <c>Directory.Packages.props</c> центральная версия root — точная, и restore принимает prerelease на этом месте;
    /// правило NuGet «prerelease рассматривается, только если диапазон его запрашивает» относится к диапазонам,
    /// которые сам пакет задаёт своим зависимостям. Для root, который одновременно транзитивен, и для дополнительных
    /// pins способ применения решает Solver (задачи 2–3).
    /// </remarks>
    public bool SatisfiesAsRoot(PackageVersion version, PrereleasePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Satisfies(version) && policy.Allows(version);
    }

    /// <summary>
    /// Проверяет, может ли версия стать кандидатом на версию <b>зависимости</b> при заданной политике prerelease —
    /// так же, как NuGet решает, рассматривать ли prerelease для пакета: стабильная версия проходит, если
    /// удовлетворяет диапазону; prerelease-версия — только если политика <see cref="PrereleasePolicy.Allowed"/> и
    /// диапазон запрашивает prerelease (<see cref="HasPrereleaseBounds"/>). Для диапазонов, которые выбранные версии
    /// пакетов задают своим зависимостям (dependency groups).
    /// </summary>
    /// <remarks>
    /// При <see cref="PrereleasePolicy.Disallowed"/> prerelease не проходит никогда (ТЗ §4.1). При
    /// <see cref="PrereleasePolicy.Allowed"/> prerelease не проходит для диапазона без prerelease-границ, потому что
    /// restore такую версию не рассмотрит: «[1.0.0,2.0.0)» от родителя + только 1.5.0-beta даёт в restore NU1103.
    /// </remarks>
    public bool SatisfiesAsDependency(PackageVersion version, PrereleasePolicy policy) =>
        Satisfies(version) && (!version.IsPrerelease || (policy == PrereleasePolicy.Allowed && HasPrereleaseBounds));

    /// <summary>
    /// Пересечение с другим диапазоном или <see langword="null"/>, если пересечение пусто.
    /// </summary>
    /// <remarks>
    /// Нижняя граница результата — большая из нижних, верхняя — меньшая из верхних; при равенстве границ
    /// включительность объединяется по «и». Публичной проверки ширины диапазона у NuGet нет (HasValidRange
    /// внутренний), поэтому пустота определяется здесь: границы совпали, но хотя бы одна исключена, либо нижняя
    /// выше верхней. Публичный <c>VersionRange.CommonSubSet</c> для пустого пересечения возвращает
    /// <c>VersionRange.None</c>, а для пустого набора — тоже <c>None</c>; собственная реализация сверена с ним
    /// тестами.
    /// </remarks>
    public PackageVersionRange? IntersectWith(PackageVersionRange other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return IntersectCore(this, other);
    }

    /// <summary>
    /// Пересечение набора диапазонов или <see langword="null"/>, если оно пусто. Пустой набор пересекается
    /// в <see cref="All"/>.
    /// </summary>
    public static PackageVersionRange? IntersectAll(IEnumerable<PackageVersionRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);

        PackageVersionRange? result = All;
        foreach (var range in ranges)
        {
            ArgumentNullException.ThrowIfNull(range, nameof(ranges));
            result = IntersectCore(result, range);
            if (result is null)
            {
                return null;
            }
        }

        return result;
    }

    /// <inheritdoc />
    public bool Equals(PackageVersionRange? other) =>
        other is not null
        && IsMinInclusive == other.IsMinInclusive
        && IsMaxInclusive == other.IsMaxInclusive
        && Equals(MinVersion, other.MinVersion)
        && Equals(MaxVersion, other.MaxVersion);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PackageVersionRange other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(MinVersion, IsMinInclusive, MaxVersion, IsMaxInclusive);

    /// <summary>
    /// Каноническая строка диапазона: нормализованные версии границ, release-метки в нижнем регистре и пробел
    /// после запятой — «[2.10.0, )», «(, 3.0.0)», «[2.10.0, 2.10.0]», «(, )». Равные диапазоны всегда печатаются
    /// одинаково: равенство границ делегировано NuGet, а он сравнивает release-метки без учёта регистра, тогда
    /// как <c>VersionRange.ToString()</c> сохраняет их исходный регистр.
    /// </summary>
    public override string ToString() => Describe(MinVersion, IsMinInclusive, MaxVersion, IsMaxInclusive);

    public static bool operator ==(PackageVersionRange? left, PackageVersionRange? right) =>
        left?.Equals(right) ?? right is null;

    public static bool operator !=(PackageVersionRange? left, PackageVersionRange? right) => !(left == right);

    private static bool WithoutBounds(VersionRange range) => !range.HasLowerBound && !range.HasUpperBound;

    /// <summary>Наименьшая из существующих стабильных версий.</summary>
    private static NuGetVersion Zero => new(0, 0, 0, 0);

    /// <summary>
    /// Наименьшая стабильная версия в пределах нижней границы: после стабильной exclusive-границы — следующая за ней
    /// стабильная; после prerelease-границы (любой) — стабильная с теми же числами, она всегда выше prerelease.
    /// </summary>
    private static NuGetVersion? LowestStableFrom(NuGetVersion minimum, bool inclusive)
    {
        if (minimum.IsPrerelease)
        {
            return new NuGetVersion(minimum.Major, minimum.Minor, minimum.Patch, Math.Max(minimum.Revision, 0));
        }

        return inclusive ? minimum : NextStable(minimum);
    }

    /// <summary>Стабильная версия, ближайшая следующая за стабильной; <see langword="null"/>, если выше версий нет.</summary>
    private static NuGetVersion? NextStable(NuGetVersion version)
    {
        var revision = Math.Max(version.Revision, 0);
        if (revision < int.MaxValue)
        {
            return new NuGetVersion(version.Major, version.Minor, version.Patch, revision + 1);
        }

        if (version.Patch < int.MaxValue)
        {
            return new NuGetVersion(version.Major, version.Minor, version.Patch + 1, 0);
        }

        if (version.Minor < int.MaxValue)
        {
            return new NuGetVersion(version.Major, version.Minor + 1, 0, 0);
        }

        return version.Major < int.MaxValue ? new NuGetVersion(version.Major + 1, 0, 0, 0) : null;
    }

    private static bool IsEmpty(VersionRange range) =>
        IsEmpty(
            range.HasLowerBound ? PackageVersion.FromNuGetVersion(range.MinVersion) : null,
            range.IsMinInclusive,
            range.HasUpperBound ? PackageVersion.FromNuGetVersion(range.MaxVersion) : null,
            range.IsMaxInclusive);

    private static bool IsEmpty(PackageVersion? min, bool minInclusive, PackageVersion? max, bool maxInclusive)
    {
        if (min is null || max is null)
        {
            return false;
        }

        var comparison = min.CompareTo(max);
        return comparison > 0 || (comparison == 0 && !(minInclusive && maxInclusive));
    }

    private static PackageVersionRange? IntersectCore(PackageVersionRange left, PackageVersionRange right)
    {
        PackageVersion? min;
        bool minInclusive;
        if (!left.HasMinimum)
        {
            (min, minInclusive) = (right.MinVersion, right.IsMinInclusive);
        }
        else if (!right.HasMinimum)
        {
            (min, minInclusive) = (left.MinVersion, left.IsMinInclusive);
        }
        else
        {
            var comparison = left.MinVersion!.CompareTo(right.MinVersion!);
            if (comparison == 0)
            {
                (min, minInclusive) = (left.MinVersion, left.IsMinInclusive && right.IsMinInclusive);
            }
            else
            {
                var lower = comparison > 0 ? left : right;
                (min, minInclusive) = (lower.MinVersion, lower.IsMinInclusive);
            }
        }

        PackageVersion? max;
        bool maxInclusive;
        if (!left.HasMaximum)
        {
            (max, maxInclusive) = (right.MaxVersion, right.IsMaxInclusive);
        }
        else if (!right.HasMaximum)
        {
            (max, maxInclusive) = (left.MaxVersion, left.IsMaxInclusive);
        }
        else
        {
            var comparison = left.MaxVersion!.CompareTo(right.MaxVersion!);
            if (comparison == 0)
            {
                (max, maxInclusive) = (left.MaxVersion, left.IsMaxInclusive && right.IsMaxInclusive);
            }
            else
            {
                var upper = comparison < 0 ? left : right;
                (max, maxInclusive) = (upper.MaxVersion, upper.IsMaxInclusive);
            }
        }

        if (IsEmpty(min, minInclusive, max, maxInclusive))
        {
            return null;
        }

        if (min is null && max is null)
        {
            return All;
        }

        return new PackageVersionRange(new VersionRange(
            min?.Value,
            minInclusive,
            max?.Value,
            maxInclusive,
            floatRange: null,
            originalString: null));
    }

    private static string Describe(PackageVersion? min, bool minInclusive, PackageVersion? max, bool maxInclusive) =>
        $"{(minInclusive ? '[' : '(')}{min?.ToNormalizedString() ?? ""}, {max?.ToNormalizedString() ?? ""}{(maxInclusive ? ']' : ')')}";
}
