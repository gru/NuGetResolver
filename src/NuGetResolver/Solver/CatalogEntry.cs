using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Одна запись каталога результата (ТЗ §5, §10.1): обязательная запись <see cref="Root"/> либо дополнительный
/// <see cref="Pin"/>. Версии — только конкретные, без floating; ровно одна запись на ID, стабильный порядок ID
/// задаёт сборка результата. Наследники — закрытое множество.
/// </summary>
public abstract record CatalogEntry
{
    /// <summary>ID пакета: у root — написание секции <c>packages</c>, у pin — написание индекса пакета в выбранном источнике.</summary>
    public abstract PackageId Id { get; init; }

    /// <summary>Выбранная версия — та, что хранится в индексе источника.</summary>
    public abstract PackageVersion Version { get; init; }

    /// <summary>Обязательная запись (root) или дополнительный pin.</summary>
    public abstract FixedVersionKind Kind { get; }

    /// <summary>
    /// Обязательная запись каталога: root с выбранной версией и её рангом свежести (ТЗ §7).
    /// </summary>
    /// <param name="Id">ID в написании секции <c>packages</c>.</param>
    /// <param name="Version">Выбранная версия root.</param>
    /// <param name="Rank">Ранг свежести: 0 — самый свежий пригодный кандидат root, 1 — предыдущий и т. д.</param>
    public sealed record Root(PackageId Id, PackageVersion Version, int Rank) : CatalogEntry
    {
        /// <inheritdoc />
        public override FixedVersionKind Kind => FixedVersionKind.Root;
    }

    /// <summary>
    /// Дополнительный pin: центральная версия пакета, не входящего в <c>packages</c>, с доказательством необходимости
    /// (ТЗ §6.3, §6.4). Сам по себе корневой зависимостью не является: пакет достигается из roots.
    /// </summary>
    /// <param name="Id">ID в написании индекса пакета в выбранном источнике.</param>
    /// <param name="Version">Закреплённая версия.</param>
    /// <param name="Justification">Обоснование необходимости.</param>
    public sealed record Pin(PackageId Id, PackageVersion Version, PinJustification Justification) : CatalogEntry
    {
        /// <inheritdoc />
        public override FixedVersionKind Kind => FixedVersionKind.Pin;
    }
}

/// <summary>
/// Почему добавлен дополнительный pin (ТЗ §6.3): по приоритету — пользовательское ограничение, отклоняемый цикл,
/// конфликт диапазонов зависимостей, отсутствие естественного графа.
/// </summary>
public enum PinReasonKind
{
    /// <summary>Без pin-а достигнутый пакет нарушает условное ограничение секции <c>constraints</c> (ConstraintViolated на самом пакете).</summary>
    UserConstraint = 0,

    /// <summary>Без pin-а граф содержит цикл, который стандартный restore отклоняет (NU1108).</summary>
    CycleRejected = 1,

    /// <summary>Без pin-а нарушены диапазоны зависимостей или иные правила §6.1.</summary>
    DependencyConflict = 2,

    /// <summary>Без pin-а естественного графа нет (нет неподвижной точки естественного выбора).</summary>
    NoNaturalGraph = 3,
}

/// <summary>
/// Обоснование дополнительного pin (ТЗ §6.3: «допустимы только при доказанной необходимости и должны объясняться»).
/// </summary>
/// <param name="Kind">Причина по приоритету.</param>
/// <param name="Proven">
/// Необходимость доказана: без pin-а разрешение сошлось с нарушениями, итог которых «Разрешение невозможно», либо
/// доказанно не имеет естественного графа. <see langword="false"/>, когда удаление pin-а дало неопределённость
/// из-за неполноты, остановилось по пределу или сошлось с нарушениями, которые сами не доказаны из-за неполноты
/// (их итог «Разрешение не подтверждено из-за неполноты метаданных»): в возможном мире, где недостающие данные на
/// месте, граф без pin-а мог бы быть допустим. При <see langword="false"/> диагностика называет причину.
/// </param>
/// <param name="WithoutPin">
/// Нарушения графа без этого pin-а — как их построило разрешение, с итогом «невозможно» у доказанной необходимости и
/// «не подтверждено из-за неполноты» у недоказанной (по нарушениям без pin-а); пусто, если без pin-а нет неподвижной
/// точки, разрешение остановлено по пределу или неопределённо.
/// </param>
/// <param name="Diagnostic">Диагностика <see cref="DiagnosticCode.PinAdded"/>, Info.</param>
public sealed record PinJustification(PinReasonKind Kind, bool Proven, IReadOnlyList<RuleViolation> WithoutPin, Diagnostic Diagnostic)
{
    /// <summary>Равенство по содержимому: нарушения — по элементам.</summary>
    public bool Equals(PinJustification? other) =>
        other is not null
        && Kind == other.Kind
        && Proven == other.Proven
        && WithoutPin.SequenceEqual(other.WithoutPin)
        && Diagnostic.Equals(other.Diagnostic);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Kind, Proven, Diagnostic);
}
