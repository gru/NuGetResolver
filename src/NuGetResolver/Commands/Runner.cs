using NuGetResolver.Configuration;
using NuGetResolver.Domain;
using NuGetResolver.Storage;

namespace NuGetResolver.Commands;

/// <summary>
/// Единая точка входа команд (задача 7): разбор аргументов, вызов команды и карта «исключение → код выхода».
/// Ctrl-C обрабатывается только в <c>Program.Main</c>: сюда приходит уже отменённый токен.
/// </summary>
public static class Runner
{
    /// <summary>
    /// Выполняет команду с настоящим транспортом, часами и переменными окружения процесса.
    /// </summary>
    public static Task<int> Run(string[] args, CancellationToken cancellationToken, TextWriter output, TextWriter error)
        => Run(args, cancellationToken, output, error, RunnerEnvironment.Default);

    /// <summary>
    /// Выполняет команду и возвращает код выхода — так команды тестируются в процессе, без консоли и сети.
    /// Наружу не выходит ни одного исключения: отмена по токену — 130, непригодный кеш — 6, непредвиденная ошибка — 8
    /// с типом и безопасным текстом, без трассировки.
    /// </summary>
    /// <param name="args">Аргументы без имени программы.</param>
    /// <param name="cancellationToken">Токен отмены вызывающего кода.</param>
    /// <param name="output">Поток результата: статус, каталог, пути файлов.</param>
    /// <param name="error">Поток диагностики: предупреждения, конфликты, журнал попыток, прогресс.</param>
    /// <param name="environment">Транспорт, часы, ожидание и переменные окружения.</param>
    /// <exception cref="ArgumentNullException">Аргумент — <see langword="null"/>.</exception>
    public static async Task<int> Run(string[] args, CancellationToken cancellationToken, TextWriter output, TextWriter error, RunnerEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(environment);

        var log = new CliOutput(output, error);
        try
        {
            // Уже отменённый вызов не разбирает аргументы и не создаёт транспорт.
            cancellationToken.ThrowIfCancellationRequested();

            // Секреты из окружения маскируются в любом выводе ещё до разбора аргументов.
            log.Protect(
            [
                environment.GetEnvironmentVariable(CommandLineParser.UsernameVariable),
                environment.GetEnvironmentVariable(CommandLineParser.PasswordVariable),
            ]);

            switch (CommandLineParser.Parse(args, environment.GetEnvironmentVariable))
            {
                case CommandLineHelp:
                    log.Out(CommandLineParser.Usage);
                    return ExitCodes.Success;

                case CommandLineError invalid:
                    foreach (var message in invalid.Errors)
                    {
                        log.Error(message);
                    }

                    log.Note("Справка по командам и опциям: --help.");
                    return ExitCodes.InvalidInput;

                case CommandLineInvocation invocation:
                    if (invocation.Options.Credentials is { } credentials)
                    {
                        log.Protect([credentials.Username, credentials.Password]);
                    }

                    if (invocation.Options.PasswordOnCommandLine)
                    {
                        log.Warning(
                            $"Пароль задан в командной строке и виден в списке процессов; лучше задать его переменной окружения " +
                            $"{CommandLineParser.PasswordVariable}.");
                    }

                    var context = new CliContext(environment, log);
                    return invocation.Command switch
                    {
                        CliCommand.Collect => await CollectCommand.RunAsync(invocation, context, cancellationToken),
                        // Осмотр кеша синхронный: ни сбора, ни ожиданий — только чтение кеша и поиск по нему.
                        CliCommand.Cache => CacheVerifyCommand.Run(invocation, context, cancellationToken),
                        _ => await ResolveCommand.RunAsync(invocation, context, cancellationToken),
                    };

                default:
                    return ExitCodes.UnexpectedError;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            log.TryNote("Отменено.");
            return ExitCodes.Cancelled;
        }
        catch (UsageException exception)
        {
            log.TryError(exception.Message);
            return ExitCodes.InvalidInput;
        }
        catch (CacheException exception)
        {
            // Кеш, который никогда не собирали, или повреждённый: это ошибка данных, а не «решения нет».
            log.TryError(
                $"Кеш непригоден: {exception.Message}" +
                (exception.Path is null ? string.Empty : $" (файл {exception.Path}).") +
                " Выполните collect заново или укажите другой каталог опцией --cache.");
            return ExitCodes.CollectionFailed;
        }
        catch (Exception exception)
        {
            log.TryError($"Непредвиденная ошибка ({exception.GetType().Name}): {exception.Message}");
            return ExitCodes.UnexpectedError;
        }
    }
}

/// <summary>Ошибка конфигурации, найденная при построении настроек библиотеки, — код выхода 5.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>Окружение одной команды и её вывод.</summary>
internal sealed class CliContext(RunnerEnvironment environment, CliOutput log)
{
    /// <summary>Транспорт, часы, ожидание и переменные окружения.</summary>
    public RunnerEnvironment Environment { get; } = environment;

    /// <summary>Вывод команды: результат в stdout, диагностика в stderr, без секретов.</summary>
    public CliOutput Log { get; } = log;
}

/// <summary>
/// Вывод CLI: результат — в stdout, диагностика — в stderr. Журнал попыток приходит из параллельных задач сбора, поэтому
/// запись сериализована; известные учётные данные маскируются во всём, что сюда попадает, — в том числе в тексте
/// непредвиденного исключения (ТЗ §4.4: секреты не попадают в сообщения ошибок и логи).
/// </summary>
internal sealed class CliOutput(TextWriter output, TextWriter error)
{
    private const string Mask = "***";

    private readonly object _gate = new();
    private readonly List<string> _secrets = [];

    /// <summary>Добавляет значения, которые никогда не должны появиться в выводе.</summary>
    public void Protect(IEnumerable<string?> secrets)
    {
        lock (_gate)
        {
            foreach (var secret in secrets)
            {
                if (!string.IsNullOrEmpty(secret) && !_secrets.Contains(secret, StringComparer.Ordinal))
                {
                    _secrets.Add(secret);
                }
            }

            // Длинные первыми: секрет, содержащий другой секрет, маскируется целиком.
            _secrets.Sort(static (left, right) => right.Length.CompareTo(left.Length));
        }
    }

    /// <summary>Строка результата — в stdout.</summary>
    public void Out(string line) => Write(output, string.Empty, line);

    /// <summary>Строка диагностики без пометки — в stderr.</summary>
    public void Note(string line) => Write(error, string.Empty, line);

    /// <summary>Предупреждение — в stderr.</summary>
    public void Warning(string line) => Write(error, "Предупреждение: ", line);

    /// <summary>Ошибка — в stderr.</summary>
    public void Error(string line) => Write(error, "Ошибка: ", line);

    /// <summary>Строка без пометки — в stderr; не прерывает обработку исключения, если поток вывода недоступен.</summary>
    public void TryNote(string line) => TryWrite(error, string.Empty, line);

    /// <summary>Ошибка, которая не должна прервать обработку исключения, если поток вывода недоступен.</summary>
    public void TryError(string line) => TryWrite(error, "Ошибка: ", line);

    private void TryWrite(TextWriter writer, string prefix, string line)
    {
        try
        {
            Write(writer, prefix, line);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // Поток вывода закрыт: код выхода всё равно возвращается вызывающему коду.
        }
    }

    private void Write(TextWriter writer, string prefix, string line)
    {
        lock (_gate)
        {
            var text = line;
            foreach (var secret in _secrets)
            {
                text = text.Replace(secret, Mask, StringComparison.Ordinal);
            }

            writer.WriteLine(prefix + text);
        }
    }
}

/// <summary>Чтение файла требований с перекрытием стратегии из командной строки.</summary>
internal static class RequirementsLoader
{
    /// <summary>
    /// Читает <c>requirements.json</c>; при ошибке печатает каждую и возвращает <see langword="null"/>. Стратегия
    /// <paramref name="strategy"/> перекрывает файл построением новых <see cref="Requirements"/>.
    /// </summary>
    public static Requirements? Load(string path, OptimizationStrategy? strategy, CliOutput log)
    {
        var result = RequirementsFile.Load(path);
        if (!result.IsSuccess)
        {
            foreach (var inputError in result.Errors)
            {
                log.Error($"{path}: {inputError}");
            }

            return null;
        }

        var requirements = result.Requirements!;
        return strategy is { } overridden && overridden != requirements.Optimization
            ? new Requirements(requirements.TargetFramework, requirements.Roots, requirements.Constraints, overridden, requirements.Prerelease)
            : requirements;
    }
}
