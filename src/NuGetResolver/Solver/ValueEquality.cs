namespace NuGetResolver.Solver;

/// <summary>
/// Содержательное сравнение и хеш неизменяемых списков Solver'а: типы результата — классы с равенством по
/// значению, а списки в них сравниваются по элементам.
/// </summary>
internal static class ValueEquality
{
    public static bool Same<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left is not null && right is not null && left.SequenceEqual(right);
    }

    public static int Hash<T>(IReadOnlyList<T>? items)
    {
        if (items is null)
        {
            return 0;
        }

        var hash = new HashCode();
        foreach (var item in items)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}
