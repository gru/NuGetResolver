using System.Globalization;

namespace NuGetResolver.Collector;

/// <summary>
/// Политика повторных попыток (ТЗ §9.6; задача 4, этап 2): экспоненциальная задержка с jitter, учёт
/// <c>Retry-After</c>, настраиваемые часы, генератор и ожидание — в тестах они управляемые, реального ожидания нет.
/// </summary>
/// <remarks>
/// <para>Задержка перед попыткой <c>n</c> (после <c>n−1</c> неудачных): <c>min(maxDelay, initialDelay·2^(n−1))</c>
/// с jitter-множителем из <c>[0.5, 1)</c> от введённого генератора. <c>Retry-After</c> (секунды или HTTP-дата)
/// увеличивает задержку до <c>max(задержка, Retry-After)</c>; <c>Retry-After</c> больше <see cref="MaxRetryAfter"/>
/// останавливает обмен со статусом временной ошибки — раньше допустимого времени запрос не повторяется.</para>
/// <para>Политика не знает, что повторять: какие ответы временными, решает <see cref="HttpClassifier"/>; 401 и
/// обычный GET после 416/405 — не повторы по этой политике (каждый выполняется один раз).</para>
/// </remarks>
public sealed class RetryPolicy
{
    /// <summary>Рекомендуемое число попыток всего: исходная и две повторные.</summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>Рекомендуемая начальная задержка — 1 секунда.</summary>
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(1);

    /// <summary>Рекомендуемое ограничение задержки — 30 секунд.</summary>
    public static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>Рекомендуемый предел <c>Retry-After</c> — 30 секунд.</summary>
    public static readonly TimeSpan DefaultMaxRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>Нижняя граница jitter-множителя: задержка не меньше половины базовой.</summary>
    public const double JitterFloor = 0.5;

    private static readonly string[] HttpDateFormats =
    [
        "R",
        "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
        "ddd MMM d HH:mm:ss yyyy",
    ];

    private const DateTimeStyles HttpDateStyles =
        DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    /// <summary>
    /// Создаёт политику. Параметры <see cref="TimeSpan"/>, равные <see langword="default"/>, принимают
    /// рекомендуемые значения ТЗ (1 с, 30 с, 30 с).
    /// </summary>
    /// <param name="maxAttempts">Максимальное число попыток (исходная плюс повторы) — не меньше 1.</param>
    /// <param name="initialDelay">Задержка перед второй попыткой (до jitter).</param>
    /// <param name="maxDelay">Ограничение задержки — не меньше начальной.</param>
    /// <param name="maxRetryAfter">Наибольший <c>Retry-After</c>, который ещё ожидается.</param>
    /// <param name="now">Часы для HTTP-дат <c>Retry-After</c>; по умолчанию — системные.</param>
    /// <param name="random">Генератор равномерно распределённых чисел из <c>[0, 1)</c>; по умолчанию — системный.</param>
    /// <param name="delay">Ожидание, отзываемое токеном; по умолчанию — настоящее.</param>
    /// <exception cref="ArgumentOutOfRangeException">Число попыток меньше 1, отрицательная задержка или ограничение
    /// меньше начальной задержки.</exception>
    public RetryPolicy(
        int maxAttempts = DefaultMaxAttempts,
        TimeSpan initialDelay = default,
        TimeSpan maxDelay = default,
        TimeSpan maxRetryAfter = default,
        Func<DateTimeOffset>? now = null,
        Func<double>? random = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), maxAttempts, "Число попыток должно быть не меньше 1.");
        }

        InitialDelay = initialDelay == default ? DefaultInitialDelay : initialDelay;
        MaxDelay = maxDelay == default ? DefaultMaxDelay : maxDelay;
        MaxRetryAfter = maxRetryAfter == default ? DefaultMaxRetryAfter : maxRetryAfter;
        if (InitialDelay < TimeSpan.Zero || MaxDelay < TimeSpan.Zero || MaxRetryAfter < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelay), "Задержки не могут быть отрицательными.");
        }

        if (MaxDelay < InitialDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), maxDelay, "Ограничение задержки не может быть меньше начальной задержки.");
        }

        MaxAttempts = maxAttempts;
        Now = now ?? (static () => DateTimeOffset.UtcNow);
        Random = random ?? System.Random.Shared.NextDouble;
        Delay = delay ?? Task.Delay;
    }

    /// <summary>Максимальное число попыток (исходная плюс повторы временных ошибок).</summary>
    public int MaxAttempts { get; }

    /// <summary>Начальная задержка (до jitter).</summary>
    public TimeSpan InitialDelay { get; }

    /// <summary>Ограничение задержки.</summary>
    public TimeSpan MaxDelay { get; }

    /// <summary>Наибольший <c>Retry-After</c>, который ещё ожидается.</summary>
    public TimeSpan MaxRetryAfter { get; }

    /// <summary>Часы — «сейчас» для HTTP-дат <c>Retry-After</c>.</summary>
    public Func<DateTimeOffset> Now { get; }

    /// <summary>Генератор jitter: числа из <c>[0, 1)</c>.</summary>
    public Func<double> Random { get; }

    /// <summary>Ожидание, отзываемое токеном.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; }

    /// <summary>
    /// Задержка повтора после <paramref name="failedAttempt"/>-й неудачной попытки:
    /// <c>min(maxDelay, initialDelay·2^(n−1))</c> с jitter-множителем из <c>[0.5, 1)</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Номер попытки меньше 1.</exception>
    public TimeSpan BackoffDelay(int failedAttempt)
    {
        if (failedAttempt < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(failedAttempt), failedAttempt, "Номер неудачной попытки начинается с 1.");
        }

        // Показатель ограничен: 2^62 от любого реального initialDelay уже превышает MaxDelay, переполнения нет.
        var baselineTicks = Math.Min(MaxDelay.Ticks, InitialDelay.Ticks * Math.Pow(2, Math.Min(failedAttempt - 1, 62)));
        var jitter = JitterFloor + (1 - JitterFloor) * Sample();
        var ticks = (long)Math.Round(baselineTicks * jitter);
        if (ticks >= baselineTicks)
        {
            // Множитель строго меньше единицы: округление не должно превратить его в единицу.
            ticks = Math.Max(0, (long)baselineTicks - 1);
        }

        return TimeSpan.FromTicks(ticks);
    }

    /// <summary>
    /// Разбирает <c>Retry-After</c>: секунды (целые, неотрицательные) или HTTP-дата относительно <see cref="Now"/>.
    /// Дата в прошлом даёт нулевую задержку; непредставимо большое число секунд — <see cref="TimeSpan.MaxValue"/>.
    /// </summary>
    /// <returns>Задержка или <see langword="null"/>, если заголовок отсутствует или некорректен (такой
    /// игнорируется, как требует RFC 9110).</returns>
    public TimeSpan? ParseRetryAfter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (IsAllDigits(text))
        {
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? FromSecondsClamped(seconds)
                : TimeSpan.MaxValue;
        }

        return TryParseHttpDate(text, out var date) ? Max(TimeSpan.Zero, date - Now()) : null;
    }

    /// <summary>
    /// Задержка перед повтором после <paramref name="failedAttempt"/>-й неудачной попытки с учётом
    /// <paramref name="retryAfter"/>: <c>max(задержка, Retry-After)</c>.
    /// </summary>
    /// <returns><see langword="null"/>, если <c>Retry-After</c> превышает <see cref="MaxRetryAfter"/> — обмен
    /// останавливается со статусом временной ошибки.</returns>
    public TimeSpan? DelayBeforeRetry(int failedAttempt, string? retryAfter)
    {
        var delay = BackoffDelay(failedAttempt);
        if (ParseRetryAfter(retryAfter) is { } serverDelay)
        {
            if (serverDelay > MaxRetryAfter)
            {
                return null;
            }

            if (serverDelay > delay)
            {
                delay = serverDelay;
            }
        }

        return delay;
    }

    /// <summary>Ожидает задержку; ожидание отзывается токеном (<see cref="OperationCanceledException"/>).</summary>
    public Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "Задержка не может быть отрицательной.");
        }

        return Delay(delay, cancellationToken);
    }

    private double Sample()
    {
        var sample = Random();
        if (double.IsNaN(sample))
        {
            sample = 0;
        }

        return Math.Clamp(sample, 0.0, Math.BitDecrement(1.0));
    }

    private static bool IsAllDigits(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var character in text)
        {
            if (!char.IsAsciiDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static TimeSpan FromSecondsClamped(long seconds) =>
        seconds >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    private static bool TryParseHttpDate(string text, out DateTimeOffset date)
    {
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, HttpDateStyles, out date))
        {
            return true;
        }

        foreach (var format in HttpDateFormats)
        {
            if (DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, HttpDateStyles, out date))
            {
                return true;
            }
        }

        return false;
    }
}
