namespace NuGetResolver.Storage;

/// <summary>Один файл кеша: относительный путь с «/» и полный путь.</summary>
internal readonly record struct CacheFile(string RelativePath, string FullPath);

/// <summary>
/// Дерево кеша, прочитанное за один обход без следования по символическим ссылкам и другим точкам повторной
/// обработки: обычные файлы (кроме временных), оставшиеся временные файлы и ссылки.
/// </summary>
internal sealed class CacheTree
{
    /// <summary>Все файлы кеша, кроме временных, в ординальном порядке относительных путей.</summary>
    public required IReadOnlyList<CacheFile> Files { get; init; }

    /// <summary>Полные пути оставшихся временных файлов атомарной записи, в ординальном порядке.</summary>
    public required IReadOnlyList<string> TempFiles { get; init; }

    /// <summary>Относительные пути с «/» всех найденных ссылок — файлов и каталогов, — в ординальном порядке.</summary>
    public required IReadOnlyList<string> Links { get; init; }
}

/// <summary>
/// Файлы кеша (ТЗ §9.3: атомарные записи): перечисление дерева, атомарная замена файла и уборка временных файлов,
/// оставшихся после сбоя.
/// </summary>
/// <remarks>
/// Символические ссылки и другие точки повторной обработки не читаются и не обходятся: файловая система не может
/// вывести чтение за пределы корня, а читатель узнаёт о ссылках из <see cref="CacheTree.Links"/>. Запись тоже не
/// следует по ссылке: если компонент пути записи — ссылка, запись отклоняется (<see cref="CacheException"/>), иначе
/// файл появился бы за пределами корня кеша. Сам корень кеша может быть открыт по пути-ссылке — это легально.
/// </remarks>
internal static class CacheFiles
{
    /// <summary>
    /// Читает дерево кеша за один обход, ничего не меняя. Временные файлы только перечисляются: убирает их
    /// <see cref="DeleteTempFiles"/>, и только открытие кеша для записи.
    /// </summary>
    /// <remarks>
    /// Удаляет временные файлы только открытие кеша для записи, и только после того, что каталог принят. Чтение
    /// snapshot'а кеш не меняет и, что важнее, не может удалить временный файл записи, которая идёт в этот момент в
    /// другом процессе: такой файл отличить от оставшегося после сбоя нельзя, а его удаление сорвало бы чужую запись.
    /// </remarks>
    /// <exception cref="CacheException">Дерево кеша не удалось прочитать.</exception>
    public static CacheTree Enumerate(string rootFullPath)
    {
        var files = new List<CacheFile>();
        var tempFiles = new List<string>();
        var links = new List<string>();
        try
        {
            Walk(rootFullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException($"Не удалось прочитать каталог кеша «{rootFullPath}»: {exception.Message}", innerException: exception);
        }

        files.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        tempFiles.Sort(StringComparer.Ordinal);
        links.Sort(StringComparer.Ordinal);
        return new CacheTree { Files = files, TempFiles = tempFiles, Links = links };

        // Обход вглубь без следования по ссылкам: ссылка — запись дерева, а не каталог или файл кеша.
        void Walk(string directory)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    links.Add(CachePath.RelativePath(rootFullPath, entry.FullName));
                    continue;
                }

                if (entry is DirectoryInfo subdirectory)
                {
                    Walk(subdirectory.FullName);
                    continue;
                }

                if (CachePath.IsTempFile(entry.Name))
                {
                    tempFiles.Add(entry.FullName);
                    continue;
                }

                files.Add(new CacheFile(CachePath.RelativePath(rootFullPath, entry.FullName), entry.FullName));
            }
        }
    }

    /// <summary>
    /// Удаляет оставшиеся временные файлы по возможности: неудалённый временный файл остаётся и игнорируется при
    /// следующем открытии.
    /// </summary>
    public static void DeleteTempFiles(IReadOnlyList<string> tempFiles)
    {
        foreach (var path in tempFiles)
        {
            TryDelete(path);
        }
    }

    /// <summary>Читает файл кеша целиком.</summary>
    /// <exception cref="IOException">Файл не удалось прочитать.</exception>
    /// <exception cref="UnauthorizedAccessException">Нет доступа к файлу.</exception>
    public static byte[] ReadAll(CacheFile file)
    {
        using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>
    /// Атомарно заменяет файл кеша: содержимое пишется во временный файл в том же каталоге, поток закрывается, затем
    /// временный файл переименовывается поверх прежней записи. Прерванная запись оставляет прежнюю запись на месте:
    /// либо виден старый файл, либо новый.
    /// </summary>
    /// <remarks>
    /// Запись не следует по ссылкам: каталог на любом уровне пути записи, оказавшийся символической ссылкой или
    /// другой точкой повторной обработки, — отказ (<see cref="CacheException"/>), иначе файл был бы создан за
    /// пределами корня кеша. Файл-ссылка на месте записи заменяется целиком (переименование поверх неё), её цель
    /// не трогается.
    /// </remarks>
    /// <exception cref="CacheException">Записать файл не удалось либо путь записи проходит через ссылку.</exception>
    public static void WriteAtomically(string rootFullPath, string relativePath, byte[] content)
    {
        var fullPath = CachePath.ToSystemPath(rootFullPath, relativePath);
        EnsureNoLinkedDirectory(rootFullPath, fullPath, relativePath, "Запись");
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + CachePath.TempSuffix;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException(
                $"Не удалось записать файл кеша «{relativePath}»: {exception.Message}",
                path: relativePath,
                innerException: exception);
        }
        finally
        {
            // После сбоя временный файл не оставляется; после успешного переименования его уже нет.
            TryDelete(temporaryPath);
        }
    }

    /// <summary>
    /// Удаляет каталог внутри кеша со всем содержимым. Ссылки внутри удаляются сами по себе, без следования по ним:
    /// цель ссылки не трогается. Сам удаляемый путь тоже не следует по ссылке-каталогу на пути к нему: удаление идёт
    /// с тем же предохранителем, что и запись, иначе файлы исчезали бы за пределами корня кеша.
    /// </summary>
    /// <exception cref="CacheException">Путь выходит за пределы корня кеша, проходит через ссылку либо удалить каталог
    /// не удалось.</exception>
    public static void DeleteDirectory(string rootFullPath, string relativePath)
    {
        var fullPath = CachePath.ToSystemPath(rootFullPath, relativePath);
        if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
        {
            return;
        }

        EnsureNoLinkedDirectory(rootFullPath, fullPath, relativePath, "Удаление");
        try
        {
            Directory.Delete(fullPath, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException(
                $"Не удалось удалить каталог кеша «{relativePath}»: {exception.Message}",
                path: relativePath,
                innerException: exception);
        }
    }

    /// <summary>Удаляет один файл кеша, если он есть. Отсутствующий файл — не ошибка. Каталог на пути к файлу не
    /// следует по ссылке-каталогу (тот же предохранитель, что у записи); файл-ссылка удаляется сама, её цель не
    /// трогается.</summary>
    /// <exception cref="CacheException">Путь выходит за пределы корня кеша, проходит через ссылку либо удалить файл
    /// не удалось.</exception>
    public static void DeleteFile(string rootFullPath, string relativePath)
    {
        var fullPath = CachePath.ToSystemPath(rootFullPath, relativePath);
        EnsureNoLinkedDirectory(rootFullPath, fullPath, relativePath, "Удаление");
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException(
                $"Не удалось удалить файл кеша «{relativePath}»: {exception.Message}",
                path: relativePath,
                innerException: exception);
        }
    }

    // Ни один каталог под корнем на пути операции не является ссылкой: иначе запись ушла бы за пределы корня кеша,
    // а удаление уничтожило бы файлы за его пределами. Сам корень не проверяется: кеш может быть открыт по
    // пути-ссылке. Последний компонент не проверяется: файл-ссылка заменяется целиком переименованием поверх неё и
    // удаляется сама, её цель не трогается; ссылка-каталог, удаляемая сама, тоже удаляется без следования по ней.
    private static void EnsureNoLinkedDirectory(string rootFullPath, string fullPath, string relativePath, string operation)
    {
        var root = Path.GetFullPath(rootFullPath);
        var current = root;
        var segments = Path.GetRelativePath(current, fullPath).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments.Take(Math.Max(0, segments.Length - 1)))
        {
            current = Path.Combine(current, segment);
            if (IsLink(current))
            {
                throw new CacheException(
                    $"{operation} «{relativePath}» не выполняется: каталог кеша «{CachePath.RelativePath(root, current)}» — символическая ссылка. " +
                    "Удалите ссылку или весь каталог кеша.",
                    path: relativePath);
            }
        }
    }

    /// <summary>Является ли путь символической ссылкой или другой точкой повторной обработки. Атрибуты читаются у самой
    /// ссылки (lstat), а не у её цели; несуществующий путь — не ссылка.</summary>
    internal static bool IsLink(string fullPath)
    {
        try
        {
            return File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Не удалось удалить — файл остаётся и игнорируется при следующем открытии.
        }
    }
}
