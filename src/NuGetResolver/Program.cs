namespace NuGetResolver;

// Временная точка входа каркаса: печатает имя инструмента и подсказку. Полноценный CLI — задача 7.
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("nuget-resolver");
        Console.WriteLine("Hint: the CLI (collect, resolve, cache, validate) is not implemented yet.");
        return 0;
    }
}
