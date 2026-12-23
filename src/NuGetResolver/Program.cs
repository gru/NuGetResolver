using NuGetResolver.Commands;

namespace NuGetResolver;

/// <summary>
/// Точка входа (задача 7) — единственное место, где обрабатывается Ctrl-C. Первое нажатие отменяет токен команды:
/// ожидания повторов прерываются, уже записанный кеш остаётся целым, процесс завершается сам с кодом 130. Второе
/// нажатие оставляется среде и завершает процесс принудительно.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        var cancelRequested = 0;
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            if (Interlocked.Exchange(ref cancelRequested, 1) != 0)
            {
                return;
            }

            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        return await Runner.Run(args, cancellation.Token, Console.Out, Console.Error);
    }
}
