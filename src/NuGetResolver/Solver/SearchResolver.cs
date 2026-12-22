using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Вход поиска задачи 3 (ТЗ §6.3, §6.4, §7, §10.2): перебор версий roots и дополнительных pins с обеими стратегиями
/// оптимизации и честными статусами — поверх естественного разрешения задачи 2. Строго offline: метаданные читаются
/// только через <see cref="IMetadataSnapshot"/>, по одному общему каталогу фактов на вызов.
/// </summary>
/// <remarks>
/// <para><see cref="Search"/> — backtracking с распространением ограничений, мемоизацией состояний и branch-and-bound:
/// комбинации версий roots (MRV, свежие версии первыми), внутри комбинации — итеративное углубление по числу pins.
/// Каждое состояние оценивается одним вызовом <see cref="NaturalResolver"/>; отсечения строгие — ветвь отсекается,
/// только когда её нижняя оценка строго хуже действующего решения.</para>
/// <para>Статусы поиска — <see cref="SearchStatus.Optimal"/>, <see cref="SearchStatus.Feasible"/>,
/// <see cref="SearchStatus.Unsatisfiable"/>, <see cref="SearchStatus.IncompleteMetadata"/>,
/// <see cref="SearchStatus.SearchLimitReached"/>; <c>InvalidInput</c> назначает парсер ввода, несогласованные
/// аргументы и опции — исключения. Статус проверки NuGet всегда <see cref="NuGetValidationStatus.NotRun"/>.</para>
/// <para>Не потокобезопасен: один экземпляр на вызов или на поток; состояния между вызовами не хранит.</para>
/// </remarks>
public sealed class SearchResolver
{
    private readonly NaturalResolver _natural;
    private readonly SearchOptions _options;

    /// <summary>
    /// Создаёт поиск.
    /// </summary>
    /// <param name="snapshot">Стабильный snapshot метаданных — единственный источник данных.</param>
    /// <param name="targetFramework">Целевой TFM — конкретная поддерживаемая платформа.</param>
    /// <param name="prereleasePolicy">Политика prerelease для всех диапазонов разрешения.</param>
    /// <param name="options">Пределы и часы; по умолчанию <see cref="SearchOptions"/> без аргументов.</param>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> или <paramref name="targetFramework"/> равен null.</exception>
    /// <exception cref="ArgumentException"><paramref name="targetFramework"/> — не конкретная поддерживаемая платформа.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="prereleasePolicy"/> — неизвестная политика.</exception>
    public SearchResolver(IMetadataSnapshot snapshot, NuGetFramework targetFramework, PrereleasePolicy prereleasePolicy, SearchOptions? options = null)
    {
        _options = options ?? new SearchOptions();
        _natural = new NaturalResolver(snapshot, targetFramework, prereleasePolicy, _options.NaturalResolution);
    }

    /// <summary>Snapshot, над которым работает поиск.</summary>
    public IMetadataSnapshot Snapshot => _natural.Snapshot;

    /// <summary>Целевой TFM.</summary>
    public NuGetFramework TargetFramework => _natural.TargetFramework;

    /// <summary>Политика prerelease.</summary>
    public PrereleasePolicy PrereleasePolicy => _natural.PrereleasePolicy;

    /// <summary>Пределы и часы поиска.</summary>
    public SearchOptions Options => _options;

    /// <summary>
    /// Ищет лучший каталог: версии всех roots и необходимые дополнительные pins по стратегии
    /// <see cref="Requirements.Optimization"/>, со статусом оптимальности либо объяснимым отказом.
    /// </summary>
    /// <param name="requirements">Требования запуска; TFM и политика prerelease должны совпадать с параметрами поиска.</param>
    /// <param name="cancellationToken">Токен отмены; проверяется на каждом посещении состояния и внутри каждого естественного разрешения.</param>
    /// <returns>Результат поиска — модель ТЗ §10.1.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="requirements"/> равен null.</exception>
    /// <exception cref="ArgumentException">TFM или политика prerelease требований не совпадают с параметрами поиска.</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён; результат не выдаётся.</exception>
    public SearchResult Search(Requirements requirements, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        cancellationToken.ThrowIfCancellationRequested();
        CheckRequirements(requirements);

        // Подготовка: один каталог фактов на вызов — snapshot читается один раз на (ID, версия).
        var catalog = _natural.CreateCatalog();
        var domains = new SearchDomains(requirements, _natural, catalog);
        var builder = new SearchResultBuilder(requirements, _natural, domains, _options);

        // Шаг 0: пустое пересечение собственных диапазонов root — Unsatisfiable без единого чтения snapshot.
        for (var i = 0; i < requirements.Roots.Count; i++)
        {
            if (PackageVersionRange.IntersectAll(domains.Own[i]) is null)
            {
                return builder.EmptyIntersection(requirements.Roots[i]);
            }
        }

        // Досрочный выход при пустом домене root: доказанно пустой — Unsatisfiable независимо от прочих; иначе IncompleteMetadata.
        domains.LoadRootCandidates(cancellationToken);
        if (domains.Roots.Any(static root => root.Candidates.Eligible.Count == 0))
        {
            return builder.EmptyRootDomain(domains.Roots.Any(static root => root.Candidates.Eligible.Count == 0 && root.Candidates.IsComplete));
        }

        var objective = new SearchObjective(requirements.Optimization, domains.Roots);
        var engine = new SearchEngine(requirements, _natural, catalog, objective, domains, _options, cancellationToken);
        engine.RecordRootIncompleteness();
        var run = engine.Run();
        return new SearchResultBuilder(requirements, _natural, domains, _options, objective, engine).Build(run);
    }

    // TFM и политика требований обязаны совпасть с параметрами поиска — как у NaturalResolver для фиксированных наборов.
    private void CheckRequirements(Requirements requirements)
    {
        if (!NuGetFramework.Equals(requirements.TargetFramework, TargetFramework))
        {
            throw new ArgumentException(
                $"Целевой TFM требований ({TargetFrameworks.GetCanonicalName(requirements.TargetFramework)}) не совпадает с TFM поиска ({TargetFrameworks.GetCanonicalName(TargetFramework)}).",
                nameof(requirements));
        }

        if (requirements.Prerelease != PrereleasePolicy)
        {
            throw new ArgumentException(
                $"Политика prerelease требований ({requirements.Prerelease}) не совпадает с политикой поиска ({PrereleasePolicy}).",
                nameof(requirements));
        }
    }
}
