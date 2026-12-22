using System.Globalization;
using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Билдеры синтетических репозиториев для поиска по версиям roots и pins (задача 3; ТЗ §6.3 — таблица условных
/// ограничений, §6.4 — пример минимизации pins, §7 — пример различия <c>minimal</c> и <c>latest</c>, §9.5 —
/// непроверенная доступность, §12 — статусы, §13 — T01, T03, T04, T06, T07, T08, T10, T12, T14, T17, T19, T26).
/// Сценарии с JSON-фикстурой собраны здесь и записаны в те же файлы каталога фикстур (равенство проверяет
/// <see cref="BuilderMatchesFixtureTests"/>); вариации сценариев и мелкие конструкции — параметрами и билдерами
/// без файлов.
/// </summary>
/// <remarks>
/// <para>Все сценарии — для целевого TFM net8.0 и запрещающей политики prerelease, если в тесте не задано иное.
/// Умолчания <see cref="SnapshotBuilder"/> совпадают с умолчаниями записи версии в JSON-фикстуре: группы нет
/// (NoDependencies), assets — <c>lib</c>/net8.0, доступность подтверждена (<c>Available</c>, HTTP 206, одна попытка).</para>
/// <para>Требования запуска (roots, constraints, стратегия) — не часть репозитория: их задаёт тест через
/// <c>TestRequirements</c>. Ниже в комментариях записаны запуски, для которых репозиторий предназначен.</para>
/// <para>Фикстуры <c>t19-…</c> — случаи строки «—» таблицы тестов задачи 3 и T19: непроверенная (<c>Unknown</c>, без
/// метаданных) версия транзитивного пакета как кандидат в pin (ТЗ §9.5 последний абзац, §10.2 п. 2; T19, T34, T38).</para>
/// </remarks>
internal static class SearchFixtureScenarios
{
    // ---- Имена файлов фикстур каталога ----

    /// <summary>Фикстура T01 — root без зависимостей.</summary>
    public const string T01Fixture = "t01-root-no-dependencies.json";

    /// <summary>Фикстура T03 — ID в packages и constraints в разном регистре.</summary>
    public const string T03Fixture = "t03-root-in-both-sections.json";

    /// <summary>Фикстура T04 — constraint-only пакет отсутствует в репозитории.</summary>
    public const string T04Fixture = "t04-constraint-only-absent.json";

    /// <summary>Фикстура T06 — pin на минимальную требуемую версию.</summary>
    public const string T06Fixture = "t06-pin-c-minimum.json";

    /// <summary>Фикстура T07 — требуемая минимальная версия отсутствует.</summary>
    public const string T07Fixture = "t07-required-minimum-missing.json";

    /// <summary>Фикстура T08 — конфликтующий верхний диапазон родителя.</summary>
    public const string T08Fixture = "t08-conflicting-upper-bound.json";

    /// <summary>Фикстура T10 — ромб с несовместимыми диапазонами.</summary>
    public const string T10Fixture = "t10-diamond-incompatible.json";

    /// <summary>Фикстура T12 — пример ТЗ §6.4: pin B снимает нужду в pin C.</summary>
    public const string T12Fixture = "t12-pin-b-removes-pin-c.json";

    /// <summary>Фикстура T14 — взаимный цикл принимается только парой pins.</summary>
    public const string T14PinPairFixture = "t14-pin-pair-mutual-cycle.json";

    /// <summary>Фикстура T17 — пример ТЗ §7: minimal против latest.</summary>
    public const string T17Fixture = "t17-minimal-vs-latest.json";

    /// <summary>Фикстура T19 — неполные метаданные и неподтверждённая доступность (статусы).</summary>
    public const string T19Fixture = "t19-unknown-availability.json";

    /// <summary>Фикстура T19 — непроверенные версии как кандидаты в pins (ALG-R1-1, SPEC-R1-1, FUTURE-R1-1).</summary>
    public const string T19PinCandidatesFixture = "t19-unverified-pin-candidates.json";

    /// <summary>Фикстура T26 — малое хранилище для сверки с эталонным полным перебором.</summary>
    public const string T26Fixture = "t26-search-oracle.json";

    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- Сценарии с JSON-фикстурой (ТЗ §13) ----

    // ---- T01: root без зависимостей, несколько версий (фикстура t01-root-no-dependencies.json) ----

    /// <summary>
    /// A: 1.0.0, 2.9.0, 2.10.0 — без зависимостей. Запуски: A *; A [1.0.0,2.10.0); A [2.9.0]; A [3.0.0,).
    /// 2.10.0 &gt; 2.9.0 по NuGet — сравнение строк здесь дало бы обратный порядок.
    /// </summary>
    public static SnapshotBuilder T01() =>
        Builder("t01-root")
            .Package("A", p => p.Versions("1.0.0", "2.9.0", "2.10.0"));

    // ---- T03: один ID в packages и constraints в разном регистре (фикстура t03-root-in-both-sections.json) ----

    /// <summary>
    /// PackageA: 1.0.0, 2.10.0, 3.0.0; B 1.0.0 → PACKAGEA [1.0.0,) — та же запись PackageA в верхнем регистре.
    /// Запуски с одним root: packages packagea [1.0.0,3.0.0) и constraints PackageA [2.10.0,) (пересечение даёт
    /// одну запись 2.10.0); packages packagea [1.0.0,2.0.0) и constraints PACKAGEA [3.0.0,) (пересечение пусто).
    /// </summary>
    public static SnapshotBuilder T03() =>
        Builder("t03-both-sections")
            .Package("PackageA", p => p.Versions("1.0.0", "2.10.0", "3.0.0"))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("PACKAGEA", "[1.0.0,)")));

    // ---- T04: constraint-only отсутствует в графе (фикстура t04-constraint-only-absent.json) ----

    /// <summary>
    /// Только A 1.0.0 без зависимостей. Запуск: A *, constraints Zzz [2.10.0,) — Zzz нет в репозитории вовсе:
    /// пакет не запрашивается у snapshot и не попадает в каталог.
    /// </summary>
    public static SnapshotBuilder T04() =>
        Builder("t04-absent")
            .Package("A", p => p.Version("1.0.0"));

    // ---- T06: транзитивный C = 2.0.0, требуется C ≥ 2.10.0 (фикстура t06-pin-c-minimum.json; ТЗ §6.3 строка 3) ----

    /// <summary>A 1.0.0 → C [2.0.0,); C: 2.0.0, 2.10.0, 2.11.0. Запуск: A *, constraints C [2.10.0,) → pin C 2.10.0.</summary>
    public static SnapshotBuilder T06() =>
        Builder("t06-pin-c")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p.Versions("2.0.0", "2.10.0", "2.11.0"));

    // ---- T07: требуемая минимальная версия отсутствует (фикстура t07-required-minimum-missing.json; ТЗ §6.3 строка 4) ----

    /// <summary>
    /// A 1.0.0 → C [2.0.0,); C: 2.0.0, 2.11.0 — версии 2.10.0 нет. Запуск: A *, constraints C [2.10.0,) → следующая
    /// минимальная допустимая, pin C 2.11.0.
    /// </summary>
    /// <param name="conflict">
    /// Заменить диапазон зависимости на C [2.0.0,2.5.0): пересечение с constraints C [2.10.0,) пусто, другие версии
    /// родителя и пакета отсутствуют — доказанный конфликт (диагностика обоих диапазонов).
    /// </param>
    public static SnapshotBuilder T07(bool conflict = false) =>
        Builder("t07-minimum-missing")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", conflict ? "[2.0.0,2.5.0)" : "[2.0.0,)")))
            .Package("C", p => p.Versions("2.0.0", "2.11.0"));

    // ---- T08: конфликтующий верхний диапазон (фикстура t08-conflicting-upper-bound.json; ТЗ §6.3 строки 5–6) ----

    /// <summary>
    /// A 3.0.0 → C [2.0.0,3.0.0), A 4.0.0 → C [2.0.0,2.5.0), A 5.0.0 → C [3.0.0,); C: 2.0.0, 2.10.0, 3.0.0.
    /// Запуски: A *, constraints C [2.10.0] → альтернативная версия родителя A 3.0.0 и pin C 2.10.0; A [5.0.0],
    /// constraints C [2.10.0] → Unsatisfiable (недопустимый downgrade не добавляется); A [4.0.0],
    /// constraints C [2.10.0] → пересечение диапазонов пусто.
    /// </summary>
    /// <param name="withAlternative">Добавить A 3.0.0 — версию родителя, совместимую с constraints C [2.10.0].</param>
    public static SnapshotBuilder T08(bool withAlternative = true) =>
        Builder("t08-upper-bound")
            .Package("A", p =>
            {
                if (withAlternative)
                {
                    p.Version("3.0.0", v => v.DependsOn("C", "[2.0.0,3.0.0)"));
                }

                p.Version("4.0.0", v => v.DependsOn("C", "[2.0.0,2.5.0)"))
                    .Version("5.0.0", v => v.DependsOn("C", "[3.0.0,)"));
            })
            .Package("C", p => p.Versions("2.0.0", "2.10.0", "3.0.0"));

    // ---- T10: ромб с несовместимыми диапазонами (фикстура t10-diamond-incompatible.json) ----

    /// <summary>
    /// A 1.0.0 → B [1.0.0,) и C [1.0.0,); B 1.0.0 → D [1.0.0,2.0.0); C 1.0.0 → D [2.0.0,); D: 1.0.0, 2.0.0.
    /// Пересечение диапазонов на D пусто — решений нет. Запуск: A * → Unsatisfiable.
    /// </summary>
    /// <param name="withAlternative">
    /// Добавить B 2.0.0 → D [2.0.0,): конфликт снимается pin-ом B 2.0.0 без пользовательского ограничения —
    /// pin допустим только при доказанной необходимости (ТЗ §6.3 последний абзац).
    /// </param>
    public static SnapshotBuilder T10(bool withAlternative = false) =>
        Builder("t10-diamond-incompatible")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)"));
                if (withAlternative)
                {
                    p.Version("2.0.0", v => v.DependsOn("D", "[2.0.0,)"));
                }
            })
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("D", "[2.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"));

    // ---- T12: изменение pin B естественно устраняет нужду в pin C (фикстура t12-pin-b-removes-pin-c.json; пример ТЗ §6.4) ----

    /// <summary>
    /// A 1.0.0 → B [1.0.0,); B 1.0.0 → C [1.0.0,); B 2.0.0 → C [3.0.0,); C: 1.0.0, 2.0.0, 3.0.0. Запуск: A *,
    /// constraints B [2.0.0,) и C [2.0.0,) → A 1.0.0 и pin B 2.0.0, C не пинится (естественно 3.0.0).
    /// </summary>
    public static SnapshotBuilder T12() =>
        Builder("t12-pin-b")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("C", "[3.0.0,)")))
            .Package("C", p => p.Versions("1.0.0", "2.0.0", "3.0.0"));

    // ---- T14: взаимный цикл P ↔ Q принимается только парой pins (фикстура t14-pin-pair-mutual-cycle.json) ----

    /// <summary>
    /// A 1.0.0 → Q [1.0.0,); Q 1.0.0 → P [3.0.0,), Q 2.0.0 → P [2.0.0,); P 1.0.0 → Q [1.0.0,2.0.0), P 2.0.0 → Q [2.0.0,),
    /// P 3.0.0 без зависимостей. Restore с центральным transitive pinning отклоняет простой цикл, среди членов
    /// которого меньше двух roots/pins. Запуск: A *, constraints P [2.0.0] → единственное решение — пара pins
    /// P 2.0.0 и Q 2.0.0: pin P 2.0.0 тянет Q [2.0.0,), а Q 2.0.0 тянет P [2.0.0,) — цикл P ↔ Q принимается лишь с
    /// двумя закреплёнными членами, с одним pin он отклоняется.
    /// </summary>
    public static SnapshotBuilder T14PinPair() =>
        Builder("t14-pin-pair")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("Q", "[1.0.0,)")))
            .Package("P", p => p
                .Version("1.0.0", v => v.DependsOn("Q", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.DependsOn("Q", "[2.0.0,)"))
                .Version("3.0.0"))
            .Package("Q", p => p
                .Version("1.0.0", v => v.DependsOn("P", "[3.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("P", "[2.0.0,)")));

    // ---- T17: minimal против latest — пример ТЗ §7 (фикстура t17-minimal-vs-latest.json) ----

    /// <summary>
    /// A 5.0.0 → C [2.0.0,); B 3.0.0 → C [3.0.0,), B 4.0.0 → E [1.0.0,); C: 2.0.0, 2.10.0, 3.0.0; E 1.0.0 — никаких
    /// других кандидатов. Запуск: roots A *, B *, constraints C [2.10.0,). minimal → A 5.0.0, B 3.0.0 без pins
    /// (C естественно 3.0.0); latest → A 5.0.0, B 4.0.0 и pin C 2.10.0.
    /// </summary>
    public static SnapshotBuilder T17() =>
        Builder("t17-strategies")
            .Package("A", p => p.Version("5.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("B", p => p
                .Version("3.0.0", v => v.DependsOn("C", "[3.0.0,)"))
                .Version("4.0.0", v => v.DependsOn("E", "[1.0.0,)")))
            .Package("C", p => p.Versions("2.0.0", "2.10.0", "3.0.0"))
            .Package("E", p => p.Version("1.0.0"));

    // ---- T19: неполные метаданные и неподтверждённая доступность (фикстура t19-unknown-availability.json; статусы ТЗ §12) ----

    /// <summary>
    /// Пять независимых запусков с одним root, по одному на состояние (ТЗ §9.4 п. 6, §9.5 последний абзац; T19, T34, T38):
    /// <list type="bullet">
    /// <item>R: 1.0.0 доступна, 2.0.0 — Unknown/TemporaryFailure после 3 попыток, HTTP 429 — непроверенная версия root
    /// выше выбранной (Feasible);</item>
    /// <item>T 1.0.0 → U [1.0.0,); U 1.0.0 — Unknown/NotChecked, 2.0.0 доступна — непроверенная версия транзитивного
    /// пакета ниже выбранной (Feasible);</item>
    /// <item>N 1.0.0 → V [1.0.0,); V 1.0.0 — Unknown/TemporaryFailure (3 попытки, HTTP 429) — нет ни одной
    /// подтверждённой версии (IncompleteMetadata);</item>
    /// <item>X 1.0.0 → W [1.0.0,); W 1.0.0 — подтверждённо Unavailable — все версии недоступны (Unsatisfiable);</item>
    /// <item>M 1.0.0 → K [1.0.0,); K 1.0.0 — записи метаданных нет (missing:NotCollected) (IncompleteMetadata).</item>
    /// </list>
    /// </summary>
    public static SnapshotBuilder T19() =>
        Builder("t19-incomplete")
            .Package("R", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429)))
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p
                .Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0"))
            .Package("N", p => p.Version("1.0.0", v => v.DependsOn("V", "[1.0.0,)")))
            .Package("V", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429)))
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("W", "[1.0.0,)")))
            .Package("W", p => p.Version("1.0.0", v => v.Unavailable()))
            .Package("M", p => p.Version("1.0.0", v => v.DependsOn("K", "[1.0.0,)")))
            .Package("K", p => p.Version("1.0.0", v => v.Missing()));

    // ---- T19: непроверенные версии как кандидаты в pins (фикстура t19-unverified-pin-candidates.json) ----

    /// <summary>
    /// Случаи строки «—» таблицы тестов задачи 3 (ALG-R1-1, SPEC-R1-1, FUTURE-R1-1): версия natural-пакета выше
    /// естественно выбранной — законный кандидат в pin, и её непроверенность не позволяет объявить ни Unsatisfiable,
    /// ни Optimal (ТЗ §9.5 последний абзац). По одному запуску на пакет-корень:
    /// <list type="bullet">
    /// <item>U1 *, constraints C1 [5.0.0,): B1 2.0.0 выше естественной, Unknown/TemporaryFailure — pin B1 2.0.0 снял бы
    /// требование к C1 (IncompleteMetadata);</item>
    /// <item>U2 *: pin U2B 2.0.0 (Unknown) заменил бы два pins U2Y 2.0.0 и U2Z 2.0.0 (Feasible);</item>
    /// <item>U3 *, constraints U3C [5.0.0,): то же, что U1, но метаданных версии нет (missing:NotCollected)
    /// (IncompleteMetadata);</item>
    /// <item>U4 *, constraints Zzz [5.0.0,): Zzz упомянут только в непроверенной версии U4B 2.0.0, в естественном графе
    /// его нет — пакет не запрашивается (Optimal, T04);</item>
    /// <item>S1 *, constraints S1C [2.10.0,): непроверенная 2.10.0 ниже найденного pin 2.11.0 (Feasible);
    /// S1 *, constraints S1C [2.10.0] — точное значение непроверено (IncompleteMetadata);</item>
    /// <item>S2 *, constraints S2C [2.10.0,): непроверенная версия — единственный допустимый pin (IncompleteMetadata);</item>
    /// <item>S3 *, constraints S3C [2.10.0,): метаданных pin-версии нет (Feasible);</item>
    /// <item>S5 *, constraints S5C [2.10.0,): контроль — 2.10.0 подтверждённо недоступна, неполноты нет (Optimal);</item>
    /// <item>S7 *: SQ не достигается — его непроверенная версия не влияет (Optimal);</item>
    /// <item>S8 *: SQ 1.0.0 неизвестна ниже выбранной (Feasible);</item>
    /// <item>S9 *: SQ 1.0.0 неизвестна, но вне диапазона [5.0.0,) «замороженного» родителя S9P 2.0.0 (Unsatisfiable);</item>
    /// <item>F1A *, F1B *: неполнота из домена root (F1A 2.0.0 Unknown) при конфликте без собственной неполноты
    /// (IncompleteMetadata, конфликты не доказаны).</item>
    /// </list>
    /// </summary>
    public static SnapshotBuilder T19PinCandidates() =>
        Builder("t19-pin-candidates")
            // U1: B1 2.0.0 (Unknown/TemporaryFailure) без зависимостей — pin на неё вывел бы C1 из графа.
            .Package("U1", p => p.Version("1.0.0", v => v.DependsOn("B1", "[1.0.0,)")))
            .Package("B1", p => p
                .Version("1.0.0", v => v.DependsOn("C1", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure)))
            .Package("C1", p => p.Version("1.0.0"))
            // U2: один pin U2B 2.0.0 (Unknown) или два pins U2Y 2.0.0 и U2Z 2.0.0.
            .Package("U2", p => p.Version("1.0.0", v => v.DependsOn("U2B", "[1.0.0,)").DependsOn("U2Y", "[1.0.0,)").DependsOn("U2Z", "[1.0.0,)")))
            .Package("U2B", p => p
                .Version("1.0.0", v => v.DependsOn("U2C", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.DependsOn("U2C", "[5.0.0,)").AvailabilityUnknown(AvailabilityReason.NotChecked)))
            .Package("U2Y", p => p
                .Version("1.0.0", v => v.DependsOn("U2C", "[5.0.0,)"))
                .Version("2.0.0"))
            .Package("U2Z", p => p
                .Version("1.0.0", v => v.DependsOn("U2C", "[5.0.0,)"))
                .Version("2.0.0"))
            .Package("U2C", p => p.Versions("1.0.0", "5.0.0"))
            // U3: как U1, но записи метаданных версии U3B 2.0.0 нет.
            .Package("U3", p => p.Version("1.0.0", v => v.DependsOn("U3B", "[1.0.0,)")))
            .Package("U3B", p => p
                .Version("1.0.0", v => v.DependsOn("U3C", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.Missing()))
            .Package("U3C", p => p.Version("1.0.0"))
            // U4: Zzz упомянут только в непроверенной версии U4B 2.0.0 — в естественном графе его нет.
            .Package("U4", p => p.Version("1.0.0", v => v.DependsOn("U4B", "[1.0.0,)")))
            .Package("U4B", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("Zzz", "[1.0.0,)").AvailabilityUnknown(AvailabilityReason.NotChecked)))
            // S1, S3, S5: версия 2.10.0 между естественной 2.0.0 и 2.11.0 — Unknown, без метаданных, подтверждённо недоступна.
            .Package("S1", p => p.Version("1.0.0", v => v.DependsOn("S1C", "[2.0.0,)")))
            .Package("S1C", p => p
                .Version("2.0.0")
                .Version("2.10.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429))
                .Version("2.11.0"))
            // S2: как S1, но без 2.11.0 — неизвестная 2.10.0 остаётся единственным допустимым pin-ом.
            .Package("S2", p => p.Version("1.0.0", v => v.DependsOn("S2C", "[2.0.0,)")))
            .Package("S2C", p => p
                .Version("2.0.0")
                .Version("2.10.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429)))
            .Package("S3", p => p.Version("1.0.0", v => v.DependsOn("S3C", "[2.0.0,)")))
            .Package("S3C", p => p
                .Version("2.0.0")
                .Version("2.10.0", v => v.Missing())
                .Version("2.11.0"))
            .Package("S5", p => p.Version("1.0.0", v => v.DependsOn("S5C", "[2.0.0,)")))
            .Package("S5C", p => p
                .Version("2.0.0")
                .Version("2.10.0", v => v.Unavailable())
                .Version("2.11.0"))
            // S7: SQ достижим только через S7P 2.0.0 — версия, которая не выбирается естественно.
            .Package("S7", p => p.Version("1.0.0", v => v.DependsOn("S7P", "[1.0.0,)")))
            .Package("S7P", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("SQ", "[1.0.0,)")))
            .Package("SQ", p => p
                .Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0"))
            // S8: SQ достигается — неизвестная 1.0.0 ниже выбранной 2.0.0.
            .Package("S8", p => p.Version("1.0.0", v => v.DependsOn("SP", "[2.0.0,)")))
            .Package("SP", p => p.Version("2.0.0", v => v.DependsOn("SQ", "[1.0.0,)")))
            // S9: неизвестная 1.0.0 вне диапазона [5.0.0,) родителя S9P 2.0.0, у которого нет другой версии.
            .Package("S9", p => p.Version("1.0.0", v => v.DependsOn("S9P", "[2.0.0,)")))
            .Package("S9P", p => p.Version("2.0.0", v => v.DependsOn("S9Q", "[5.0.0,)")))
            .Package("S9Q", p => p
                .Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0"))
            // F1: блокирующая неполнота приходит из домена root F1A (2.0.0 неизвестна), а единственная комбинация
            // пригодных версий конфликтует без собственной неполноты.
            .Package("F1A", p => p
                .Version("1.0.0", v => v.DependsOn("F1C", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
            .Package("F1B", p => p.Version("1.0.0", v => v.DependsOn("F1C", "[2.0.0,)")))
            .Package("F1C", p => p.Versions("1.0.0", "2.0.0"));

    // ---- T26: малое хранилище для эталонного полного перебора (фикстура t26-search-oracle.json) ----

    /// <summary>
    /// A 1.0.0 → C [1.0.0,), A 2.0.0 → C [2.0.0,), A 3.0.0 → D [1.0.0,); B 1.0.0 → C [1.0.0,), B 2.0.0 → C [3.0.0,),
    /// B 3.0.0 → D [2.0.0,); C: 1.0.0, 2.0.0, 3.0.0; D: 1.0.0, 2.0.0 — 2 roots × 3 версии и 5 не-root версий: поиск
    /// сверяется с полным перебором до 3 pins. Запуски: A *, B *; то же с constraints D [1.0.0]; то же под latest.
    /// </summary>
    public static SnapshotBuilder T26() =>
        Builder("t26-oracle")
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("C", "[2.0.0,)"))
                .Version("3.0.0", v => v.DependsOn("D", "[1.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("C", "[3.0.0,)"))
                .Version("3.0.0", v => v.DependsOn("D", "[2.0.0,)")))
            .Package("C", p => p.Versions("1.0.0", "2.0.0", "3.0.0"))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"));

    // ---- Конструкции без файла: написание версий, циклы, цепочки, равенства, домены ----

    /// <summary>
    /// Версии записаны иначе, чем печатаются: индекс A — «1.0», «2.10.0.0», «2.9.0». Запуск A * → запись «A 2.10.0»
    /// (нормализованное написание индекса, а не «2.10.0.0»); A [2.9.0.0] → «A 2.9.0»; свежесть A = [2.10.0, 2.9.0, 1.0.0] —
    /// равные версии сравниваются по NuGet, а не по строкам.
    /// </summary>
    public static SnapshotBuilder VersionSpellings() =>
        Builder("version-spellings")
            .Package("A", p => p.Versions("1.0", "2.10.0.0", "2.9.0"));

    /// <summary>
    /// Петля без альтернативной версии: A 1.0.0 → B [1.0.0,), B 1.0.0 → B [1.0.0,). Простой цикл — петля, restore
    /// отклоняет его при любом числе pins. Запуск: A * → Unsatisfiable (DependencyCycle).
    /// </summary>
    public static SnapshotBuilder SelfLoop() =>
        Builder("self-loop")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")));

    /// <summary>
    /// Нечётное кольцо — правильная двухцветная раскраска невозможна (см. <see cref="TwoColourRing"/>). Решений нет
    /// при любом числе pins: цикл нельзя принять и нельзя разомкнуть. Запуск: X * → Unsatisfiable.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> меньше 3 или чётный.</exception>
    public static SnapshotBuilder OddRing(int size)
    {
        if (size < 3 || size % 2 == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Нечётное кольцо строится из 3, 5, 7… пакетов.");
        }

        return TwoColourRing(size, "odd-ring");
    }

    /// <summary>
    /// Чётное кольцо — та же конструкция, что <see cref="OddRing"/>, но раскраска существует: естественный граф
    /// чередует 1.0.0 и 2.0.0, а цикл restore принимает лишь с двумя закреплёнными членами. Запуск при size = 4:
    /// X * → X 1.0.0, pins P2 1.0.0 и P3 2.0.0.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> меньше 2 или нечётный.</exception>
    public static SnapshotBuilder EvenRing(int size)
    {
        if (size < 2 || size % 2 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Чётное кольцо строится из 2, 4, 6… пакетов.");
        }

        return TwoColourRing(size, "even-ring");
    }

    /// <summary>
    /// Цепочка длиной <paramref name="length"/> без решения: A 1.0.0 → N1 [1.0.0,), Ni 1.0.0 → N(i+1) [1.0.0,),
    /// последний N → Z [1.0.0,); Z 1.0.0 (при <paramref name="twoVersions"/> — ещё 1.5.0). Запуск: A *,
    /// constraints Z [5.0.0,) → Unsatisfiable: подходящей версии Z нет, а промежуточные пакеты цепочки по одной
    /// версии — перебирать нечего. При length = 70 в репозитории 72 пакета.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> меньше 1.</exception>
    public static SnapshotBuilder LongChain(int length, bool twoVersions)
    {
        if (length < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "Цепочка содержит хотя бы одно звено.");
        }

        var builder = Builder("long-chain")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("N1", "[1.0.0,)")));
        for (var i = 1; i <= length; i++)
        {
            var next = i < length ? $"N{i + 1}" : "Z";
            builder.Package($"N{i}", p => p.Version("1.0.0", v => v.DependsOn(next, "[1.0.0,)")));
        }

        return builder.Package("Z", p =>
        {
            if (twoVersions)
            {
                p.Versions("1.0.0", "1.5.0");
            }
            else
            {
                p.Version("1.0.0");
            }
        });
    }

    /// <summary>
    /// Политика prerelease на root: A: 1.0.0, 2.0.0, 2.5.0-rc. Запуск A *: при запрещающей политике → A 2.0.0,
    /// при разрешающей → A 2.5.0-rc (диапазон * допускает prerelease для root).
    /// </summary>
    public static SnapshotBuilder PrereleaseRoot() =>
        Builder("prerelease-root")
            .Package("A", p => p.Versions("1.0.0", "2.0.0", "2.5.0-rc"));

    /// <summary>
    /// Политика prerelease в домене pins: A 1.0.0 → C [2.0.0-rc,); C: 2.0.0, 2.5.0-rc. Запуск: A *, constraints
    /// C [2.5.0-rc,). При запрещающей политике 2.5.0-rc вне домена pin-а → Unsatisfiable без неполноты; при
    /// разрешающей → Optimal, A 1.0.0 и pin C 2.5.0-rc.
    /// </summary>
    public static SnapshotBuilder PrereleasePin() =>
        Builder("prerelease-pin")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0-rc,)")))
            .Package("C", p => p.Versions("2.0.0", "2.5.0-rc"));

    /// <summary>
    /// Конфликт источников без приоритета: политика <see cref="SourcePriorityPolicy.Unordered"/>, источники internal
    /// и nuget.org; PackageA 1.0.0 в internal → X [1.0.0,), в nuget.org → X [2.0.0,) (одна версия, разные метаданные —
    /// данные не сливаются); X есть только в nuget.org: 1.0.0, 2.0.0. У PackageA нет пригодной версии ни в одном
    /// источнике. Запуск: PackageA * → Unsatisfiable с диагностикой конфликта источников.
    /// </summary>
    public static SnapshotBuilder SourceConflictWithoutPriority() =>
        new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered, "source-conflict-without-priority")
            .Source("internal")
            .Source(NuGetOrg)
            .Package("PackageA", p => p
                .From("internal", b => b.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
                .From(NuGetOrg, b => b.Version("1.0.0", v => v.DependsOn("X", "[2.0.0,)"))))
            .Package("X", p => p.From(NuGetOrg, b => b.Versions("1.0.0", "2.0.0")));

    /// <summary>
    /// Домен root неполон: индекс A в nuget.org не собран (<c>GetVersionIndex</c> вернёт <see langword="null"/>).
    /// Запуск: A * → IncompleteMetadata, ни одного оценённого состояния.
    /// </summary>
    public static SnapshotBuilder RootIndexIncomplete() =>
        Builder("root-index-incomplete")
            .Package("A", p => p.IndexNotCollected(NuGetOrg));

    /// <summary>
    /// Доказанно пустой домен root: индекс A в nuget.org полный и пустой — подтверждённое отсутствие пакета.
    /// Запуск: A * → Unsatisfiable («Пакета A нет ни в одном разрешённом источнике»), ни одного оценённого состояния.
    /// </summary>
    public static SnapshotBuilder RootAbsentFromSources() =>
        Builder("root-absent-from-sources")
            .Package("A", p => p.From(NuGetOrg, b => b.Versions()));

    /// <summary>
    /// Доказанно пустой домен одного root и неполный домен другого: A 1.0.0 подтверждённо недоступна (404), A 2.0.0 —
    /// подтверждённо недоступна (410); B 1.0.0 — Unknown/TemporaryFailure после 3 попыток (HTTP 429). Запуск:
    /// A *, B * → Unsatisfiable без неполноты: несуществование решения доказано для A и не зависит от B.
    /// </summary>
    public static SnapshotBuilder ProvenEmptyRootPlusIncompleteRoot() =>
        Builder("proven-empty-root-plus-incomplete-root")
            .Package("A", p => p
                .Version("1.0.0", v => v.Unavailable(404))
                .Version("2.0.0", v => v.Unavailable(410)))
            .Package("B", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429)));

    /// <summary>
    /// Единственный источник недоступен: состояние nuget.org — <see cref="SourceState.IsUnavailable"/> с причиной
    /// <see cref="MetadataUnavailableReason.SourceAccessDenied"/>; A 1.0.0 пригодна. Запуск: A * → Feasible, A 1.0.0,
    /// с элементом неполноты «Источник nuget.org недоступен (SourceAccessDenied)» — он собираем: оркестратор должен
    /// отличить неудачную попытку от подтверждённого отсутствия.
    /// </summary>
    public static SnapshotBuilder UnavailableSource() =>
        new SnapshotBuilder("net8.0", snapshotId: "unavailable-source")
            .Source(
                NuGetOrg,
                state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Package("A", p => p.Version("1.0.0"));

    // ---- Равенства и порядок разрешения (ТЗ §7: «Формализовать окончательное правило … в реализации и тестах») ----

    /// <summary>
    /// Равная сумма рангов, разный вектор: A и B из {1.0.0, 2.0.0}; A 2.0.0 → X [2.0.0,), B 2.0.0 → X (,2.0.0);
    /// X: 1.0.0, 2.0.0. Допустимы {A 2.0.0, B 1.0.0} (X 2.0.0) и {A 1.0.0, B 2.0.0} (X 1.0.0) — обе с суммой рангов 1.
    /// Запуск: A *, B * → A 2.0.0, B 1.0.0: вектор рангов (0, 1) лексикографически меньше (1, 0), обе стратегии.
    /// </summary>
    public static SnapshotBuilder TieRootVector() =>
        Builder("tie-root-vector")
            .Package("A", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("X", "[2.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("X", "(,2.0.0)")))
            .Package("X", p => p.Versions("1.0.0", "2.0.0"));

    /// <summary>
    /// Два pins на разных ID: A 1.0.0 → P [1.0.0,) и Q [1.0.0,); P 1.0.0 → Q [2.0.0,), P 2.0.0 → Q [1.0.0,);
    /// Q 1.0.0 → P [2.0.0,), Q 2.0.0 → P [1.0.0,). Допустимы {P 2.0.0, Q 1.0.0}, {P 1.0.0, Q 2.0.0} и {P 2.0.0, Q 2.0.0}.
    /// Запуск: A * → A 1.0.0, pins P 1.0.0 и Q 2.0.0 (минимальные pin-версии в стабильном порядке ID), обе стратегии.
    /// </summary>
    public static SnapshotBuilder TwoPinTie() =>
        Builder("two-pin-tie")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)").DependsOn("Q", "[1.0.0,)")))
            .Package("P", p => p
                .Version("1.0.0", v => v.DependsOn("Q", "[2.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("Q", "[1.0.0,)")))
            .Package("Q", p => p
                .Version("1.0.0", v => v.DependsOn("P", "[2.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("P", "[1.0.0,)")));

    /// <summary>
    /// Одна и та же версия в двух источниках: nuget.org и mirror; A 2.0.0 есть в обоих (одинаковые метаданные),
    /// A 1.0.0 — только в nuget.org. Запуск: A * → версия 2.0.0 считается в свежести один раз: A = [2.0.0, 1.0.0].
    /// </summary>
    public static SnapshotBuilder TwoFeedsSameVersion() =>
        new SnapshotBuilder("net8.0", snapshotId: "two-feeds-same-version")
            .Source(NuGetOrg)
            .Source("mirror")
            .Package("A", p => p
                .Versions("1.0.0", "2.0.0")
                .From("mirror", b => b.Version("2.0.0")));

    /// <summary>
    /// Самая свежая версия несовместима с TFM: B 2.0.0 с lib/net8.0, B 3.0.0 — только lib/net472. Запуск: B * (net8.0) →
    /// свежесть B = [2.0.0] (3.0.0 исключена как несовместимая с TFM, а не ранжирована), B 2.0.0.
    /// </summary>
    public static SnapshotBuilder TfmIncompatibleNewest() =>
        Builder("tfm-incompatible-newest")
            .Package("B", p => p
                .Version("2.0.0")
                .Version("3.0.0", v => v.Lib("net472")));

    /// <summary>
    /// Транзитивный граф разного размера: A 2.0.0 тянет X, Y, Z (по 1.0.0), A 1.0.0 — ничего. Запуск: A * → A 2.0.0 при
    /// обеих стратегиях без pins: свежесть считается только по roots, размер транзитивного графа не оценивается.
    /// </summary>
    public static SnapshotBuilder TransitiveSizeDiffers() =>
        Builder("transitive-size-differs")
            .Package("A", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("X", "[1.0.0,)").DependsOn("Y", "[1.0.0,)").DependsOn("Z", "[1.0.0,)")))
            .Package("X", p => p.Version("1.0.0"))
            .Package("Y", p => p.Version("1.0.0"))
            .Package("Z", p => p.Version("1.0.0"));

    /// <summary>
    /// Широкий ромб со многими альтернативами: A 1.0.0 → B [1.0.0,) и C [1.0.0,); B и C — по n версий 1.0.0…n.0.0,
    /// D — n + 2 версии; Bi → D [1.0.0,(i+1).0.0). В естественном графе (B 1.0.0, C 1.0.0) диапазоны на D не пересекаются.
    /// <list type="bullet">
    /// <item><paramref name="satisfiable"/> = <see langword="false"/>: Ci → D [(n+2).0.0,) — верхняя граница любого
    /// диапазона B не достигает нижней границы любого диапазона C, пересечение пусто при любых версиях B и C и при
    /// любом pin на D. Решений нет; пространство перебора конечно (n + 1 вариант B × n + 1 вариант C × n + 3 версии D).
    /// Запуск: A * (n = 10) → Unsatisfiable, а не предел поиска.</item>
    /// <item><paramref name="satisfiable"/> = <see langword="true"/>: Ci → D [(i+2).0.0,), кроме C 3.0.0 → D [2.0.0,3.0.0).
    /// Пересечение Bi и естественной C 1.0.0 ([3.0.0,)) непусто при i ≥ 3 — решения одним pin-ом B 3.0.0, B 4.0.0…
    /// (D 3.0.0), а C 3.0.0 даёт решения только парой с B ≥ 2.0.0. Запуск: A * (n = 5) → Optimal с одним pin B 3.0.0.</item>
    /// </list>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="n"/> меньше 3: специальная версия — C 3.0.0.</exception>
    public static SnapshotBuilder WideDiamond(int n, bool satisfiable)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(n, 3);

        return Builder("wide-diamond")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("D", p => p.Versions([.. Enumerable.Range(1, n + 2).Select(static i => $"{i}.0.0")]))
            .Package("B", p =>
            {
                foreach (var i in Enumerable.Range(1, n))
                {
                    p.Version($"{i}.0.0", v => v.DependsOn("D", $"[1.0.0,{i + 1}.0.0)"));
                }
            })
            .Package("C", p =>
            {
                foreach (var i in Enumerable.Range(1, n))
                {
                    var range = !satisfiable
                        ? $"[{n + 2}.0.0,)"
                        : i == 3 ? "[2.0.0,3.0.0)" : $"[{i + 2}.0.0,)";
                    p.Version($"{i}.0.0", v => v.DependsOn("D", range));
                }
            });
    }

    /// <summary>
    /// Кольцо из <paramref name="size"/> пакетов — обобщение расходящегося цикла: X 1.0.0 → P0 [1.0.0,); для каждого
    /// i: Pi 1.0.0 → P(i+1) [1.0.0,) (у последнего — P0 [2.0.0,)), Pi 2.0.0 → P(i+1) [2.0.0,) (у последнего — без
    /// зависимостей); при <paramref name="versions"/> = 3 у каждого Pi есть ещё 1.5.0 → P(i+1) [1.0.0,). Наивный пересчёт
    /// «минимум пересечения активных диапазонов» зацикливается — неподвижной точки нет; решение даёт pin.
    /// Запуск: X * → Optimal с одним pin, без зависания.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> меньше 2 или <paramref name="versions"/> не 2 и не 3.</exception>
    public static SnapshotBuilder Ring(int size, int versions)
    {
        if (size < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Кольцо строится минимум из двух пакетов.");
        }

        if (versions is not (2 or 3))
        {
            throw new ArgumentOutOfRangeException(nameof(versions), versions, "У пакетов кольца 2 версии (1.0.0, 2.0.0) или 3 (плюс 1.5.0).");
        }

        var builder = Builder("ring")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)")));
        for (var i = 0; i < size; i++)
        {
            var next = $"P{(i + 1) % size}";
            var last = i == size - 1;
            builder.Package($"P{i}", p =>
            {
                p.Version("1.0.0", v => v.DependsOn(next, last ? "[2.0.0,)" : "[1.0.0,)"))
                    .Version("2.0.0", v =>
                    {
                        if (!last)
                        {
                            v.DependsOn(next, "[2.0.0,)");
                        }
                    });
                if (versions == 3)
                {
                    p.Version("1.5.0", v => v.DependsOn(next, "[1.0.0,)"));
                }
            });
        }

        return builder;
    }

    /// <summary>
    /// Цикл между транзитивными пакетами и constraint внутри цикла: X 1.0.0 → A [1.0.0,); A 1.0.0 → B [1.0.0,),
    /// A 2.0.0 без зависимостей; B 1.0.0 → A [1.0.0,), B 2.0.0 без зависимостей. Запуск: X *, constraints
    /// B [1.0.0,2.0.0) → X 1.0.0 и pin A 2.0.0: у A 2.0.0 нет зависимости от B, цикл разомкнут, B покидает граф, и
    /// ограничение на него перестаёт действовать (constraint сам по себе не создаёт присутствие).
    /// </summary>
    public static SnapshotBuilder CycleWithConstraint() =>
        Builder("cycle-with-constraint")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)"))
                .Version("2.0.0"))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)"))
                .Version("2.0.0"));

    /// <summary>
    /// <paramref name="count"/> независимых roots R00, R01… с версиями 1.0.0, 2.0.0… — без зависимостей между собой.
    /// Запуск: все roots * → теоретический оптимум (все самые свежие версии, без pins) находится за одну оценку.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> или <paramref name="versions"/> меньше 1.</exception>
    public static SnapshotBuilder ManyRoots(int count, int versions)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(versions);

        var builder = Builder("many-roots");
        for (var i = 0; i < count; i++)
        {
            builder.Package(
                $"R{i.ToString("D2", CultureInfo.InvariantCulture)}",
                p => p.Versions([.. Enumerable.Range(1, versions).Select(static v => $"{v}.0.0")]));
        }

        return builder;
    }

    /// <summary>
    /// <paramref name="count"/> независимых пакетов, каждый нарушает своё ограничение: R 1.0.0 → C00…C(count−1) [1.0.0,);
    /// у каждого Ci версии 1.0.0 и 2.0.0. Запуск: R *, constraints Ci [2.0.0,) для всех i → решение — <paramref name="count"/>
    /// pins Ci 2.0.0 (естественная 1.0.0 нарушает ограничение, pin возможен только на 2.0.0), и оно лежит на последнем
    /// уровне перебора: различных состояний 2^count, по одному на каждое множество pins.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> меньше 1 или больше 99.</exception>
    public static SnapshotBuilder IndependentPins(int count)
    {
        if (count is < 1 or > 99)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Независимых пакетов от 1 до 99 (двузначные номера).");
        }

        var builder = Builder("independent-pins").Package("R", p => p.Version("1.0.0", v =>
        {
            for (var i = 0; i < count; i++)
            {
                v.DependsOn(Name(i), "[1.0.0,)");
            }
        }));
        for (var i = 0; i < count; i++)
        {
            builder.Package(Name(i), p => p.Versions("1.0.0", "2.0.0"));
        }

        return builder;

        static string Name(int index) => $"C{index.ToString("D2", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// ID в разных регистрах: пакет объявлен как PackageC, зависимость A 1.0.0 пишет <c>packagec</c>; C: 1.0.0, 2.0.0.
    /// Запуск: A *, constraints PackageC [2.0.0,) (естественно 1.0.0) → запись pin с ID «PackageC» — в написании
    /// индекса источника, а не зависимости.
    /// </summary>
    public static SnapshotBuilder PinSpelling() =>
        Builder("pin-spelling")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("packagec", "[1.0.0,)")))
            .Package("PackageC", p => p.Versions("1.0.0", "2.0.0"));

    /// <summary>
    /// Решение найдено, но проверка удаления pin упёрлась в предел естественного разрешения: A 1.0.0 → B [1.0.0,);
    /// B 1.0.0 → C [1.0.0,), B 2.0.0 без зависимостей; C 1.0.0. Запуск: A *, constraints C [5.0.0,), естественное
    /// разрешение с пределом 2 итерации → A 1.0.0 и pin B 2.0.0 (Feasible, остановка по пределу естественного
    /// разрешения): без pin граф не разрешается в пределах итераций, необходимость pin не доказана.
    /// </summary>
    public static SnapshotBuilder NaturalLimitWithPin() =>
        Builder("natural-limit-with-pin")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0"))
            .Package("C", p => p.Version("1.0.0"));

    // ---- Помощники ----

    /// <summary>Билдер для TFM net8.0 с единственным источником nuget.org и идентификатором snapshot.</summary>
    private static SnapshotBuilder Builder(string snapshotId) =>
        new SnapshotBuilder("net8.0", snapshotId: snapshotId)
            .Source(NuGetOrg);

    /// <summary>
    /// Двухцветное кольцо: X 1.0.0 → P0 *; Pi 1.0.0 → P(i+1) [2.0.0,), Pi 2.0.0 → P(i+1) [1.0.0,2.0.0), где
    /// P(size) = P0 — кольцо замкнуто. Каждое ребро требует, чтобы соседняя версия отличалась от собственной.
    /// </summary>
    private static SnapshotBuilder TwoColourRing(int size, string snapshotId)
    {
        var builder = Builder(snapshotId)
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "*")));
        for (var i = 0; i < size; i++)
        {
            var next = $"P{(i + 1) % size}";
            builder.Package($"P{i}", p => p
                .Version("1.0.0", v => v.DependsOn(next, "[2.0.0,)"))
                .Version("2.0.0", v => v.DependsOn(next, "[1.0.0,2.0.0)")));
        }

        return builder;
    }
}
