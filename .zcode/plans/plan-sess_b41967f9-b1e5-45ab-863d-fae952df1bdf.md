# Задача 7 — CLI: `collect` и `resolve`

## Context

Задачи 1–6 дают всю логику программно, но `Program.cs` — заглушка, а `Commands/` пуста. Задача 7 (`tasks/07-cli-collect-resolve.md`) доводит инструмент до пользователя: две команды, понятные exit codes, отмена по Ctrl-C, «`resolve` без `--refresh` никогда не обращается к feeds, при ошибке существующий файл результата не тронут, секреты не попадают никуда».

Решение — тонкий слой оркестрации над готовыми контрактами (`RequirementsFile`, `Collector`, `CacheStore`, `SearchResolver`, `PropsWriter`, `ReportWriter`). Solver, Collector, Storage, Output и Domain не меняются, новых пакетов нет.

## Решения там, где файл задачи молчит

1. **`--report` подключается по-настоящему** (задача 6 закоммичена): отчёт пишется и без решения, каталог создаётся; в `settings` — только эффективные значения (стратегия, лимиты поиска, attempts, таймауты и задержки retry, параллелизм, TTL доступности), без credentials, идентификатора контекста доступа и URL.
2. **`--time-limit` по умолчанию 60 s**, часы настоящие (`Stopwatch`) вне Solver. Каждое значение в синопсисе задачи равно default'у библиотеки, и AGENTS.md (решения задачи 3) советует default'ный `TimeLimit`. Лимит действует на итоговый поиск; фаза сбора ограничена `--overall-timeout` и `--max-states`.
3. **`resolve` принимает `--access-context` и `--availability-ttl` в обоих режимах.** Offline-читателю нужна политика `SnapshotPolicy(accessContext, ttl, now, ExplicitPriority)`, иначе кеш, собранный с credentials, читается как чужой контекст. TTL по умолчанию — как у Collector (24 h).
4. **Ошибки использования → код 5**: неизвестная команда или опция, нет файла, обе или ни одной из `--offline`/`--refresh`, полупара credentials, credentials без `--access-context`. `--help`/`help` → usage в stdout, код 0; без аргументов → usage в stderr, код 5.
5. **Парсер строгий**: формы `--opt value` и `--opt=value`; повтор одиночной опции — ошибка; опция не своего режима (`--source` в `--offline`, `--output` в `collect`) — ошибка 5, а не молчаливое игнорирование. CLI перекрывает переменные окружения по каждому значению. Идентификатор контекста доступа, содержащий username или пароль, отвергается: иначе секрет попадает в путь кеша.
6. **`collect` возвращает 6 и при остановке по пределу** (`TimedOut`, `RoundLimit`). `resolve --refresh` возвращает код по статусу итогового поиска.
7. **Сообщения по-русски** (как диагностики Solver'а и ТЗ), имена статусов и опций — английские. Итог (статус, каталог, пути) — в stdout; диагностика, журнал попыток и прогресс — в stderr.
8. **`InternalsVisibleTo` не добавляется**: тесты и сейчас работают только через публичный API. Публичная поверхность CLI минимальна: `Runner`, `RunnerEnvironment`, `CommandLineParser` с его record'ами, `ExitCodes`.
9. **В конце — коммит в `main`** (стоящее решение AGENTS.md «Git» и шаг файла задачи), тема в стиле прежних: «Реализовать задачу 7: CLI — collect и resolve».

## Продакшен-код

`src/NuGetResolver/Commands/`, namespace `NuGetResolver.Commands`; `Commands/.gitkeep` удаляется.

- **`ExitCodes.cs`** — константы 0–8 и 130, `Of(SearchStatus)` (полное отображение всех восьми статусов).
- **`CommandLineParser.cs`** — `Parse(string[] args, Func<string, string?> environmentVariables)` → `CommandLine`: `CommandLineHelp`, `CommandLineError(Errors)` или `CommandLineInvocation(Command, RequirementsPath, Mode, Options)`. `CliOptions` берёт default'ы из публичных констант библиотеки (`CollectorOptions.DefaultAvailabilityTtl` / `DefaultMaxParallelism` / `DefaultOverallTimeout`, `RetryPolicy.DefaultMaxAttempts`, `HttpClientTransport.DefaultRequestTimeout`, `SearchOptions.DefaultMaxStates`), чтобы значения не разошлись. Один парсер длительностей `30s`/`10m`/`24h` (положительные, инвариантная культура) и его форматтер для `settings`. Проверки источника повторяют правила `CollectorOptions.ValidateUrl`, сообщения никогда не echoing URL. Текст usage — здесь же.
- **`RunnerEnvironment.cs`** — точка подключения подставок: `CreateTransport(TimeSpan)`, `Now`, `Delay`, `CreateElapsedClock`, `GetEnvironmentVariable`. `RunnerEnvironment.Default` — единственное место, где создаётся `HttpClientTransport` и настоящие часы.
- **`CollectCommand.cs`** — создаёт транспорт (только здесь, поэтому путь `--offline` его не создаёт вообще), `RetryPolicy`, `CollectorOptions` с `LogSink` → stderr, декоратор прогресса (строка каждые 25 запросов), вызывает `Collector.Collect`, печатает отчёт и возвращает код. Этот же путь использует `resolve --refresh`.
- **`ResolveCommand.cs`** — `RequirementsFile.Load`; переопределение стратегии через `new Requirements(r.TargetFramework, r.Roots, r.Constraints, strategy, r.Prerelease)`; `CacheStore.OpenSnapshot(cache, policy)`; `SearchOptions(maxStates, timeLimit, elapsed)`; `SearchResolver.Search`. Props пишется через `PropsWriter.WriteAtomically` только при `HasSolution()`, отчёт — через `ReportWriter.Render` и `WriteAtomically`. Вывод по статусу: для `Feasible` — причина, по которой оптимальность не доказана; всегда «не проверен стандартным NuGet». Внутреннее ядро offline-разрешения остаётся переиспользуемым для задач 8–9.
- **`Runner.cs`** — `Task<int> Run(string[] args, CancellationToken, TextWriter output, TextWriter error)` и перегрузка с `RunnerEnvironment`. Карта исключений: `OperationCanceledException` по токену → 130, `CacheException` → 6 с путём, остальное → 8 с типом и очищенным сообщением, без трассировки. Внутренний `CliOutput` пишет под блокировкой (журнал идёт из параллельных задач) и маскирует known secrets во всём, что выводит.
- **`Program.cs`** — `async Task<int> Main(string[] args)`; `Console.CancelKeyPress`: первое нажатие отменяет токен (`Cancel = true`), второе оставляет среде принудительное завершение.

Прочее: `examples/requirements.smoke.json`; в `.gitignore` — `.nuget-resolver/` (default'ный кеш в текущем каталоге).

## Тесты

`tests/NuGetResolver.Tests/Commands/`, namespace `NuGetResolver.Tests.Commands`, на `FakeV3Feed`, `FakeTransport`, `FakeClock`, `FakeDelay`, `CacheTestDirectory` и canary-механизме задачи 4.

- **`CommandsTestSupport.cs`** — прогон `Runner.Run` с `StringWriter` для stdout и stderr и `RunnerEnvironment` над подставками; фабрика транспорта, которая бросает и считает вызовы; файл требований во временном каталоге; репозиторий «два закрытых feeds и публичный».
- **`CommandLineParserTests.cs`** — обе формы опции, повтор, неизвестная опция и команда, взаимоисключение режимов, опции не своего режима, правила `--source`/`--auth`, Theory по длительностям (валидные, невалидные, переполнение), границы целых, default'ы равны константам библиотеки, приоритет CLI над окружением, полупара credentials, credentials без `--access-context`, идентификатор с паролем, `--help`.
- **`CollectCommandTests.cs`** — 0 при доступных источниках; 6 при недоступном service index (503×3), источник назван в stderr; 5 при невалидном JSON и отсутствующем файле; 6 на `CacheException`; 130 при заранее отменённом токене; 8 при исключении из фабрики (без секрета и без трассировки).
- **`ResolveCommandTests.cs`** — таблица exit codes: Theory по всем восьми статусам через `ExitCodes.Of`, плюс пять статусов через фикстуры (`t01` → Optimal, `t01 --max-states 1` → Feasible, `t06` с `C=[3.0.0,)` → Unsatisfiable, `t19-unknown-availability` → IncompleteMetadata, `t06 --max-states 1` → SearchLimitReached; если фикстура даст другой статус — подберу соседнюю). Также: режим не указан → offline с подсказкой; `--strategy latest` на `t17` даёт каталог `latest`; `--report` с решением и без, каталог создаётся, в `settings` нет идентификатора контекста и URL; повреждённый кеш → 6 с путём; без решения props не тронут; неудачная запись → 8, существующий файл цел.
- **`CliScenarioTests.cs`** — T18 (сквозной JSON → `collect` → `resolve --offline` → props; второй прогон побайтово тот же файл, отчёт — на фиксированных часах), T20 (бросающая фабрика не вызвана даже при неполном кеше, дерево кеша не изменилось, недостающее названо), T23 (сетевая ошибка → 6, невалидный JSON → 5, повреждённый кеш → 6; props цел во всех трёх), T35 (credentials флагами и через окружение; предупреждение о `--password`; canary-значения и их Base64-форма не встречаются в stdout, stderr, props, отчёте и кеше), T39 (отмена во время блокирующей задержки retry → 130, исключения наружу нет, кеш затем читается).
- **`CommandsBoundaryTests.cs`** — по IL: в `NuGetResolver.Commands` нет `HttpClient`, `WebRequest`, `WebClient`; конструктор `HttpClientTransport` ссылается только из `RunnerEnvironment`; фабрику транспорта читает только `CollectCommand`.

## Документация

- **`AGENTS.md`** по образцу задач 5–6: абзац «What this workspace is» (задачи 1–7, `Program.cs` и `Commands/` реализованы), список namespace, дерево каталогов, абзац про `.gitkeep`, блок команд (фильтр `NuGetResolver.Tests.Commands`, примеры `dotnet run`), число тестов, новый раздел «Decisions fixed in task 7» с «What later tasks must know» для задач 8–9, раздел «CLI surface» с реальным синтаксисом обеих команд и таблицей exit codes.
- **`tasks/07-cli-collect-resolve.md`** — записать решения 1–6 в виде «(решение, 23.12.2026)», как это сделано в файлах задач 5–6.

## Проверка

1. `dotnet build NuGetResolver.sln -p:TreatWarningsAsErrors=true` — 0 предупреждений.
2. `dotnet test NuGetResolver.sln --filter "FullyQualifiedName~NuGetResolver.Tests.Commands"`, затем весь набор без сети (сейчас 4,624 теста; ожидается столько же плюс новые, `LiveFeedSmokeTests` пропущен).
3. Ручной прогон на nuget.org по файлу задачи: `dotnet run --project src/NuGetResolver -- collect examples/requirements.smoke.json --cache /tmp/nr/cache`, затем `resolve … --offline --output /tmp/nr/Directory.Packages.props`, ещё раз `--offline` с `--report`; файл на месте.
4. Отключённая сеть: попробую запустить offline-`resolve` под `sandbox-exec` с запретом сети; если он недоступен, честно сообщу, что гарантия нулевых запросов проверена тестом T20 и IL-тестом, а не отключением сети.
5. Ctrl-C: запустить собранный бинарник `collect`, послать SIGINT, проверить код 130 и что `resolve --offline` затем открывает кеш (ожидаю код 3 — данные неполны, но не 6).
6. `git status`, `git diff --stat`, коммит в `main`.

Чего в задаче нет и что я не делаю: `validate` (задача 8), `cache verify` (задача 9), README (задача 10).