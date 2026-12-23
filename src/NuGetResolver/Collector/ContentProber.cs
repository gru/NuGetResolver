using NuGetResolver.Domain;

namespace NuGetResolver.Collector;

/// <summary>
/// Пробный GET содержимого пакета — обязательная проверка скачиваемости версии (ТЗ §9.4; задача 4, этап 2).
/// Наличие метаданных не доказывает доступность: подтверждением считаются только фактические байты пакета,
/// полученные с корректным ответом (200 или 206).
/// </summary>
/// <remarks>
/// <para>Запрос — <c>Range: bytes=0-16383</c>; при 206 или 200 из потока читается не больше 16 КБ, и поток
/// освобождается. Ответ, начинающийся с сигнатуры zip (<c>PK</c>), — <see cref="AvailabilityStatus.Available"/>;
/// иначе (например, HTML-страница логина с HTTP 200) — <see cref="AvailabilityStatus.Unknown"/> с причиной
/// <see cref="AvailabilityReason.ProtocolError"/>: «при сомнении считать результат неподтверждённым» (ТЗ §9.4 п. 4).</para>
/// <para>416/405 — один обычный GET без Range тем же правилом. HEAD никогда не отправляется: успех HEAD, как и
/// успешные метаданные, подтверждением не является. Весь пакет никогда не буферизуется и не сохраняется.</para>
/// <para>Классификация статусов, повторы и credentials — общие правила исполнителя запроса: 403/404/410 —
/// <see cref="AvailabilityStatus.Unavailable"/>, 401 — <see cref="AvailabilityReason.AuthenticationFailed"/>,
/// исчерпанные временные сбои — <see cref="AvailabilityReason.TemporaryFailure"/> (не <see langword="Unavailable"/>).</para>
/// </remarks>
public sealed class ContentProber
{
    /// <summary>Размер пробы: первые 16 КБ пакета.</summary>
    public const int ProbeSize = 16 * 1024;

    /// <summary>Заголовки пробного запроса: диапазон первых 16 КБ и содержимое без перекодирования.</summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> ProbeHeaders =
    [
        new("range", $"bytes=0-{ProbeSize - 1}"),
        new("accept-encoding", "identity"),
    ];

    private const string NotPackageContent = "ответ не является содержимым пакета";
    private const string NoPackageBytes = "ответ без данных пакета";

    private readonly HttpCallRunner _runner;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>
    /// Создаёт пробный GET.
    /// </summary>
    /// <param name="transport">Транспорт — единственный канал в сеть.</param>
    /// <param name="authenticator">Решает, передавать ли <c>Authorization</c>.</param>
    /// <param name="retryPolicy">Политика повторов; его часы по умолчанию дают и время проверки.</param>
    /// <param name="now">Часы времени проверки (<c>CheckedAt</c>) или <see langword="null"/> — часы политики.</param>
    public ContentProber(ITransport transport, RequestAuthenticator authenticator, RetryPolicy retryPolicy, Func<DateTimeOffset>? now = null)
        : this(transport, authenticator, retryPolicy, now, log: null)
    {
    }

    // То же с приёмником журнала попыток — для Collector'а, который ведёт журнал всего сбора.
    internal ContentProber(ITransport transport, RequestAuthenticator authenticator, RetryPolicy retryPolicy, Func<DateTimeOffset>? now, Action<CollectLogEntry>? log)
    {
        ArgumentNullException.ThrowIfNull(retryPolicy);
        _runner = new HttpCallRunner(transport, authenticator, retryPolicy, log);
        _now = now ?? retryPolicy.Now;
    }

    /// <summary>
    /// Проверяет скачиваемость версии по адресу содержимого и возвращает нормализованный результат с временем
    /// проверки и контекстом доступа.
    /// </summary>
    /// <exception cref="ArgumentException">Адрес не абсолютный, не http(s) или содержит userinfo.</exception>
    /// <exception cref="OperationCanceledException">Проверка отменена — в том числе во время ожидания повтора.</exception>
    public async Task<DownloadAvailability> ProbeAsync(Uri packageUri, AccessContext accessContext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(packageUri);
        ArgumentNullException.ThrowIfNull(accessContext);
        if (!HttpAddress.IsHttp(packageUri))
        {
            throw new ArgumentException("Адрес содержимого должен быть абсолютным http- или https-адресом.", nameof(packageUri));
        }

        if (!string.IsNullOrEmpty(packageUri.UserInfo))
        {
            throw new ArgumentException("Адрес содержимого не должен содержать учётные данные.", nameof(packageUri));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var call = await _runner.SendAsync(packageUri, ProbeHeaders, HttpEndpointKind.PackageContent, allowPlainGet: true, ReadPackageSignatureAsync, cancellationToken)
            .ConfigureAwait(false);
        var checkedAt = _now();
        if (call.Succeeded)
        {
            return DownloadAvailability.Available(call.Sends, call.StatusCode, checkedAt, accessContext);
        }

        var failure = call.Failure!;
        return failure.Verdict switch
        {
            HttpVerdict.Unavailable unavailable when failure.HttpStatus is int status =>
                DownloadAvailability.Unavailable(unavailable.Reason, failure.Attempts, status, checkedAt, accessContext),
            HttpVerdict.AuthenticationFailed =>
                DownloadAvailability.Unknown(AvailabilityReason.AuthenticationFailed, failure.Attempts, failure.HttpStatus, checkedAt, accessContext),
            HttpVerdict.Retry =>
                DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, failure.Attempts, failure.HttpStatus, checkedAt, accessContext),
            _ => DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, failure.Attempts, failure.HttpStatus, checkedAt, accessContext),
        };
    }

    /// <summary>
    /// Читает начало тела не больше <see cref="ProbeSize"/> байт: первые два байта <c>PK</c> — содержимое пакета;
    /// пустое тело и другой ответ — некорректный ответ (без повтора). Обрыв потока до данных бросает исключение
    /// транспорта — временную ошибку.
    /// </summary>
    private static async Task<bool> ReadPackageSignatureAsync(Stream content, CancellationToken cancellationToken)
    {
        var buffer = new byte[ProbeSize];
        var count = 0;
        while (count < 2)
        {
            var read = await content.ReadAsync(buffer.AsMemory(count, ProbeSize - count), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            count += read;
        }

        if (count < 2)
        {
            throw new InvalidResponseException(NoPackageBytes);
        }

        if (buffer[0] != (byte)'P' || buffer[1] != (byte)'K')
        {
            throw new InvalidResponseException(NotPackageContent);
        }

        return true;
    }
}
