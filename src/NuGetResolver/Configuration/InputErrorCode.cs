namespace NuGetResolver.Configuration;

/// <summary>
/// Код ошибки ввода (ТЗ §4.1, §12: статус <see cref="Domain.SearchStatus.InvalidInput"/>): его читает машина,
/// человек читает <see cref="InputError.Message"/> и место в JSON.
/// </summary>
public enum InputErrorCode
{
    /// <summary>Некорректный JSON: синтаксис, комментарий, висячая запятая, лишнее содержимое, пустой документ.</summary>
    MalformedJson = 0,

    /// <summary>Неверный тип JSON-значения: строка вместо bool, массив или null вместо объекта и т. п.</summary>
    UnexpectedJsonType = 1,

    /// <summary>Неизвестное поле в корне документа (значения секций полей не имеют — там <see cref="UnexpectedJsonType"/>).</summary>
    UnknownProperty = 2,

    /// <summary>Отсутствует обязательное поле (<c>targetFramework</c>, <c>packages</c>).</summary>
    MissingRequiredProperty = 3,

    /// <summary>Секция <c>packages</c> пуста — нужен хотя бы один root.</summary>
    EmptyPackages = 4,

    /// <summary>Один и тот же ключ дважды в одном JSON-объекте (точное совпадение имени).</summary>
    DuplicateJsonProperty = 5,

    /// <summary>Дубликат ID в одной секции после нормализации регистра (<c>PackageA</c> и <c>PACKAGEA</c>).</summary>
    DuplicatePackageId = 6,

    /// <summary>Ключ секции — недопустимый ID пакета: не соответствует синтаксису ID NuGet (буквы, цифры, «_» через «.» и «-»).</summary>
    InvalidPackageId = 7,

    /// <summary>Недопустимый диапазон версий, включая floating range кроме «*» и пустой диапазон.</summary>
    InvalidVersionRange = 8,

    /// <summary>
    /// Недопустимый целевой TFM: мусор, Unsupported, «any», «net» без версии, portable без известного профиля,
    /// а также строки, которые NuGet молча читает как другую платформу («net10» — .NET Framework 1.0).
    /// </summary>
    InvalidTargetFramework = 9,

    /// <summary>Неизвестный режим <c>optimization</c> (допустимы только <c>minimal</c> и <c>latest</c>).</summary>
    UnknownOptimizationMode = 10,

    /// <summary>
    /// При запрещающей политике (<c>allowPrerelease: false</c>) запрошены только prerelease-версии: точная
    /// prerelease-версия или диапазон без стабильных версий.
    /// </summary>
    PrereleaseNotAllowed = 11,

    /// <summary>
    /// Вход нельзя прочесть как текст: это не корректный UTF-8 (байты, файл) или строка содержит неполные суррогатные
    /// пары UTF-16.
    /// </summary>
    InvalidEncoding = 12,

    /// <summary>Файл требований не удалось прочитать (не найден, нет доступа, ошибка ввода-вывода).</summary>
    FileReadError = 13,
}
