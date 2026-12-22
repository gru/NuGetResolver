namespace NuGetResolver.Solver;

/// <summary>
/// Чем зафиксирована версия пакета в разрешении (ТЗ §3, §6.2): root — обязательный пакет из секции
/// <c>packages</c>; pin — дополнительная центральная версия пакета, который в <c>packages</c> не входит.
/// </summary>
public enum FixedVersionKind
{
    /// <summary>Обязательный пакет: его версию перебирает поиск задачи 3.</summary>
    Root = 0,

    /// <summary>Дополнительный pin: версию подбирает поиск задачи 3; сам по себе корневой зависимостью не является.</summary>
    Pin = 1,
}

/// <summary>
/// Роль диапазона при проверке версии (ТЗ §4.2, §6.2). Пользовательские диапазоны обеих секций требований
/// проверяются одной политикой prerelease (<see cref="Domain.PackageVersionRange.SatisfiesAsRoot"/>); диапазоны
/// зависимостей — по правилу NuGet, которому нужна prerelease-граница
/// (<see cref="Domain.PackageVersionRange.SatisfiesAsDependency"/>).
/// </summary>
public enum RangeUsage
{
    /// <summary>Диапазон из секций <c>packages</c> или <c>constraints</c>.</summary>
    Root = 0,

    /// <summary>Диапазон, объявленный зависимостью версии пакета.</summary>
    Dependency = 1,
}
