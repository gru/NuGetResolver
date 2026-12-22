using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Билдеры фикстур каталога для сценариев выбора dependency group и политики источников (задача 2, п. 2–3; ТЗ §13:
/// T15, T16; ТЗ §4.3, §10.3): те же билдеры записаны в файлы каталога фикстур (равенство проверяет
/// <see cref="BuilderMatchesFixtureTests"/>), вариации — параметрами.
/// </summary>
/// <remarks>
/// Умолчания <see cref="SnapshotBuilder"/> дают каждой версии подтверждённую доступность; группы и assets задаются
/// явно там, где они — предмет сценария.
/// </remarks>
internal static class ResolverFixtureScenarios
{
    /// <summary>Имя файла фикстуры T15 — группы по TFM.</summary>
    public const string T15Fixture = "t15-groups-per-tfm.json";

    /// <summary>Имя файла фикстуры T16 — политика prerelease.</summary>
    public const string T16Fixture = "t16-prerelease-policy.json";

    /// <summary>Имя файла фикстуры fallback-групп .NET Framework.</summary>
    public const string AbsentGroupFixture = "absent-group-fallback.json";

    /// <summary>Имя файла фикстуры catch-all групп.</summary>
    public const string CatchAllFixture = "catch-all-any-group.json";

    /// <summary>Имя файла фикстуры политики источников.</summary>
    public const string SourcePolicyFixture = "source-policy.json";

    public const string Internal = "internal";

    // ---- T15: разные группы net6.0, net8.0, net10.0 — для каждого запуска выбирается своя группа (фикстура t15-groups-per-tfm.json) ----

    /// <summary>
    /// P 1.0.0 с группами net6.0 → X6, net8.0 → X8, net10.0 → X10, netstandard2.0 → XS; L 1.0.0 с группами
    /// any → XL и net472 → YL. Assets по умолчанию — lib/net6.0: совместимы со всеми тремя целевыми TFM.
    /// </summary>
    public static SnapshotBuilder T15() =>
        new SnapshotBuilder("net6.0", snapshotId: "t15-groups-per-tfm")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("P", p => p.Version("1.0.0", v => v
                .Group("net6.0").DependsOn("X6", "[1.0.0,)")
                .Group("net8.0").DependsOn("X8", "[1.0.0,)")
                .Group("net10.0").DependsOn("X10", "[1.0.0,)")
                .Group("netstandard2.0").DependsOn("XS", "[1.0.0,)")))
            .Package("L", p => p.Version("1.0.0", v => v
                .Group("any").DependsOn("XL", "[1.0.0,)")
                .Group("net472").DependsOn("YL", "[1.0.0,)")))
            .Package("X6", p => p.Version("1.0.0"))
            .Package("X8", p => p.Version("1.0.0"))
            .Package("X10", p => p.Version("1.0.0"))
            .Package("XS", p => p.Version("1.0.0"))
            .Package("XL", p => p.Version("1.0.0"))
            .Package("YL", p => p.Version("1.0.0"));

    // ---- T16: политика prerelease — запрещённые prerelease не попадают в домены кандидатов (фикстура t16-prerelease-policy.json) ----

    /// <summary>
    /// P: 1.0.0, 1.5.0-beta, 2.0.0, 2.5.0-rc; PA: 1.0.0-beta, 1.0.0; Q 1.0.0 → P *; R 1.0.0 → P [1.5.0-beta,2.0.0);
    /// S 1.0.0 → P [1.0.0,2.5.0); T 1.0.0 → P (,2.0.0); U 1.0.0 → PA *. Каждый из Q, R, S, T, U — отдельный запуск
    /// с одним root.
    /// </summary>
    public static SnapshotBuilder T16() =>
        new SnapshotBuilder("net8.0", snapshotId: "t16-prerelease-policy")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("P", p => p.Versions("1.0.0", "1.5.0-beta", "2.0.0", "2.5.0-rc"))
            .Package("PA", p => p.Versions("1.0.0-beta", "1.0.0"))
            .Package("Q", p => p.Version("1.0.0", v => v.DependsOn("P", "*")))
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.5.0-beta,2.0.0)")))
            .Package("S", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,2.5.0)")))
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("P", "(,2.0.0)")))
            .Package("U", p => p.Version("1.0.0", v => v.DependsOn("PA", "*")));

    // ---- Fallback .NET Framework: совместимой группы нет (фикстура absent-group-fallback.json; целевой TFM net8.0) ----

    /// <summary>
    /// R 1.0.0 (lib/netstandard2.0; группы net45 → Q, net40 → W); S 1.0.0 (net472 → Q, net45 → W);
    /// W1 1.0.0 (net462 → Q, net472 → Q2); W2 1.0.0 (net472 → Q, net48 → Q2); T 1.0.0 (net482 → Q);
    /// U 1.0.0 (sl5 → Q); V 1.0.0 (net48 → Q); N 1.0.0 (net45 → Q, net461 → Q2). Q, Q2, V и N несут
    /// lib/netstandard2.0 — совместимы и с net8.0, и с net472.
    /// </summary>
    public static SnapshotBuilder AbsentGroupFallback() =>
        new SnapshotBuilder("net8.0", snapshotId: "absent-group-fallback")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("R", p => p.Version("1.0.0", v => v.Lib("netstandard2.0")
                .Group("net45").DependsOn("Q", "[1.0.0,)")
                .Group("net40").DependsOn("W", "[1.0.0,)")))
            .Package("S", p => p.Version("1.0.0", v => v
                .Group("net472").DependsOn("Q", "[1.0.0,)")
                .Group("net45").DependsOn("W", "[1.0.0,)")))
            .Package("W1", p => p.Version("1.0.0", v => v
                .Group("net462").DependsOn("Q", "[1.0.0,)")
                .Group("net472").DependsOn("Q2", "[1.0.0,)")))
            .Package("W2", p => p.Version("1.0.0", v => v
                .Group("net472").DependsOn("Q", "[1.0.0,)")
                .Group("net48").DependsOn("Q2", "[1.0.0,)")))
            .Package("T", p => p.Version("1.0.0", v => v.Group("net482").DependsOn("Q", "[1.0.0,)")))
            .Package("U", p => p.Version("1.0.0", v => v.Group("sl5").DependsOn("Q", "[1.0.0,)")))
            .Package("V", p => p.Version("1.0.0", v => v.Lib("netstandard2.0").Group("net48").DependsOn("Q", "[1.0.0,)")))
            .Package("N", p => p.Version("1.0.0", v => v.Lib("netstandard2.0")
                .Group("net45").DependsOn("Q", "[1.0.0,)")
                .Group("net461").DependsOn("Q2", "[1.0.0,)")))
            .Package("Q", p => p.Version("1.0.0", v => v.Lib("netstandard2.0")))
            .Package("Q2", p => p.Version("1.0.0", v => v.Lib("netstandard2.0")))
            .Package("W", p => p.Version("1.0.0"));

    // ---- Catch-all группы: «any», agnostic и группа без targetFramework (фикстура catch-all-any-group.json) ----

    /// <summary>
    /// Plain 1.0.0 — группа без targetFramework → X; Specific 1.0.0 — any → X и net472 → Y;
    /// Preferred 1.0.0 — any → X и netstandard2.0 → Z; Neutral 1.0.0 — agnostic → X и net472 → Y.
    /// Assets по умолчанию — lib/net6.0: совместимы с net6.0, net8.0 и net10.0.
    /// </summary>
    public static SnapshotBuilder CatchAllAnyGroup() =>
        new SnapshotBuilder("net6.0", snapshotId: "catch-all-any-group")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("Plain", p => p.Version("1.0.0", v => v.Group("").DependsOn("X", "[1.0.0,)")))
            .Package("Specific", p => p.Version("1.0.0", v => v
                .Group("any").DependsOn("X", "[1.0.0,)")
                .Group("net472").DependsOn("Y", "[1.0.0,)")))
            .Package("Preferred", p => p.Version("1.0.0", v => v
                .Group("any").DependsOn("X", "[1.0.0,)")
                .Group("netstandard2.0").DependsOn("Z", "[1.0.0,)")))
            .Package("Neutral", p => p.Version("1.0.0", v => v
                .Group("agnostic").DependsOn("X", "[1.0.0,)")
                .Group("net472").DependsOn("Y", "[1.0.0,)")))
            .Package("X", p => p.Version("1.0.0"))
            .Package("Y", p => p.Version("1.0.0"))
            .Package("Z", p => p.Version("1.0.0"));

    // ---- Политика источников: два feed, одна версия с разными метаданными (фикстура source-policy.json) ----

    /// <summary>
    /// Источники internal и nuget.org. PackageA 1.0.0: internal → X ≥ 1.0.0, nuget.org → X ≥ 2.0.0 (разные метаданные);
    /// PackageB 1.0.0: в internal подтверждённо недоступна (403), в nuget.org доступна; PackageC 1.0.0: в internal
    /// доступность Unknown, в nuget.org доступна; PackageD 1.0.0: одинаковые метаданные; PackageE 1.0.0: одна и та же
    /// группа net8.0, записанная как «net8.0» и «.NETCoreApp,Version=v8.0». X есть только в nuget.org.
    /// </summary>
    /// <param name="priority">Политика источников фикстуры.</param>
    /// <param name="internalFirst">Объявлять internal раньше nuget.org (порядок = приоритет при ExplicitPriority).</param>
    public static SnapshotBuilder SourcePolicy(SourcePriorityPolicy priority = SourcePriorityPolicy.ExplicitPriority, bool internalFirst = true)
    {
        var builder = new SnapshotBuilder("net8.0", priority, "source-policy");
        if (internalFirst)
        {
            builder.Source(Internal).Source(FixtureDefaults.NuGetOrg);
        }
        else
        {
            builder.Source(FixtureDefaults.NuGetOrg).Source(Internal);
        }

        return builder
            .Package("PackageA", p => p
                .From(Internal, b => b.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
                .From(FixtureDefaults.NuGetOrg, b => b.Version("1.0.0", v => v.DependsOn("X", "[2.0.0,)"))))
            .Package("PackageB", p => p
                .From(Internal, b => b.Version("1.0.0", v => v.Unavailable()))
                .From(FixtureDefaults.NuGetOrg, b => b.Version("1.0.0")))
            .Package("PackageC", p => p
                .From(Internal, b => b.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
                .From(FixtureDefaults.NuGetOrg, b => b.Version("1.0.0")))
            .Package("PackageD", p => p
                .From(Internal, b => b.Version("1.0.0"))
                .From(FixtureDefaults.NuGetOrg, b => b.Version("1.0.0")))
            .Package("PackageE", p => p
                .From(Internal, b => b.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
                .From(FixtureDefaults.NuGetOrg, b => b.Version("1.0.0", v => v.Group(".NETCoreApp,Version=v8.0").DependsOn("X", "[1.0.0,)"))))
            .Package("X", p => p.From(FixtureDefaults.NuGetOrg, b => b.Versions("1.0.0", "2.0.0")));
    }
}
