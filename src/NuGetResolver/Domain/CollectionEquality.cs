using System.Collections.Immutable;

namespace NuGetResolver.Domain;

/// <summary>
/// Содержательное сравнение и хеш неизменяемых списков модели.
/// </summary>
/// <remarks>
/// <see cref="ImmutableArray{T}"/> в .NET 8 сравнивается по ссылке на массив, а не по элементам, поэтому records
/// с коллекциями реализуют равенство сами — через этот helper (закреплено тестами).
/// </remarks>
internal static class CollectionEquality
{
    public static bool AreEquivalent<T>(ImmutableArray<T> left, ImmutableArray<T> right) =>
        left.AsSpan().SequenceEqual(right.AsSpan());

    public static int GetHash<T>(ImmutableArray<T> items)
    {
        var hash = new HashCode();
        foreach (var item in items)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}
