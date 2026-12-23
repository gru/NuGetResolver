using System.Diagnostics;
using NuGetResolver.Collector;

namespace NuGetResolver.Commands;

/// <summary>
/// То, что команда берёт из внешнего мира и что тесты подменяют (задача 7): транспорт, часы, ожидание и переменные
/// окружения. Экземпляр по умолчанию — <see cref="Default"/> — единственное место CLI, где создаётся настоящий
/// <see cref="HttpClientTransport"/> и настоящие часы; путь <c>resolve --offline</c> транспорт не запрашивает вовсе.
/// </summary>
public sealed class RunnerEnvironment
{
    /// <summary>Настоящий транспорт, системные часы и настоящее ожидание.</summary>
    public static RunnerEnvironment Default { get; } = new();

    /// <summary>
    /// Создаёт транспорт по таймауту одного запроса (<c>--request-timeout</c>). Вызывается только сетевыми командами;
    /// возвращённый объект команда освобождает, если он <see cref="IDisposable"/>.
    /// </summary>
    public Func<TimeSpan, ITransport> CreateTransport { get; init; } = static timeout => new HttpClientTransport(timeout);

    /// <summary>Часы: «сейчас» для кеша, политики чтения и HTTP-дат <c>Retry-After</c>.</summary>
    public Func<DateTimeOffset> Now { get; init; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Ожидание перед повтором запроса; прерывается токеном отмены (<see cref="OperationCanceledException"/>).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>
    /// Часы предела времени поиска: при вызове начинается отсчёт и возвращается функция прошедшего времени
    /// (<c>--time-limit</c>). Часы — вне Solver'а: поиск остаётся чистой функцией своих аргументов.
    /// </summary>
    public Func<Func<TimeSpan>> CreateElapsedClock { get; init; } = static () =>
    {
        var stopwatch = Stopwatch.StartNew();
        return () => stopwatch.Elapsed;
    };

    /// <summary>Чтение переменной окружения по имени или <see langword="null"/>, если она не задана.</summary>
    public Func<string, string?> GetEnvironmentVariable { get; init; } = static name => Environment.GetEnvironmentVariable(name);
}
