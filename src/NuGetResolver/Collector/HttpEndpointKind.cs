namespace NuGetResolver.Collector;

/// <summary>
/// Тип endpoint источника V3 (задача 4, этап 2; ТЗ §9.5: «применять классификацию с учётом типа endpoint
/// (feed-level, package-level, version-level)»).
/// </summary>
/// <remarks>
/// От типа зависит трактовка одного и того же статуса: 403 на service index — <c>SourceAccessDenied</c> (данные
/// источника неполны), 403 на ресурсе пакета — штатная недоступность пакета; 416/405 на содержимом — повод повторить
/// обычным GET, на метаданных — ошибка протокола.
/// </remarks>
public enum HttpEndpointKind
{
    /// <summary>Service index источника — общий ресурс, необходимый для работы feed (feed-level).</summary>
    ServiceIndex = 0,

    /// <summary>Метаданные пакета: flat container, registration index, страница и лист (package-level, version-level).</summary>
    PackageMetadata = 1,

    /// <summary>Содержимое пакета — файл <c>.nupkg</c> (version-level).</summary>
    PackageContent = 2,
}
