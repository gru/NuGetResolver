# NuGet Central Package Resolver

Консольный инструмент на .NET 8: по декларативному списку NuGet-пакетов с ограничениями версий и целевому TFM подбирает согласованный набор центральных версий и записывает `Directory.Packages.props` для Central Package Management (CPM) с Central Package Transitive Pinning.

- **`packages` — обязательные пакеты (roots).** Прямые пакеты solution; значение — не версия, а диапазон, внутри которого инструмент выбирает версию. Каждый попадает в результат, даже если он же оказывается транзитивной зависимостью другого root.
- **`constraints` — условные ограничения.** Действуют, только если пакет попал в граф. Pin добавляется, лишь когда естественная версия его нарушает, и только тот, без которого граф недопустим.
- **Сеть нужна только для сбора данных.** Метаданные feeds и проверки скачиваемости складываются в локальный кеш (`collect`); решение считается по кешу без сети (`resolve --offline`) и на том же кеше даёт тот же `Directory.Packages.props` байт в байт.

Это не `dotnet restore` и не оптимизатор solution: проекты, `.csproj` и `PackageReference` не анализируются — строится один общий граф зависимостей для одного TFM. Модель описана в [ТЗ](nuget-resolver-spec.md), устройство кода — в [AGENTS.md](AGENTS.md).

## Быстрый старт

```sh
# Нужен .NET SDK 8.0.x (ветку закрепляет global.json).
dotnet run --project src/NuGetResolver -- --help

# 1. Собрать метаданные и проверки скачиваемости в кеш — нужна сеть (nuget.org).
dotnet run --project src/NuGetResolver -- collect examples/requirements.smoke.json --cache /tmp/nr/cache

# 2. Найти центральные версии и записать Directory.Packages.props — без сети.
dotnet run --project src/NuGetResolver -- resolve examples/requirements.smoke.json --offline --cache /tmp/nr/cache --output /tmp/nr/Directory.Packages.props --report /tmp/nr/report.json

# 3. Осмотреть кеш: что собрано и чего не хватает для требований — без сети.
dotnet run --project src/NuGetResolver -- cache verify examples/requirements.smoke.json --cache /tmp/nr/cache
```

Шаг 2 печатает результат в stdout:

```text
Статус: Optimal; стратегия minimal; состояний оценено 1.
  Serilog 4.0.2
  Serilog.Sinks.Console 6.1.1
Directory.Packages.props: /tmp/nr/Directory.Packages.props
Результат не проверен стандартным NuGet.
Отчёт: /tmp/nr/report.json
```

и записывает `/tmp/nr/Directory.Packages.props`:

```xml
<Project>
  <ItemGroup>
    <PackageVersion Include="Serilog" Version="4.0.2" />
    <PackageVersion Include="Serilog.Sinks.Console" Version="6.1.1" />
  </ItemGroup>
</Project>
```

Файл — только каталог версий. Центральное управление версиями и transitive pinning он сам не включает: оба свойства задаёт другой файл solution, обычно `Directory.Build.props`.

```xml
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>
</Project>
```

Без этих свойств NuGet игнорирует `Directory.Packages.props`.

Диапазон `Serilog` в примере ограничен сверху 4.1.0. `Serilog.Sinks.Console` 6.1.2 требует `Serilog [4.4.2,)`, что вне диапазона, поэтому выбрана 6.1.1 — новейшая из версий, работающих с `Serilog` 4.0.x. С диапазоном `[4.0.0,)` инструмент выбрал бы 4.4.2 и 6.1.2.

Шаг 3 отвечает, что кеш цел и для требований в нём есть всё (числа — по состоянию nuget.org на момент написания):

```text
Кеш: /tmp/nr/cache
Схема: 1; источников: 1; пакетов: 2; версий: 711.
Источник nuget.org: доступен.
Доступность версий: Available 7, Unavailable 0, Unknown 704 — из них истёкших 0, другого контекста доступа 0, не проверялась 704.
Повреждённых файлов: 0.
SnapshotId: 6a83ddeb9b59…
Статус: Optimal; стратегия minimal; состояний оценено 1.
Недостающее: 0.
Кеш цел: схема и записи в порядке.
```

«Не проверялась» — это перечисленные в индексах версии вне диапазонов требований: требования не могут их выбрать, поэтому их скачиваемость не проверяют.

- В stderr шаги 1–2 печатают диагностику: ход сбора и предупреждение `CompatibilityUnverified` на каждую выбранную версию. Это ожидаемо: совместимость с TFM остаётся непроверенной до restore (см. [Ограничения модели](#ограничения-модели)).
- Пути в примерах условные. Без `--cache`, `--output` и `--report` кеш лежит в `./.nuget-resolver/cache`, а `Directory.Packages.props` пишется в текущий каталог — то, что нужно в корне вашего solution, но не в корне этого репозитория: инструменту такой файл не нужен.
- Результат печатается в stdout, диагностика — в stderr.

Инструмент можно опубликовать один раз и запускать без `dotnet run`:

```sh
dotnet publish src/NuGetResolver -c Release -o publish
./publish/NuGetResolver --help
```

Далее `nuget-resolver` в командах — запущенный инструмент: `dotnet run --project src/NuGetResolver --` либо бинарник из каталога `publish` (на Windows — `NuGetResolver.exe`).

## Входной файл `requirements.json`

Один файл на запуск. В нём два словаря «ID → диапазон версии» — `packages` и `constraints` — с разными ролями. Пример из быстрого старта — `examples/requirements.smoke.json`:

```json
{
  "targetFramework": "net8.0",
  "optimization": "minimal",
  "allowPrerelease": false,
  "packages": {
    "Serilog": "[4.0.0,4.1.0)",
    "Serilog.Sinks.Console": "[6.0.0,)"
  }
}
```

**`packages` — прямые пакеты solution.** То, что проекты подключают через `<PackageReference>`, одной записью на ID: проекты инструмент не читает, поэтому список составляется вручную. Каждый пакет отсюда попадает в результат, даже если он же оказывается транзитивной зависимостью другого root.

**Значение — не версия, а разрешённый диапазон.** Конкретную версию внутри диапазона выбирает инструмент: такую, при которой выполняются диапазоны всех пакетов и зависимости выбранных версий для `targetFramework`. Какая из допустимых комбинаций считается лучшей, определяет `optimization`. Не ограничивать выбор — `"*"`; зафиксировать одну версию — `"[4.0.2]"`.

**`constraints` — условные ограничения.** Диапазон для пакета, который может прийти транзитивной зависимостью: «если пакет попал в граф, его версия должна быть в диапазоне». Само ограничение пакет в граф не добавляет: нет пакета в графе — нет и записи в результате. Если версия, выбранная по зависимостям, укладывается в диапазон, ничего не меняется; если нет — добавляется pin. Пример — в разделе [Pin транзитивной зависимости](#pin-транзитивной-зависимости).

| Поле | По умолчанию | Смысл |
|---|---|---|
| `targetFramework` | обязателен | TFM, для которого разрешается граф, — один на запуск: .NET (`net8.0`, `net6.0`, `net10.0`), .NET Standard (`netstandard2.0`) или .NET Framework 2.0–4.8.1 (`net48`). |
| `packages` | обязателен, непустой | ID → диапазон версии. Обязательные пакеты (roots). |
| `constraints` | пусто | ID → диапазон версии. Условные ограничения. |
| `optimization` | `minimal` | `minimal` — минимум дополнительных pins, затем самые свежие roots; `latest` — самые свежие roots, затем минимум pins. |
| `allowPrerelease` | `false` | Допускать ли prerelease-версии. |

Диапазоны — по правилам NuGet `VersionRange`:

| Выражение | Значение |
|---|---|
| `*` | любая версия |
| `[2.10.0]` | ровно 2.10.0 |
| `[2.10.0,)` | не ниже 2.10.0 |
| `(2.0.0,)` | строго выше 2.0.0 |
| `(,3.0.0)` | строго ниже 3.0.0 |
| `[2.0.0,3.0.0)` | от 2.0.0 включительно до 3.0.0 не включительно |
| `1.0.0` | без скобок — минимум включительно, то есть `[1.0.0,)`; для точной версии пишите `[1.0.0]` |

Правила формата:

- Формат строгий: неизвестное поле, неверный JSON, дубль ключа, неверный TFM, ID или диапазон — ошибка с указанием места в файле (код выхода 5). Floating ranges, кроме `*`, отклоняются (`1.0.0-*`).
- Версии сравниваются по правилам NuGet, а не как строки: `2.10.0 > 2.9.0`.
- ID пакетов нечувствительны к регистру: `serilog` и `Serilog` — один пакет, два написания в одной секции — ошибка.
- ID, встретившийся в обеих секциях, получает пересечение диапазонов. Пустое пересечение для root — ошибка разрешения (`Unsatisfiable`), а не ошибка формата. Одинаковая запись в обеих секциях ничего не меняет: для прямого пакета ограничение что-то меняет, только если срезает часть его диапазона в `packages`.
- При `allowPrerelease: false` явно запрошенная prerelease-версия (`[5.0.0-beta]`) — ошибка ввода, а не молчаливый пропуск.

## Команды

| Команда | Что делает | Сеть |
|---|---|---|
| `collect <requirements.json>` | Складывает в кеш списки версий, метаданные и результаты пробного GET `.nupkg` — для версий, которые требования могут выбрать. Повторный запуск переиспользует уже собранное. | да |
| `resolve <requirements.json>` | Ищет центральные версии по кешу, пишет `Directory.Packages.props` (только когда решение найдено) и отчёт `--report` (всегда). Режим по умолчанию — `--offline`, только локальный кеш; `--refresh` — сначала сбор, как в `collect`, затем то же самое. | только `--refresh` |
| `cache verify [<requirements.json>]` | Осматривает кеш: схему, источники, пакеты и версии, доступность, повреждённые файлы; с файлом требований — ещё статус поиска и список недостающего. Ничего не пишет. | нет |
| `validate <requirements.json>` | Проверка результата стандартным `dotnet restore`. **Пока не реализована** (задача 8) и отвечает кодом 5. | — |

## Опции

| Опция | По умолчанию | Где действует | Смысл |
|---|---|---|---|
| `--cache <dir>` | `./.nuget-resolver/cache` | везде | Каталог кеша. |
| `--access-context <id>` | `anonymous` | везде | Идентификатор контекста доступа (см. [Закрытый feed](#закрытый-feed)). |
| `--availability-ttl <время>` | `24h` | везде | Срок актуальности проверки скачиваемости — в том числе при чтении кеша. |
| `--source Name=Url` | nuget.org | `collect`, `--refresh` | Источник пакетов; порядок задания — это приоритет. Можно повторять. |
| `--auth Name` | — | `collect`, `--refresh` | Источник закрытый: учётные данные уходят с первым же запросом. Можно повторять. |
| `--username <u>`, `--password <p>` | — | `collect`, `--refresh` | Общая пара учётных данных для всех закрытых feeds. |
| `--max-attempts <n>` | `3` | `collect`, `--refresh` | Попыток HTTP-запроса всего. |
| `--request-timeout <время>` | `30s` | `collect`, `--refresh` | Таймаут одного HTTP-запроса. |
| `--parallelism <n>` | `4` | `collect`, `--refresh` | Предел одновременных HTTP-запросов. |
| `--overall-timeout <время>` | `10m` | `collect`, `--refresh` | Предел времени всего сбора. |
| `--strategy minimal\|latest` | из файла | `resolve`, `cache verify` | Стратегия оптимизации; перекрывает `optimization` файла. |
| `--max-states <n>` | `20000` | `resolve`, `cache verify` | Предел числа состояний поиска. |
| `--time-limit <время>` | `60s` | `resolve`, `cache verify` | Предел времени итогового поиска. Сбор им не ограничен — только `--overall-timeout`. |
| `--output <props>` | `./Directory.Packages.props` | `resolve` | Файл результата. |
| `--report <json>` | — | `resolve` | Машиночитаемый отчёт; пишется и при отсутствии решения. |

Время задаётся числом с единицей: `30s`, `10m`, `24h`. Опция пишется как `--name value` или `--name=value`. Неизвестная опция, опция не своего режима и повтор одиночной опции — ошибка с кодом 5, а не молчаливо проигнорированное значение. Полная справка — `--help`.

## Примеры

### Pin транзитивной зависимости

`Serilog.Sinks.Console` 6.0.0 зависит от `Serilog [4.0.0,)`, поэтому без ограничений Serilog разрешился бы в 4.0.0. Ограничение требует не ниже 4.2.0 — добавляется pin на минимальную подходящую версию:

```json
{
  "targetFramework": "net8.0",
  "packages": {
    "Serilog.Sinks.Console": "[6.0.0]"
  },
  "constraints": {
    "Serilog": "[4.2.0,)"
  }
}
```

```sh
nuget-resolver collect requirements.json --cache /tmp/nr/pin
nuget-resolver resolve requirements.json --offline --cache /tmp/nr/pin --output /tmp/nr/pin.props
```

```text
Статус: Optimal; стратегия minimal; состояний оценено 2.
  Serilog 4.2.0 — pin (естественная версия нарушает ограничение из requirements.json)
  Serilog.Sinks.Console 6.0.0
Directory.Packages.props: /tmp/nr/pin.props
Результат не проверен стандартным NuGet.
```

Pins в файле вынесены в отдельную группу:

```xml
  <ItemGroup Label="Pins">
    <PackageVersion Include="Serilog" Version="4.2.0" />
  </ItemGroup>
  <ItemGroup>
    <PackageVersion Include="Serilog.Sinks.Console" Version="6.0.0" />
  </ItemGroup>
```

Pin появляется только когда он действительно нужен. Расширьте root до `[6.0.0,)` — будет выбрана версия 6.1.2, которая сама требует `Serilog [4.4.2,)`, и pin исчезнет. Отчёт `--report` для каждого pin приводит причину и нарушения, которые без него возникают (секция `pins`).

### Конфликт

Здесь каждая версия root требует Serilog не ниже 4.0.0, а ограничение запрещает версии выше 2.0.0:

```json
{
  "targetFramework": "net8.0",
  "packages": {
    "Serilog.Sinks.Console": "[6.0.0,)"
  },
  "constraints": {
    "Serilog": "(,2.0.0)"
  }
}
```

```sh
nuget-resolver collect requirements.json --cache /tmp/nr/conflict
nuget-resolver resolve requirements.json --offline --cache /tmp/nr/conflict
```

```text
Статус: Unsatisfiable; стратегия minimal; состояний оценено 4.
```

Диагностика в stderr называет участвующие диапазоны и источник каждого:

```text
Конфликты:
  Serilog (, 2.0.0) — requirements.json (constraints)
  Serilog [4.4.2, ) — зависимость Serilog.Sinks.Console 6.1.2 (nuget.org)
  Версия Serilog 4.4.2 не удовлетворяет: Serilog (, 2.0.0) — requirements.json (constraints); Serilog.Sinks.Console зафиксирован как root на версии 6.1.2.
  Затронутые roots: Serilog.Sinks.Console.
  Разрешение невозможно для net8.0.
  …
```

Код выхода — 2, файл результата не пишется.

### Стратегия из командной строки

```sh
nuget-resolver resolve requirements.json --offline --strategy latest --cache /tmp/nr/cache
```

`--strategy` перекрывает `optimization` файла; действующее значение попадает в отчёт (`settings.strategy`).

### Закрытый feed

Одна пара учётных данных для всех закрытых источников. Пароль задают переменной окружения, а не опцией:

```sh
export NUGET_RESOLVER_USERNAME="$FEED_USER"
export NUGET_RESOLVER_PASSWORD="$FEED_TOKEN"
export NUGET_RESOLVER_ACCESS_CONTEXT="ci"

nuget-resolver collect requirements.json \
  --source "Internal=https://feed.example.com/v3/index.json" \
  --source "nuget.org=https://api.nuget.org/v3/index.json" \
  --auth Internal

# Кеш, собранный с учётными данными, офлайн читают с тем же идентификатором:
nuget-resolver resolve requirements.json --offline --access-context ci
```

- `--source Name=Url` задаёт источники в порядке приоритета. Без них используется только nuget.org; если он нужен вместе с другими, его указывают явно.
- `--auth Name` помечает источник закрытым: учётные данные уходят с первым же запросом. Без `--auth` они передаются только после ответа 401. Закрытый источник должен быть на https.
- С учётными данными обязателен `--access-context`: им помечаются результаты проверки скачиваемости, потому что права доступа меняют ответ feeds. Идентификатор не выводится из секрета — при смене учётных данных задайте новый. С ним же `resolve --offline` читает собранный кеш; без него эти записи читаются как чужие (`AccessContextMismatch`).
- Учётные данные передаются только на https-origin настроенного источника. При redirect на чужой origin заголовок не уходит, переход с https на http не выполняется.
- Секретов нет в кеше, props, отчёте, сообщениях об ошибках и логах; значения логина и пароля маскируются во всём выводе.

## Статусы и коды выхода

| Код | Статус | Смысл |
|---|---|---|
| 0 | `Optimal` | Решение найдено, поиск исчерпан, данных достаточно — оптимальность доказана. |
| 1 | `Feasible` | Решение найдено, но оптимальность не доказана: поиск остановлен лимитом или данных не хватает. Записывается лучшее найденное, причина — в stderr и отчёте. |
| 2 | `Unsatisfiable` | Доказано, что допустимого решения нет. Конфликты перечислены с источниками диапазонов. |
| 3 | `IncompleteMetadata` | Решения нет, и данных не хватает, чтобы доказать, что его нет. Недостающее перечислено — выполните `collect`. |
| 4 | `SearchLimitReached` | Поиск остановлен по `--max-states` или `--time-limit`, решения не найдено. |
| 5 | `InvalidInput` | Неверная команда, опция или файл требований — с указанием места. |
| 6 | `CollectionFailed` | Источник недоступен, сбор остановлен по пределу, кеш не собран или повреждён. |
| 7 | `ValidationFailed` | Стандартный restore не подтвердил решение. Зарезервировано для `validate`. |
| 8 | — | Непредвиденная ошибка, в том числе неудачная запись файла результата. |
| 130 | — | Отмена по Ctrl-C. |

- `Optimal` и `Unsatisfiable` не выдаются на неполных данных. Если метаданных или подтверждённой скачиваемости не хватает, результат — `Feasible` (решение найдено) или `IncompleteMetadata` (не найдено) с перечнем недостающего.
- `Directory.Packages.props` пишется только при найденном решении (`Optimal`, `Feasible`); иначе существующий файл не трогается. Отчёт `--report` пишется всегда.
- Для `collect` код описывает сбор, а не решение: 0 — все источники доступны и сбор дошёл до конца. Статус итогового поиска — в выводе команды.
- Для `cache verify` код описывает кеш, а не решение: 0 — кеш цел и для требований ничего не недостаёт; 3 — данных не хватает; 5 — неверный файл требований или команда; 6 — кеш не собран, повреждён или другой схемы.
- Ctrl-C прерывает команду с кодом 130; уже записанный кеш остаётся целым.

## Кеш

```text
<кеш>/                                    по умолчанию ./.nuget-resolver/cache
  manifest.json                           схема и источники с их приоритетом
  sources/<источник>.json                 состояние источника
  packages/<источник>/<id>/index.json     список версий пакета
  packages/<источник>/<id>/<версия>.json  метаданные версии: dependency groups для всех TFM
  availability/<контекст>/<источник>/<id>/<версия>.json   результат пробного GET
```

- Один кеш служит всем запускам: данные переиспользуются и при изменении требований, и для другого TFM.
- `collect` обновляет списки версий, заново запрашивает метаданные версий старше 24 часов и повторяет проверки скачиваемости, которым исполнилось `--availability-ttl`.
- Срок `--availability-ttl` (по умолчанию 24 часа) действует и при чтении: спустя сутки `resolve --offline` отвечает `IncompleteMetadata`, пока данные не обновлены через `collect` или `--refresh`.
- `resolve --offline` не обращается к сети, даже когда данных не хватает, — вместо этого перечисляет недостающее.
- Повреждённые записи не мешают чтению: они попадают в список повреждённых файлов, а следующий `collect` перечитывает их. Кеш, который никогда не собирали, или кеш другой схемы — ошибка с кодом 6, а не пустой результат.
- Тот же кеш и те же требования дают тот же `Directory.Packages.props` байт в байт. В отчёте между запусками отличается только `snapshotId`: при заданном сроке актуальности он идентифицирует не только содержимое кеша и политику чтения, но и момент чтения.

## Ограничения модели

- **Это приближение NuGet, а не restore.** Собственная модель разрешения строже поведения NuGet, и результат помечается как не проверенный стандартным NuGet. Команда `validate` (один настоящий `dotnet restore` на синтетическом проекте) пока не реализована.
- **Совместимость по assets не проверяется.** Наличие подходящей dependency group не доказывает наличие совместимых сборок, а на настоящих feeds assets не собираются — поэтому каждая выбранная версия даёт предупреждение `CompatibilityUnverified`.
- **Источники только явные.** `NuGet.Config` и source mappings не читаются: источники задаются через `--source`, приоритет — порядок объявления.
- **Unlisted-версии не участвуют в разрешении.**
- **Один TFM на запуск и один общий граф для всех roots.** Проекты, `.sln`, `.csproj` и `PackageReference` не анализируются; props с условными версиями для нескольких TFM не генерируется.
- **Не входит:** полный pinning всех транзитивных зависимостей, поиск CVE, security advisories и breaking changes, анализ бинарной совместимости. Инструмент не утверждает, что пакеты без явных ограничений не имеют уязвимостей.

## Разработка

```sh
dotnet build NuGetResolver.sln -p:TreatWarningsAsErrors=true    # сборка: 0 предупреждений, 0 ошибок
dotnet test NuGetResolver.sln                                    # весь набор — без сети
dotnet test NuGetResolver.sln --filter "FullyQualifiedName~T14"  # один сценарий ТЗ §13 по его ID
```

Live-тест против nuget.org запускается только по явному включению:

```sh
NUGET_RESOLVER_LIVE=1 dotnet test NuGetResolver.sln --no-build --filter "FullyQualifiedName~LiveFeedSmoke" --logger "console;verbosity=detailed"
```

Код приложения — в `src/NuGetResolver/` по пространствам имён: `Configuration` (разбор `requirements.json`), `Domain`, `Solver`, `Storage` (кеш), `Collector` (HTTP и сбор), `Output` (props и отчёт), `Commands` (CLI). Тесты — в `tests/NuGetResolver.Tests/` зеркально; синтетические репозитории — в `tests/NuGetResolver.Tests/Fixtures/repositories/`. Сценарии T01–T39 и критерии приёмки — в [ТЗ](nuget-resolver-spec.md), разбор по задачам — в [tasks/README.md](tasks/README.md). Перед изменениями читайте [AGENTS.md](AGENTS.md).
