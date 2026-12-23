namespace NuGetResolver.Storage;

/// <summary>
/// Ошибка файлового кеша (ТЗ §9.2–9.3): кеш другой схемы, отсутствующий или повреждённый манифест, два имени с одним
/// ключом кеша, неудачная запись. Отдельный тип, чтобы оркестратор отличал проблемы кеша от ошибок ввода и сети.
/// </summary>
/// <remarks>
/// Повреждённая отдельная запись манифеста не касается: она не бросает исключений, а читается как отсутствующая
/// с причиной <c>Corrupted</c> и попадает в <c>CorruptedFiles</c> snapshot'а.
/// </remarks>
public sealed class CacheException : Exception
{
    /// <summary>Создаёт ошибку кеша с сообщением.</summary>
    public CacheException(string message)
        : base(message)
    {
    }

    /// <summary>Создаёт ошибку кеша с сообщением и внутренним исключением.</summary>
    public CacheException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Создаёт ошибку кеша с сообщением, относительным путём файла кеша и внутренним исключением.</summary>
    public CacheException(string message, string? path, Exception? innerException = null)
        : base(message, innerException)
    {
        Path = path;
    }

    /// <summary>
    /// Относительный путь файла кеша, к которому относится ошибка (с разделителем «/»), или <see langword="null"/>,
    /// если ошибка относится к кешу целиком.
    /// </summary>
    public string? Path { get; }
}
