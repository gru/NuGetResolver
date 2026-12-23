# Задача 7. CLI: команды collect и resolve

Малая задача для самостоятельной работы, сокращённым циклом: около двух часов. После — коммит. Самая нужная из малых: без неё нет приложения. Зависит от задач 4 и 5 (отчёт — задача 6; решение, 23.12.2026: к моменту реализации задача 6 уже закоммичена, поэтому `--report` подключён по-настоящему — отчёт пишется и при отсутствии решения, а в `settings` попадают только эффективные значения без credentials, идентификатора контекста доступа и адресов).

## Цель

Довести инструмент до пользователя: две команды, понятные exit codes, отмена по Ctrl-C, и всё, что ТЗ §12 требует от них: `resolve` без `--refresh` никогда не обращается к feeds, при ошибке существующий файл результата не тронут, секреты не попадают никуда.

## Что прочитать

ТЗ §12, §4.4, §9.3–9.4 (offline и refresh); `AGENTS.md` («CLI surface», «Secrets», «Status honesty», «What later tasks must know»); `tasks/04-cache-http-collector.md` — контракты `Collector`, `CollectorOptions`, `SourceConfig`, `CacheStore.OpenSnapshot`, `SnapshotPolicy`; фактические сигнатуры в `src/NuGetResolver/Collector/` и `src/NuGetResolver/Storage/` (если ночь переименовала что-то из контракта — верь коду); `src/NuGetResolver/Configuration/RequirementsFile.cs`.

## Состав работы

`src/NuGetResolver/Commands/`: `CommandLineParser.cs`, `ExitCodes.cs`, `CollectCommand.cs`, `ResolveCommand.cs`, `Runner.cs`; `Program.Main(string[] args)` возвращает код выхода. Namespaces: `NuGetResolver.Commands` и `NuGetResolver`.

```text
nuget-resolver collect  <requirements.json> [--cache <dir>] [--source Name=Url]... [--auth Name]...
                                   [--username <u>] [--password <p>] [--access-context <id>]
                                   [--availability-ttl 24h] [--max-attempts 3] [--request-timeout 30s]
                                   [--parallelism 4] [--overall-timeout 10m]
nuget-resolver resolve  <requirements.json> --offline [--cache <dir>] [--output <props>] [--report <json>]
                                   [--strategy minimal|latest] [--max-states 20000] [--time-limit 60s]
nuget-resolver resolve  <requirements.json> --refresh   — collect, затем offline-часть с теми же опциями
```

- Время в опциях — `30s`, `10m`, `24h`: один маленький парсер в `CommandLineParser`.
- В репозитории появляется `examples/requirements.smoke.json` (net8.0, roots `Serilog` `[4.0.0,)` и `Serilog.Sinks.Console` `[6.0.0,)`, constraint `Serilog` `[4.0.0,)`) — им пользуются ручные прогоны задач 7–9 и README.
- Без `--offline` и без `--refresh` — offline с подсказкой в stderr. Кеш по умолчанию `./.nuget-resolver/cache`, `--output` по умолчанию `Directory.Packages.props` в текущем каталоге.
- Парсер строгий (решение, 23.12.2026): `--opt value` и `--opt=value`; повтор одиночной опции, опция не своего режима (`--source` в `--offline`, `--output` в `collect`), неизвестная команда или опция, отсутствующий или повторный файл требований — ошибка использования с кодом 5, а не молчально проигнорированное значение. `--help` — справка в stdout, код 0; без аргументов — справка-подсказка в stderr, код 5. `validate` и `cache verify` до задач 8–9 отвечают кодом 5 с названием задачи.
- `resolve` в обоих режимах принимает `--access-context` и `--availability-ttl` (решение, 23.12.2026): offline-читателю нужна политика `SnapshotPolicy(accessContext, availabilityTtl, now, ExplicitPriority)`, иначе кеш, собранный с credentials, читается как чужой контекст доступа; TTL по умолчанию — как у Collector (24 h), так что просроченная запись и offline читается как `Unknown(Expired)`. Credentials в offline-режиме игнорируются, читается только идентификатор контекста.
- `--source` задаёт источники в порядке приоритета; без них — nuget.org. `--auth Name` помечает источник аутентифицированным.
- Credentials: `--username`/`--password` или `NUGET_RESOLVER_USERNAME`/`NUGET_RESOLVER_PASSWORD`; вместе с ними обязателен `--access-context <id>` (или `NUGET_RESOLVER_ACCESS_CONTEXT`), иначе код 5. Пароль в командной строке принимается, но в подсказке говорится, что лучше переменная окружения. Опция перекрывает переменную окружения по каждому значению отдельно; нужны оба значения пары; идентификатор контекста, содержащий пароль, отвергается (он стал бы частью путей кеша; имя пользователя допустимо — `user:alice` для пользователя `alice` естественно); со значениями, совпадающими с учётными данными, ни одно сообщение об ошибке их не цитирует (решение, 23.12.2026).
- На пути `--offline` транспорт не создаётся вообще. На пути `collect`/`--refresh` создаётся `HttpClientTransport` с настоящими часами и `RetryPolicy` по умолчанию.
- `--strategy` переопределяет стратегию построением нового `Requirements`. `--time-limit` и `--max-states` уходят в `SearchOptions`; часы — настоящие, вне Solver. `--time-limit` по умолчанию 60 s — каждое значение в синопсисе задачи равно default'у библиотеки, и решения задачи 3 в `AGENTS.md` просят default'ный `TimeLimit`; лимит времени относится к итоговому поиску, фаза сбора ограничена `--overall-timeout` и `--max-states` (решение, 23.12.2026).
- Exit codes: 0 Optimal; 1 Feasible; 2 Unsatisfiable; 3 IncompleteMetadata; 4 SearchLimitReached; 5 InvalidInput; 6 CollectionFailed; 7 ValidationFailed; 8 непредвиденная ошибка; 130 отмена. Для `collect`: 0, когда все источники доступны (недоступность отдельных версий не считается), 6, если источник не удалось опросить, 5, 130. Дополнительно (решение, 23.12.2026): сбор, остановленный по `--overall-timeout` или по пределу раундов, даёт 6 — код 0 заявлял бы успех, которого не было; `resolve --refresh` возвращает код итогового поиска; путь файла результата без имени файла — 5, неудачная запись props или отчёта — 8 (существующий файл остаётся прежним, запись атомарна).
- Решение есть (`Status.HasSolution()`) — props пишется через `PropsWriter.WriteAtomically`; решения нет — файл результата не тронут. Для `Feasible` файл пишется, а в stderr и в логе — причина, по которой оптимальность не доказана. Всегда печатается: «не проверен стандартным NuGet».
- Логи — в stderr, без секретов; URL источников печатаются без userinfo. Непредвиданное исключение — код 8 и безопасный текст, без трассировки с секретами.
- `Runner.Run(string[] args, CancellationToken cancellationToken, TextWriter output, TextWriter error)` возвращает код выхода — так команды тестируются в процессе. Ctrl-C обрабатывается только в `Program.Main`: `Console.CancelKeyPress` отменяет токен, ожидания retry прерываются, код 130. Второе нажатие остаётся среде — принудительное завершение. То, что команда берёт из внешнего мира — транспорт, часы, ожидание, часы предела времени, переменные окружения, — вынесено в `RunnerEnvironment`: через него тесты подставляют `FakeV3Feed`, `FakeClock` и `FakeDelay`, а `RunnerEnvironment.Default` — единственное место, где создаётся `HttpClientTransport` (решение, 23.12.2026). `Runner.Run` возвращает `Task<int>` и не выпускает наружу ни одного исключения: отмена по токену — 130, непригодный кеш — 6, непредвиденная ошибка — 8 с типом и маскированным сообщением, без трассировки.

## Тесты

`tests/NuGetResolver.Tests/Commands/`, на `FakeTransport` и `FakeV3Feed` из задачи 4 и временном каталоге — 209 тестов, все через `Runner.Run`.

- Сквозной: JSON → `collect` → кеш → `resolve --offline` → props; второй `resolve` даёт побайтово тот же файл (T18).
- T20: на пути `resolve --offline` транспорт не создавался (фабрика транспорта, которая бросает исключение, не вызвана), даже при неполном кеше.
- T23: сетевая ошибка в `collect` → код 6, понятная диагностика, существующий props цел; невалидный JSON → код 5, файл цел.
- T35: значения-маячки не встречаются в stdout, stderr, props и кеше.
- T39: отмена токена во время задержки retry завершает команду чисто, без исключения наружу.
- Таблица exit codes: каждый статус поиска даёт свой код (статусы получают на фикстурах `FakeV3Feed`): t01 → Optimal, t17 с `--max-states 2` → Feasible, t06 с `C=[3.0.0,)` → Unsatisfiable, t19 → IncompleteMetadata, t06 с `--max-states 1` → SearchLimitReached. На t01 лимит в одно состояние даёт `Optimal`, а не `Feasible`: поиск доказывает оптимальность за одно состояние, отсекая более старые версии root по оценке.
- Границы по IL (решение, 23.12.2026): в `Commands` нет `HttpClient` и сертификатных callback'ов; `HttpClientTransport` создаёт только `RunnerEnvironment`; фабрику транспорта читает только `CollectCommand`; `Runner` и `ResolveCommand` не ссылаются ни на фабрику, ни на `ITransport`; `Program` только подключает отмену и вызывает `Runner.Run`.

## Критерии готовности

- Сборка с warnings-as-errors и все тесты зелёные.
- Ручной прогон на nuget.org: `dotnet run --project src/NuGetResolver -- collect examples/requirements.smoke.json --cache /tmp/nr/cache`, затем `… resolve examples/requirements.smoke.json --offline --cache /tmp/nr/cache --output /tmp/nr/Directory.Packages.props` — файл на месте; повторный `resolve` с `--offline` при отключённой сети проходит.
- Ctrl-C во время `collect` завершает процесс за секунды с кодом 130, кеш остаётся читаемым (`cache verify` появится в задаче 9; пока — повторный `resolve --offline`).
- В `AGENTS.md`: `Program.cs` и `Commands/` описаны как реализованные, команды и exit codes — в разделе «CLI surface».
