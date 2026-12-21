using System.Collections.Immutable;
using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Сетка диапазонов и версий для исчерпывающих проверок пересечения: все непустые диапазоны, которые
/// допускает фабрика модели, для всех комбинаций границ, и версии между соседними границами.
/// </summary>
internal static class RangeGrid
{
    /// <summary>Границы полной сетки: без границы, стабильные и prerelease.</summary>
    public static ImmutableArray<string?> Bounds { get; } = [null, "0.5.0", "1.0.0-beta", "1.0.0-beta.2", "1.0.0", "2.0.0-beta", "2.0.0", "3.0.0"];

    /// <summary>Уменьшенная сетка для троек диапазонов.</summary>
    public static ImmutableArray<string?> SmallBounds { get; } = [null, "1.0.0-beta", "1.0.0", "2.0.0"];

    /// <summary>Версии для множества-оракула: стабильные, prerelease между соседними границами, четвёртый компонент.</summary>
    public static ImmutableArray<string> SampleVersionTexts { get; } =
    [
        "0.0.0", "0.5.0", "1.0.0-alpha", "1.0.0-beta", "1.0.0-beta.1", "1.0.0-beta.2", "1.0.0-beta.3", "1.0.0-rc",
        "1.0.0", "1.0.0.0", "1.0.1", "1.5.0-beta", "2.0.0-alpha", "2.0.0-beta", "2.0.0-beta.9", "2.0.0",
        "2.0.0.1", "2.0.1", "3.0.0-beta", "3.0.0",
    ];

    public static PackageVersion[] SampleVersions() =>
        [.. SampleVersionTexts.Select(PackageVersion.Parse)];

    /// <summary>Все непустые диапазоны для всех комбинаций границ сетки и включительности.</summary>
    public static PackageVersionRange[] NonEmptyRanges(ImmutableArray<string?> bounds)
    {
        var ranges = new List<PackageVersionRange>();

        foreach (var minimum in bounds)
        {
            foreach (var maximum in bounds)
            {
                foreach (var minInclusive in new[] { true, false })
                {
                    foreach (var maxInclusive in new[] { true, false })
                    {
                        try
                        {
                            ranges.Add(PackageVersionRange.Create(
                                minimum is null ? null : PackageVersion.Parse(minimum),
                                minInclusive,
                                maximum is null ? null : PackageVersion.Parse(maximum),
                                maxInclusive));
                        }
                        catch (ArgumentException)
                        {
                            // Пустой диапазон — в модель не входит.
                        }
                    }
                }
            }
        }

        return ranges.Distinct().ToArray();
    }

    public static string Text(IEnumerable<PackageVersion> versions) =>
        string.Join(", ", versions.Select(static v => v.ToString()));
}
