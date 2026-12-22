using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Сценарии естественного разрешения (ТЗ §13: T05, T09, T11, T13, T14; ТЗ §6.2, §6.4) — билдеры синтетических
/// репозиториев. Сценарии с JSON-фикстурой собраны здесь и записаны в те же файлы каталога фикстур (равенство
/// проверяет <see cref="BuilderMatchesFixtureTests"/>); мелкие вариации — параметрами билдеров.
/// </summary>
/// <remarks>
/// Все сценарии — для целевого TFM net8.0 и запрещающей политики prerelease, если не указано иное: умолчания
/// <see cref="SnapshotBuilder"/> дают каждой версии совместимые assets и подтверждённую доступность.
/// </remarks>
internal static class NaturalResolutionScenarios
{
    // ---- T05: транзитивный C разрешился в 3.0.0, constraint-only C ≥ 2.0.0 (фикстура t05-constraint-satisfied-naturally.json) ----

    /// <summary>A 1.0.0 → C ≥ 3.0.0; C: 1.0.0, 2.0.0, 3.0.0.</summary>
    public static SnapshotBuilder T05() =>
        new SnapshotBuilder("net8.0", snapshotId: "t05-constraint-satisfied")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("PackageC", "[3.0.0,)")))
            .Package("PackageC", p => p.Versions("1.0.0", "2.0.0", "3.0.0"));

    // ---- T09: ромб с пересекающимися диапазонами (фикстура t09-diamond-intersecting.json — EquivalentBuilders.T09) ----

    /// <summary>
    /// Ромб: A → B ≥ 1.0.0 и C ≥ 1.0.0; B 1.0.0 → D [1.0.0,2.0.0); C 1.0.0 → D [1.5.0,); D ∈ {1.0.0, 1.5.0, 2.0.0}.
    /// Необязательные настройки меняют версии A и D 1.5.0 и добавляют пакеты — для явно заданных графов валидатора.
    /// </summary>
    public static SnapshotBuilder Diamond(Action<VersionBuilder>? a = null, Action<VersionBuilder>? d15 = null, Action<SnapshotBuilder>? more = null)
    {
        SnapshotBuilder builder = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v =>
            {
                v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)");
                a?.Invoke(v);
            }).Version("2.0.0"))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)")))
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.5.0,)")))
            .Package("D", p => p.Versions("1.0.0", "2.0.0").Version("1.5.0", d15));
        more?.Invoke(builder);
        return builder;
    }

    /// <summary>
    /// Ромб, на котором минимум пересечения отличим от максимума и от минимума любого одного диапазона:
    /// B 1.0.0 → D [1.0.0,2.0.0), C 1.0.0 → D [1.5.0,), D ∈ {1.0.0, 1.5.0, 1.8.0, 2.0.0, 2.5.0} — в пересечении
    /// [1.5.0,2.0.0) две версии: 1.5.0 и 1.8.0.
    /// </summary>
    public static SnapshotBuilder WideDiamond() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)")))
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.5.0,)")))
            .Package("D", p => p.Versions("1.0.0", "1.5.0", "1.8.0", "2.0.0", "2.5.0"));

    // ---- T11: изменение B меняет зависимости C/D (фикстура t11-pin-b-changes-graph.json) ----

    /// <summary>A 1.0.0 → B ≥ 1.0.0; B 1.0.0 → C ≥ 1.0.0; B 2.0.0 → D ≥ 1.0.0; C: 1.0.0, 1.5.0; D: 1.0.0, 2.0.0.</summary>
    public static SnapshotBuilder T11() =>
        new SnapshotBuilder("net8.0", snapshotId: "t11-pin-b")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("PackageB", "[1.0.0,)")))
            .Package("PackageB", p => p
                .Version("1.0.0", v => v.DependsOn("PackageC", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("PackageD", "[1.0.0,)")))
            .Package("PackageC", p => p.Versions("1.0.0", "1.5.0"))
            .Package("PackageD", p => p.Versions("1.0.0", "2.0.0"));

    /// <summary>
    /// Пример ТЗ §6.4: A 1.0.0 зависит от B ≥ 1.0.0; B 1.0.0 зависит от C ≥ 1.0.0; B 2.0.0 зависит от C ≥ 3.0.0;
    /// ограничения: B ≥ 2.0.0 и C ≥ 2.0.0 (секция constraints теста); C: 1.0.0, 2.0.0, 3.0.0.
    /// </summary>
    public static SnapshotBuilder Spec64Example() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("C", "[3.0.0,)")))
            .Package("C", p => p.Versions("1.0.0", "2.0.0", "3.0.0"));

    // ---- T13: root одновременно транзитивен (фикстура t13-root-also-transitive.json) ----

    /// <summary>A: 1.0.0, 2.0.0, 3.0.0 без зависимостей; B 1.0.0 → A ≥ 1.0.0; B 2.0.0 → A ≥ 3.0.0.</summary>
    public static SnapshotBuilder T13() =>
        new SnapshotBuilder("net8.0", snapshotId: "t13-root-transitive")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p.Versions("1.0.0", "2.0.0", "3.0.0"))
            .Package("PackageB", p => p
                .Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("PackageA", "[3.0.0,)")));

    // ---- T14: циклы и повторные состояния ----

    /// <summary>Доброкачественный цикл (фикстура t14-benign-cycle.json): X → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0; B 1.0.0 → A ≥ 1.0.0; A, B: 1.0.0, 2.0.0 (2.0.0 без зависимостей).</summary>
    public static SnapshotBuilder T14BenignCycle() =>
        new SnapshotBuilder("net8.0", snapshotId: "t14-benign-cycle")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageX", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)")))
            .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("PackageB", "[1.0.0,)")).Version("2.0.0"))
            .Package("PackageB", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)")).Version("2.0.0"));

    /// <summary>
    /// Расходящийся цикл из Hazards (фикстура t14-divergent-cycle.json): X → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0;
    /// A 2.0.0 → B ≥ 2.0.0; B 1.0.0 → A ≥ 2.0.0; B 2.0.0 без зависимостей. Наивный пересчёт «минимум пересечения
    /// активных диапазонов» зацикливается: A1B1 → A2B1 → A2B2 → A1B2 → A1B1 → …; неподвижной точки нет.
    /// Необязательные настройки меняют блоки пакетов A, B и X (вариации неполноты).
    /// </summary>
    public static SnapshotBuilder T14DivergentCycle(Action<PackageBuilder>? packageA = null, Action<PackageBuilder>? packageX = null, Action<PackageBuilder>? packageB = null) =>
        new SnapshotBuilder("net8.0", snapshotId: "t14-divergent-cycle")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageX", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)"));
                packageX?.Invoke(p);
            })
            .Package("PackageA", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("PackageB", "[1.0.0,)"))
                    .Version("2.0.0", v => v.DependsOn("PackageB", "[2.0.0,)"));
                packageA?.Invoke(p);
            })
            .Package("PackageB", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("PackageA", "[2.0.0,)"))
                    .Version("2.0.0");
                packageB?.Invoke(p);
            });

    /// <summary>
    /// Осцилляция при существующей неподвижной точке (фикстура t14-cycle-with-fixed-point.json): X → A ≥ 1.0.0;
    /// A 1.0.0 → B ≥ 1.0.0; A 2.0.0 → B ≥ 2.0.0; A 3.0.0 → B ≥ 3.0.0; B 1.0.0 → A ≥ 2.0.0; B 2.0.0 → A ≥ 1.0.0;
    /// B 3.0.0 → A ≥ 3.0.0. Итерация зацикливается на A1B1 → A2B1 → A2B2 → A1B2 → A1B1, а неподвижная точка
    /// {A 3.0.0, B 3.0.0} существует — её находит только полный поиск.
    /// </summary>
    public static SnapshotBuilder T14CycleWithFixedPoint() =>
        new SnapshotBuilder("net8.0", snapshotId: "t14-cycle-with-fixed-point")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageX", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)")))
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.DependsOn("PackageB", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("PackageB", "[2.0.0,)"))
                .Version("3.0.0", v => v.DependsOn("PackageB", "[3.0.0,)")))
            .Package("PackageB", p => p
                .Version("1.0.0", v => v.DependsOn("PackageA", "[2.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("PackageA", "[1.0.0,)"))
                .Version("3.0.0", v => v.DependsOn("PackageA", "[3.0.0,)")));

    /// <summary>
    /// Две неподвижные точки (фикстура t14-two-fixed-points.json): X → A ≥ 1.0.0 и B ≥ 1.0.0; A 1.0.0 → B ≥ 2.0.0;
    /// B 1.0.0 → A ≥ 2.0.0; A 2.0.0 и B 2.0.0 без зависимостей. Неподвижные точки — {A 1.0.0, B 2.0.0} и {A 2.0.0, B 1.0.0}.
    /// </summary>
    public static SnapshotBuilder T14TwoFixedPoints() =>
        new SnapshotBuilder("net8.0", snapshotId: "t14-two-fixed-points")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageX", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)").DependsOn("PackageB", "[1.0.0,)")))
            .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("PackageB", "[2.0.0,)")).Version("2.0.0"))
            .Package("PackageB", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[2.0.0,)")).Version("2.0.0"));

    /// <summary>
    /// Разрешённая неподвижная точка против неразрешённого узла (фикстура t14-resolved-vs-unresolved.json):
    /// X → A ≥ 1.0.0 и B ≥ 2.0.0; A 1.0.0 → B [1.0.0,2.0.0); A 2.0.0 без зависимостей; B 1.0.0 без зависимостей;
    /// B 2.0.0 → A ≥ 2.0.0. Итерация даёт A1B2 → (A 2.0.0, B неразрешён) → A1B2 → …; из двух неподвижных точек —
    /// {A 2.0.0, B 2.0.0} и {A 1.0.0, B неразрешён} — первая разрешена полностью и предпочтительна.
    /// </summary>
    public static SnapshotBuilder T14ResolvedVsUnresolved() =>
        new SnapshotBuilder("net8.0", snapshotId: "t14-resolved-vs-unresolved")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageX", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)").DependsOn("PackageB", "[2.0.0,)")))
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.DependsOn("PackageB", "[1.0.0,2.0.0)"))
                .Version("2.0.0"))
            .Package("PackageB", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("PackageA", "[2.0.0,)")));

    /// <summary>
    /// Неподвижная точка с циклом, который restore отклонит, против ациклической: X → A ≥ 1.0.0 и B ≥ 1.0.0;
    /// A 1.0.0 → B ≥ 2.0.0; A 2.0.0 без зависимостей; B 1.0.0 → A ≥ 2.0.0; B 2.0.0 → A ≥ 1.0.0.
    /// Неподвижные точки: {A 2.0.0, B 1.0.0} — ациклическая (B 1.0.0 → A 2.0.0); {A 1.0.0, B 2.0.0} — цикл A ↔ B
    /// без закреплённых членов. Обе разрешены полностью; ациклическая предпочтительнее по цели поиска.
    /// </summary>
    public static SnapshotBuilder AcyclicVersusCycle() =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[2.0.0,)")).Version("2.0.0"))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("A", "[1.0.0,)")));

    /// <summary>
    /// Синхронная итерация сходится к неподвижной точке с отклоняемым циклом из трёх узлов, а вторая неподвижная
    /// точка — с циклом из двух узлов — лучше по цели поиска: X → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0; A 2.0.0 → B ≥ 2.0.0;
    /// B 1.0.0 → C ≥ 1.0.0; B 2.0.0 → A ≥ 2.0.0; C 1.0.0 → A ≥ 1.0.0. Неподвижные точки: {A 1.0.0, B 1.0.0, C 1.0.0}
    /// (цикл A → B → C → A, три узла) и {A 2.0.0, B 2.0.0} (цикл A ↔ B, два узла; C не достигнут).
    /// </summary>
    public static SnapshotBuilder RejectedThreeCycleVersusTwoCycle() =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("B", "[2.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")))
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")));

    /// <summary>
    /// «Запасной выход» из осцилляции (контрпример ALG-R2-1): X → A ≥ 1.0.0; A 1.0.0 → C ≥ 1.0.0; C 1.0.0 без
    /// зависимостей; C 2.0.0 → A ≥ 2.0.0; у A только 1.0.0. Судьба версии C 1.0.0 решает, есть ли естественный граф:
    /// доступная — есть ({A 1.0.0, C 1.0.0}); подтверждённо недоступная — доказанно нет; непроверенная — неизвестно.
    /// </summary>
    /// <param name="escapeVersion">Настройка версии C 1.0.0 (доступность).</param>
    public static SnapshotBuilder EscapeCycle(Action<VersionBuilder> escapeVersion) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p
                .Version("1.0.0", escapeVersion)
                .Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")));

    /// <summary>
    /// Кольцо из <paramref name="size"/> пакетов — обобщение расходящегося цикла: X → P0 ≥ 1.0.0; для каждого
    /// i &lt; size−1: Pi 1.0.0 → P(i+1) ≥ 1.0.0, Pi 2.0.0 → P(i+1) ≥ 2.0.0; у последнего P(size−1) 1.0.0 → P0 ≥ 2.0.0,
    /// а 2.0.0 без зависимостей. При size = 2 это в точности фикстура t14-divergent-cycle (с другими ID).
    /// </summary>
    public static SnapshotBuilder DivergentRing(int size)
    {
        var builder = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)")));
        for (var i = 0; i < size; i++)
        {
            var next = $"P{(i + 1) % size}";
            var last = i == size - 1;
            builder.Package($"P{i}", p => p
                .Version("1.0.0", v => v.DependsOn(next, last ? "[2.0.0,)" : "[1.0.0,)"))
                .Version("2.0.0", v =>
                {
                    if (!last)
                    {
                        v.DependsOn(next, "[2.0.0,)");
                    }
                }));
        }

        return builder;
    }

    // ---- Pins: не создают корневую зависимость ----

    /// <summary>
    /// Pin достигается в переходном состоянии и становится недостижимым в неподвижной точке: X → A ≥ 1.0.0 и Y ≥ 1.0.0;
    /// A 1.0.0 → P ≥ 1.0.0; A 2.0.0 без зависимостей; Y 1.0.0 → A ≥ 2.0.0; P: 1.0.0, 2.0.0. С pin P 1.0.0 траектория
    /// X → {A 1.0.0, Y 1.0.0} → {A 1.0.0, Y 1.0.0, P 1.0.0} → {A 2.0.0, Y 1.0.0, P 1.0.0} → {A 2.0.0, Y 1.0.0} → та же:
    /// значения natural-пакетов в двух последних различных состояниях совпадают, меняется только достижимость pin.
    /// </summary>
    public static SnapshotBuilder PinBecomingUnreachable() =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("Y", "[1.0.0,)")))
            .Package("Y", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")).Version("2.0.0"))
            .Package("P", p => p.Versions("1.0.0", "2.0.0"));

    /// <summary>
    /// Один ID в разных регистрах: в требованиях «packagea» и «PackageB», в фиксированных версиях «PACKAGEA» и
    /// «packageb», в метаданных пакет объявлен как «PackageA» и «PACKAGEB», а зависимости ссылаются как «PACKAGEB» и
    /// «PackageA». Оба — roots, цикл A ↔ B.
    /// </summary>
    public static SnapshotBuilder MixedCaseIds() =>
        new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("2.0.0", v => v.DependsOn("PACKAGEB", "[1.0.0,)")))
            .Package("PACKAGEB", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[2.0.0,)")));
}
