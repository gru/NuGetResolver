using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Явная реализация fallback-групп NuGet для .NET и .NET Standard (ТЗ §10.3: «порядок выбора групп и fallback
/// должен быть согласован с используемой версией NuGet»).
/// </summary>
/// <remarks>
/// <para>Механизм NuGet — AssetTargetFallback проекта: SDK задаёт его неявно как
/// <c>net461;net462;net47;net471;net472;net48;net481</c> для .NET Core и .NET Standard версии 2.0 и выше
/// (<c>Microsoft.NET.Sdk.BeforeCommon.targets</c>, условие <c>_IsNETCoreOrNETStandard</c> и
/// <c>_TargetFrameworkVersionWithoutV &gt;= 2.0</c>). Когда совместимой группы нет, NuGet применяет среди групп
/// .NET Framework не выше 4.8.1 наибольшую версию не выше 4.6.1, иначе — наименьшую из остальных; если и таких
/// нет — зависимости версии не применяются.</para>
/// <para>Это именно функция, а не <see cref="FrameworkReducer.GetNearest"/>: для групп выше 4.6.1 GetNearest
/// возвращает null (репетиция NuGet.Frameworks 7.9.1), тогда как restore такие группы применяет.</para>
/// </remarks>
public static class FrameworkFallback
{
    private const string NetFrameworkIdentifier = ".NETFramework";

    /// <summary>Группа-якорь: наибольшая версия не выше неё предпочитается остальным.</summary>
    public static NuGetFramework Anchor { get; } = NuGetFramework.Parse("net461");

    /// <summary>Fallback-набор NuGet для .NET и .NET Standard ≥ 2.0.</summary>
    public static IReadOnlyList<NuGetFramework> FallbackFrameworks { get; } =
        [.. new[] { "net461", "net462", "net47", "net471", "net472", "net48", "net481" }.Select(NuGetFramework.Parse)];

    /// <summary>
    /// Применим ли fallback к целевому TFM: семейство .NET или .NET Standard и версия не ниже 2.0.
    /// </summary>
    public static bool AppliesTo(NuGetFramework target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Framework is ".NETCoreApp" or ".NETStandard" && target.Version.Major >= 2;
    }

    /// <summary>
    /// Выбирает fallback-группу среди групп версии или <see langword="null"/>, если fallback неприменим или
    /// подходящих групп .NET Framework нет.
    /// </summary>
    public static NuGetFramework? Select(NuGetFramework target, IReadOnlyList<NuGetFramework> groups)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(groups);

        if (!AppliesTo(target))
        {
            return null;
        }

        var provider = DefaultCompatibilityProvider.Instance;
        var candidates = groups
            .Where(group => group.Framework == NetFrameworkIdentifier && FallbackFrameworks.Any(fallback => provider.IsCompatible(fallback, group)))
            .Distinct()
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var notAboveAnchor = candidates.Where(group => provider.IsCompatible(Anchor, group)).ToList();
        return notAboveAnchor.Count > 0 ? notAboveAnchor.MaxBy(static group => group.Version) : candidates.MinBy(static group => group.Version);
    }
}

/// <summary>
/// Совместимость версии с целевым TFM по assets (ТЗ §10.3): ближайшая папка среди <c>lib</c> и <c>ref</c>.
/// </summary>
internal enum AssetCompatibilityKind
{
    /// <summary>Есть lib или ref папка, совместимая с целевым TFM.</summary>
    Compatible = 0,

    /// <summary>Assets известны, и lib/ref папок нет (meta-пакет): совместимость по assets не подтверждается и не опровергается.</summary>
    NoAssets = 1,

    /// <summary>Lib/ref папки есть, но ни одна не совместима с целевым TFM.</summary>
    Incompatible = 2,

    /// <summary>Assets неизвестны: совместимость не проверена.</summary>
    Unknown = 3,
}

/// <summary>Результат оценки совместимости assets версии с целевым TFM.</summary>
internal sealed class AssetCompatibility
{
    private AssetCompatibility(
        AssetCompatibilityKind kind,
        IReadOnlyList<NuGetFramework> supportedFrameworks,
        NuGetFramework target,
        MetadataUnavailableReason? reason,
        string? detail)
    {
        Kind = kind;
        SupportedFrameworks = supportedFrameworks;
        Target = target;
        Reason = reason;
        Detail = detail;
    }

    /// <summary>Вид результата.</summary>
    public AssetCompatibilityKind Kind { get; }

    /// <summary>Целевой TFM, для которого оценена совместимость.</summary>
    public NuGetFramework Target { get; }

    /// <summary>TFM папок lib и ref (для диагностики несовместимости), упорядоченные по короткому имени.</summary>
    public IReadOnlyList<NuGetFramework> SupportedFrameworks { get; }

    /// <summary>Причина неизвестности assets.</summary>
    public MetadataUnavailableReason? Reason { get; }

    /// <summary>Детали причины.</summary>
    public string? Detail { get; }

    /// <summary>Assets известны и несовместимы с TFM.</summary>
    public bool IsIncompatible => Kind == AssetCompatibilityKind.Incompatible;

    /// <summary>Assets неизвестны.</summary>
    public bool IsUnknown => Kind == AssetCompatibilityKind.Unknown;

    /// <summary>Assets известны, и lib/ref папок нет.</summary>
    public bool IsNoAssets => Kind == AssetCompatibilityKind.NoAssets;

    /// <summary>
    /// Оценивает assets версии. Папка с пустым списком TFM считается отсутствующей.
    /// </summary>
    public static AssetCompatibility Assess(PackageAssets assets, NuGetFramework target)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(target);

        if (assets is PackageAssets.Unknown unknown)
        {
            return new AssetCompatibility(AssetCompatibilityKind.Unknown, [], target, unknown.Reason, unknown.Detail);
        }

        var known = (PackageAssets.Known)assets;
        var lib = FrameworksOf(known, PackageAssetFolder.Lib);
        var reference = FrameworksOf(known, PackageAssetFolder.Ref);
        if (lib.Count == 0 && reference.Count == 0)
        {
            return new AssetCompatibility(AssetCompatibilityKind.NoAssets, [], target, null, null);
        }

        var reducer = new FrameworkReducer();
        var nearestLib = lib.Count > 0 ? reducer.GetNearest(target, lib) : null;
        var nearestReference = reference.Count > 0 ? reducer.GetNearest(target, reference) : null;
        IReadOnlyList<NuGetFramework> supported = [.. lib.Concat(reference).Distinct().OrderBy(static framework => framework.GetShortFolderName(), StringComparer.Ordinal)];

        return nearestLib is not null || nearestReference is not null
            ? new AssetCompatibility(AssetCompatibilityKind.Compatible, supported, target, null, null)
            : new AssetCompatibility(AssetCompatibilityKind.Incompatible, supported, target, null, null);
    }

    private static List<NuGetFramework> FrameworksOf(PackageAssets.Known assets, string folder) =>
        [.. assets.Folders.Where(candidate => candidate.Folder == folder && candidate.Frameworks.Count > 0).SelectMany(static candidate => candidate.Frameworks)];
}

/// <summary>
/// Выбор единственной применимой группы зависимостей версии для целевого TFM (ТЗ §9.2, §10.3) — чистая функция
/// от метаданных версии и TFM; тот же селектор использует валидатор.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>метаданные зависимостей неизвестны → <see cref="ApplicableDependencyGroup.Unknown"/>;</item>
/// <item>известны и групп нет → <see cref="ApplicableDependencyGroup.NoDependencies"/>;</item>
/// <item>ближайшая совместимая группа (<see cref="FrameworkReducer.GetNearest"/>) → <see cref="ApplicableDependencyGroup.Empty"/>
/// или <see cref="ApplicableDependencyGroup.WithDependencies"/>;</item>
/// <item>совместимой группы нет — fallback .NET Framework (<see cref="FrameworkFallback"/>) → группа с
/// <see cref="GroupOrigin.FrameworkFallback"/>;</item>
/// <item>иначе — <see cref="ApplicableDependencyGroup.Absent"/> с <see cref="GroupOrigin.None"/>: зависимостей нет.</item>
/// </list>
/// Все группы одной версии никогда не применяются; major пакета никуда не сопоставляется. Catch-all any, agnostic
/// и группы неизвестных платформ обрабатывает сам GetNearest.
/// </remarks>
public static class ApplicableGroupSelector
{
    /// <summary>Выбирает применимую группу зависимостей версии.</summary>
    public static GroupSelection Select(PackageVersionMetadata metadata, NuGetFramework target)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(target);

        switch (metadata.DependencyGroups)
        {
            case DependencyGroupSet.Unknown unknown:
                return new GroupSelection(new ApplicableDependencyGroup.Unknown(unknown.Reason, unknown.Detail), GroupOrigin.Nearest);

            case DependencyGroupSet.Known known:
                if (known.Groups.Count == 0)
                {
                    return new GroupSelection(new ApplicableDependencyGroup.NoDependencies(), GroupOrigin.Nearest);
                }

                var nearest = known.Groups.GetNearest(target);
                if (nearest is not null)
                {
                    return FromGroup(nearest, GroupOrigin.Nearest);
                }

                var fallback = FrameworkFallback.Select(target, [.. known.Groups.Select(static group => group.Framework)]);
                if (fallback is not null)
                {
                    var fallbackGroup = known.Groups.First(group => group.Framework.Equals(fallback));
                    return FromGroup(fallbackGroup, GroupOrigin.FrameworkFallback);
                }

                return new GroupSelection(new ApplicableDependencyGroup.Absent(), GroupOrigin.None);

            default:
                throw new InvalidOperationException("Неизвестное состояние dependency groups.");
        }
    }

    private static GroupSelection FromGroup(DependencyGroup group, GroupOrigin origin) =>
        new(
            group.IsEmpty ? new ApplicableDependencyGroup.Empty(group.Framework) : new ApplicableDependencyGroup.WithDependencies(group.Framework, group.Dependencies),
            origin);
}
