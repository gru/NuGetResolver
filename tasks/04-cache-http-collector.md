# Задача 4. Данные: кеш, HTTP и Collector (ночной запуск)

Ночной запуск 2026-12-22/23, без человека. Должна быть закоммичена не позже 08:00.

## Цель

Слой данных целиком, программно, без CLI: `requirements.json` → `Collector` → файловый кеш → `FileMetadataSnapshot` → `SearchResolver`. Настоящие NuGet V3 feeds, обязательная проверка скачиваемости, классификация HTTP, retry, общие credentials, offline-режим — по ТЗ в полном объёме. Вывод и CLI в эту задачу не входят: их делают задачи 5–10.

Разделы ТЗ: §4.3–4.4 (источники и credentials), §8, §9 целиком (особенно §9.2–9.6), §13 (строки T04, T15, T20–T23, T27–T39).

## Режим работы

Проектные решения зафиксированы в этом файле: сцен «архитектор» и «ревью плана» нет. Каждый этап делает отдельный инженер, читая этот файл, `AGENTS.md` и указанные разделы ТЗ; после этапа — гейт (сборка с warnings-as-errors, все тесты, структурные проверки). Затем финальное ревью двумя оптиками, исправления (не больше двух раундов), финальная проверка, живой прогон и коммит. Свобода исполнителя — во внутренней структуре классов и в тестах; имена и сигнатуры на стыках этапов (помечены «контракт») менять нельзя — на них опираются следующие этапы и задачи 7–9.

## Входное состояние

Задачи 1–3 реализованы и закоммичены (`b148ef4`): доменная модель, `IMetadataSnapshot`, `NaturalResolver`, `SearchResolver`, тестовая инфраструктура (`SnapshotBuilder`, `RepositoryModel`, `RepositoryFixtures`). Папки `Storage/` и `Collector/` пусты (в них лежат `.gitkeep` — удалить при появлении файлов). `Output/`, `Commands/` и `Program.cs` не трогать.

## Решения, обязательные для всех этапов

1. **Источники — только явные.** Список источников передаётся вызывающим кодом в порядке приоритета (`SourcePriorityPolicy.ExplicitPriority`); по умолчанию для вызывающего кода, которому нужен публичный feed, — один источник `nuget.org` = `https://api.nuget.org/v3/index.json`. Чтение `NuGet.Config` и source mappings не реализуются: `FileMetadataSnapshot.GetSources(id)` возвращает все источники. Это ограничение попадает в README (задача 10).
2. **Свой небольшой V3-клиент** (flat container и registration). `NuGet.Protocol` и любые новые пакеты не добавляются: зависимости приложения остаются `NuGet.Versioning` и `NuGet.Frameworks`.
3. **Assets на настоящих feeds неизвестны.** В метаданных версии всегда `PackageAssets.Unknown`; содержимое `.nupkg` не разбирается, кроме проверки сигнатуры при пробном GET. Solver уже считает это неблокирующей неполнотой.
4. **Unlisted-версии не участвуют в разрешении.** Метаданные каждой перечисленной версии запрашиваются; версия, у которой в registration `listed: false` (отсутствует поле = listed), сохраняет файл метаданных, но не попадает в `PackageVersionIndex.Versions`.
5. **JSON разрешён** в `Storage/` и `Collector/` (System.Text.Json). `Domain/` и `Solver/` остаются без JSON, без файлового и сетевого I/O. `Configuration/` по-прежнему единственное место, знающее формат `requirements.json`.
6. **Namespaces следуют папкам** и только они: `NuGetResolver.Storage` и `NuGetResolver.Collector`. Под-namespace'ы запрещены (`NamespaceLayoutTests`).
7. **Никаких секретов** в кеше, логах, сообщениях об ошибках и исключениях. В тестах — значения-маячки (`CANARY_USER` / `CANARY_PASSWORD`), которые ищут во всех выводах. Проверка сертификатов не отключается никогда.
8. **Snapshot никогда не ходит в сеть.** Всё, что читает Solver, берётся из `FileMetadataSnapshot`; запросы делает только `Collector`.

## Этап 1. Storage — `src/NuGetResolver/Storage/`

**Контракт.**
- `CachePath` (static): `SourceKey(string name)`, `PackageKey(PackageId id)`, `VersionKey(PackageVersion version)`, `AccessKey(AccessContext context)`.
- `CacheWriter` — `Open(string cacheRoot)`; `WriteManifest(CacheManifest)`, `WriteSourceState(PackageSource, SourceState, DateTimeOffset checkedAt)`, `WriteVersionIndex(PackageVersionIndex)`, `WriteVersionMetadata(PackageVersionMetadata)`, `WriteAvailability(SourcedPackageIdentity, DownloadAvailability)`.
- `FileMetadataSnapshot : IMetadataSnapshot` — `CacheStore.OpenSnapshot(string cacheRoot, SnapshotPolicy policy)`, где `SnapshotPolicy(AccessContext accessContext, TimeSpan? availabilityTtl, DateTimeOffset now, SourcePriorityPolicy sourcePriority)`. Дополнительно: `string SnapshotId`, `IReadOnlyList<string> CorruptedFiles`.

**Раскладка (версия схемы 1).** Имена файлов — только безопасные ключи, никогда имена источников или ID как есть.

```text
<cache>/
  manifest.json                          schemaVersion, createdAt, sourcePriority, sources[{name, url, priority, authenticated}]
  sources/<sourceKey>.json               name, url, state, reason, detail, checkedAt
  packages/<sourceKey>/<idKey>/index.json            id, source, versions[], completeness, reason, detail, updatedAt
  packages/<sourceKey>/<idKey>/<versionKey>.json     id, version, source, dependencyGroups[], assets, listed, contentHash, retrievedAt
  availability/<accessKey>/<sourceKey>/<idKey>/<versionKey>.json   status, reason, attempts, httpStatus, checkedAt, accessContext
```

**Правила.**
- Ключ: нижний регистр (invariant), каждый символ вне `[a-z0-9._-]` кодируется percent-encoding по UTF-8 (`%` → `%25`); итог обязан соответствовать `^[a-z0-9._-]+$` и не быть `.` или `..` (иначе добавляется `_`). Два разных имени, дающих один ключ (отличие только регистром), — ошибка `CacheException`, а не слияние. Ни один путь не выходит за пределы корня кеша.
- Атомарная запись: временный файл в том же каталоге + переименование с заменой. Оставшийся после сбоя временный файл игнорируется и удаляется при следующем открытии.
- Несовпадение версии схемы в `manifest.json` — `CacheException`, данные не портятся.
- Повреждённая запись (битый JSON, не та схема, невалидные значения) не роняет процесс: индекс считается отсутствующим (`null`), метаданные версии — `PackageVersionMetadataState.Missing(MetadataUnavailableReason.Corrupted)`, доступность — `Unknown(Corrupted)`, состояние источника — `SourceState.Unavailable(Corrupted)`. Соседние записи не затрагиваются; путь попадает в `CorruptedFiles`.
- Snapshot грузит весь кеш в память при открытии и отвечает только из памяти: повторные чтения одного адреса дают одинаковый ответ всё время жизни snapshot (так требует `GraphValidator`, см. `AGENTS.md`, «What later tasks must know»). TTL и контекст доступа вычисляются один раз при открытии: запись другого контекста доступа → `Unknown(AccessContextMismatch)`, истёкшая → `Unknown(Expired)`, отсутствующая → `NotChecked(контекст запуска)`.
- `SnapshotId` — SHA-256 по отсортированным парам (относительный путь, содержимое) всех файлов кеша и по политике. Одинаковое содержимое → одинаковый ID; любое изменение → другой ID.
- Четыре состояния dependency group (группа отсутствует / группа пустая / метаданные неизвестны / подтверждено отсутствие зависимостей) различимы после round-trip: `dependencyGroups` хранит строки TFM как их отдал feed.

**Тесты** (`tests/NuGetResolver.Tests/Storage/`): для каждой фикстуры репозитория — запись через `CacheWriter` во временный каталог, чтение через `OpenSnapshot`, поэлементное сравнение ответов с in-memory snapshot того же `RepositoryModel`; одинаковые деревья дают одинаковый `SnapshotId`; traversal и конфликты регистра; прерванная атомарная запись; несовпадение схемы; чужой контекст доступа и истёкший TTL; повреждённая запись распознана, соседи целы (T23 на уровне хранения); данные одного ID из двух feeds лежат раздельно (T22 на уровне хранения).

## Этап 2. HTTP — `src/NuGetResolver/Collector/` (файлы `ITransport.cs`, `HttpClientTransport.cs`, `HttpEndpointKind.cs`, `HttpClassifier.cs`, `RetryPolicy.cs`, `Credentials.cs`, `RequestAuthenticator.cs`, `NuGetV3Client.cs`, `ContentProber.cs`)

**Контракт.**
- `ITransport.SendAsync(HttpRequest request, CancellationToken)` → `HttpResponse`. `HttpRequest(Uri, HttpMethod, IReadOnlyList<KeyValuePair<string,string>> headers)`; `HttpResponse(int StatusCode, IReadOnlyDictionary<string,string> headers, Stream content)` — имена заголовков в нижнем регистре, поток принадлежит вызывающему. Redirect не выполняется транспортом: 3xx возвращается как есть.
- `HttpClassifier.Classify(HttpEndpointKind endpoint, int statusCode)` → `HttpVerdict` — чистая функция. `HttpEndpointKind`: `ServiceIndex`, `PackageMetadata` (flat container, registration index/page/leaf), `PackageContent` (`.nupkg`). Вердикты: `Ok`, `Retry` (временная ошибка), `RetryPlainGet` (416/405 на содержимом), `Unavailable(AvailabilityReason)` (Forbidden, NotFound, Gone), `AuthenticationFailed`, `SourceUnavailable(MetadataUnavailableReason)` (SourceAccessDenied, SourceError, AuthenticationFailed), `ProtocolError`.
- `RetryPolicy(int maxAttempts = 3, TimeSpan initialDelay = 1s, TimeSpan maxDelay = 30s, TimeSpan maxRetryAfter = 30s)` + введённые `Func<double> random` и `Func<TimeSpan, CancellationToken, Task> delay`.
- `Credentials(string username, string password)`; `RequestAuthenticator` решает для каждого запроса, добавлять ли `Authorization: Basic`.
- `NuGetV3Client`: `GetServiceIndexAsync(PackageSource)`, `GetVersionIndexAsync(PackageSource, PackageId)`, `GetVersionMetadataAsync(PackageSource, SourcedPackageIdentity)`, `CreatePackageContentUri(PackageSource, SourcedPackageIdentity)`; все принимают `CancellationToken`, все ходят только через `ITransport`.
- `ContentProber.ProbeAsync(Uri packageUri, AccessContext, CancellationToken)` → `DownloadAvailability`.

**Классификация (§9.5), по типу endpoint.**

| Ответ | ServiceIndex | PackageMetadata | PackageContent |
|---|---|---|---|
| 200 / 206 | Ok | Ok | Ok, если получены байты пакета (ниже) |
| 401 | AuthenticationFailed → одна попытка с credentials | то же | то же |
| 403 | SourceUnavailable(SourceAccessDenied) | Unavailable(Forbidden) | Unavailable(Forbidden) |
| 404 / 410 | SourceUnavailable(SourceError) | Unavailable(NotFound / Gone) | Unavailable(NotFound / Gone) |
| 416, 405 | ProtocolError | ProtocolError | RetryPlainGet — один раз обычным GET |
| 408, 429, 500, 502, 503, 504, таймаут, обрыв до данных | Retry; исчерпаны попытки → SourceUnavailable(TemporaryFailure) | Retry → MetadataUnavailableReason.TemporaryFailure | Retry → Unknown(TemporaryFailure) |
| прочие 4xx/5xx, некорректный ответ | ProtocolError | ProtocolError | Unknown(ProtocolError) |
| ошибка TLS | ProtocolError с безопасным текстом | то же | Unknown(ProtocolError) |

Ошибки одного пакета или источника никогда не прерывают обработку остальных.

**Credentials (§4.4).** Заголовок уходит только если URI — https и его origin (схема, хост, порт) доверенный. Origin становится доверенным явно (источник помечен аутентифицированным) либо после ответа 401: ровно одна попытка с credentials; повторный 401 — `AuthenticationFailed`, без новых попыток. Каждый redirect (301, 302, 303, 307, 308; не больше 5 переходов) обрабатывается вручную: тот же origin — заголовок сохраняется, другой origin — только если он доверенный; переход https → http с credentials не выполняется. Источник по http с credentials — ошибка, а не передача секрета.

**Retry (§9.6).** Задержка попытки n: `min(maxDelay, initialDelay·2^(n−1))` с jitter в [0.5, 1) от введённого генератора; `Retry-After` (секунды или HTTP-дата) даёт `max(задержка, Retry-After)`; `Retry-After` больше `maxRetryAfter` — остановка со статусом временной ошибки. Package-level 403/404/410 не повторяются. Все задержки и ожидания отзываются токеном. В тестах — управляемые часы и задержка без реального ожидания.

**V3-клиент.** Ресурсы из service index: `PackageBaseAddress/Versioned`, иначе `PackageBaseAddress/3.0.0`; `RegistrationsBaseUrl/Versioned`, иначе старшая из `/3.6.0`, `/3.4.0`, `/3.0.0-beta`. Адреса: flat container — `{base}/{id}/{id}/index.json` и `{base}/{id}/{version}/{id}.{version}.nupkg` (всё в нижнем регистре, версия нормализованная); registration — index со `items[]` (страницы с `lower`/`upper`), страница со `items[]`, у элемента может быть встроенный `catalogEntry` — иначе запрашивается лист по `@id`. Из `catalogEntry`: `version` (предпочтительно `verbatimVersion`, если есть), `dependencyGroups` (отсутствует или null → метаданные неизвестны), в группе `targetFramework` (пусто или отсутствует → группа `any`) и `dependencies` (отсутствует или null → пустая группа), в зависимости `id` и `range`; `listed` (отсутствует → Listed). Строка TFM → `TargetFrameworks.ParseFromFeed`, диапазон → `PackageVersionRange.Parse`. Адрес содержимого — `packageContent` из registration, если есть, иначе адрес flat container.

**Пробный GET (§9.4).** `Range: bytes=0-16383`; 206 или 200 → из потока читается не больше 16 КБ, поток освобождается; первые два байта `PK` → `Available(attempts, status, now, контекст)`; иначе `Unknown(ProtocolError, «не содержимое пакета»)`. 416/405 → один обычный GET тем же правилом. HEAD и успешные метаданные подтверждением не являются. Весь пакет никогда не буферизуется и не сохраняется.

**Тесты** (`tests/NuGetResolver.Tests/Collector/`, `FakeTransport` со сценарием ответов по URL и журналом запросов с заголовками): каждая строка таблицы — Theory; T27–T32, T33 (429 с `Retry-After`, 503, таймаут, обрыв потока, затем успех), T34 (исчерпание попыток → `Unknown(TemporaryFailure)`, не `Unavailable`), T35 (два закрытых feeds и публичный: credentials только к доверенным, публичный без них, редирект на чужой host — без заголовка; маячки не встречаются ни в одном исключении и сообщении), T39 (отмена во время задержки завершает ожидание; HTTP 200 с HTML не считается доступностью). Retry-тесты идут на управляемых часах и укладываются в секунды.

## Этап 3. Collector — `src/NuGetResolver/Collector/` (`SourceConfig.cs`, `CollectorOptions.cs`, `Collector.cs`, `CollectReport.cs`)

**Контракт.** `SourceConfig(string Name, Uri Url, bool Authenticated)`. `CollectorOptions`: `CachePath`, `Sources` (в порядке приоритета), `Credentials?`, `AccessContext` (`anonymous`, если credentials не заданы; вместе с credentials — только явный идентификатор от вызывающего кода, иначе `ArgumentException`: идентификатор не выводится из секрета, а смена credentials — это смена идентификатора), `ITransport`, `RetryPolicy`, `AvailabilityTtl` (по умолчанию 24 ч), `MaxParallelism` (по умолчанию 4, `SemaphoreSlim`), `OverallTimeout` (по умолчанию 10 мин), `MaxRounds` (по умолчанию 10), `Func<DateTimeOffset> now`, `SearchOptions` для промежуточных запусков. `Collector.Collect(Requirements requirements, CollectorOptions options, CancellationToken)` → `CollectReport`: состояние каждого источника, число запросов по видам, счётчики доступности (Available / Unavailable / Unknown), число раундов, `CorruptedFiles`, итоговый `SearchResult`.

**Шаги.**
1. Записать `manifest.json` с источниками в порядке объявления.
2. Для каждого источника — service index с retry и классификацией. Недоступен → `SourceState.IsUnavailable(причина)` в кеш, источник пропускается, остальные продолжаются.
3. Замыкание от roots (constraint-only не является корнем обхода — T04): для каждого ID в каждом источнике — индекс версий (обновляется при каждом `collect`), затем метаданные каждой перечисленной версии, которой нет в кеше (неизменившиеся версии повторно не запрашиваются — T21). Из метаданных берутся группы, совместимые с целевым TFM, их зависимости ставятся в очередь. Dependency groups хранятся для всех TFM (T15). Индекс пишется после метаданных — без unlisted-версий.
4. Цикл «собрать недостающее и пересчитать»: `snapshot = OpenSnapshot(…)`, `new SearchResolver(snapshot, tfm, политика, searchOptions).Search(requirements)`; из `result.Incompleteness` берутся записи с `IsCollectable` и превращаются в работу: отсутствует индекс или метаданные — запросить; доступность не подтверждена — пробный GET каждой перечисленной в индексе версии этого пакета в этом источнике, удовлетворяющей диапазонам записи (`Diagnostic.Constraints`) и не имеющей свежей записи. Раунды повторяются, пока появляется новая работа; пределы — `MaxRounds` и `OverallTimeout`.
5. Свежесть доступности: запись действует, если `checkedAt + AvailabilityTtl >= now` и её контекст совпадает с контекстом запуска; `Unavailable` и `Unknown` перепроверяются при каждом `collect`, истёкшие — тоже.
6. Итог: snapshot открывается заново, финальный `Search`, отчёт.

Правила: ошибка одного пакета или источника не останавливает остальные; метаданные разных источников для одного ID никогда не сливаются; доступность не переносится между источниками (T36); отмена прекращает работу немедленно; в кеш и логи секреты не попадают.

**Тесты** (`tests/NuGetResolver.Tests/Collector/`, `FakeV3Feed` на основе `RepositoryModel`/фикстур: service index, flat container, registration, байты `.nupkg` со сценариями сбоев): T04, T15, T20 (offline — ноль запросов при неполном кеше), T21, T22, T23 (сетевая ошибка → диагностика, кеш цел), T27, T28, T30, T34, T35 (секретов нет в кеше и логах), T36, T37, T38.

## Живой прогон — opt-in live-тест (в конце, не блокирует запуск)

`tests/NuGetResolver.Tests/Collector/LiveFeedSmokeTests.cs` с собственным атрибутом `LiveFactAttribute` (наследник `FactAttribute`, ставит `Skip`, если переменная окружения `NUGET_RESOLVER_LIVE` не равна `1`): настоящий `HttpClientTransport`, один источник nuget.org, кеш во временном каталоге, требования — roots `Serilog` `[4.0.0,)` и `Serilog.Sinks.Console` `[6.0.0,)`, constraint `Serilog` `[4.0.0,)`, net8.0, `minimal`. Тест печатает через `ITestOutputHelper`: состояние источника, число запросов по видам, счётчики доступности, статус поиска, каталог, `SnapshotId`; затем повторно открывает snapshot и проверяет, что второй `Search` даёт равный результат. В обычном прогоне тест пропущен.

Запуск в конце запуска: `NUGET_RESOLVER_LIVE=1 dotnet test NuGetResolver.sln --no-build --filter "FullyQualifiedName~LiveFeedSmoke" --logger "console;verbosity=detailed"`. Вывод попадает в отчёт запуска. Отказ сети — не провал запуска; падение по нашей вине (исключение, трассировка) — повод для одного исправления.

## Не входит в эту задачу

Вывод и CLI — задачи 5, 6, 7 и 9; `validate` с настоящим restore — задача 8; README и приёмка — задача 10. Их делают утром, с человеком. Всё, что не закрыто за ночь, перечисляется в отчёте запуска с доказательствами.

## Критерии готовности

- `dotnet build NuGetResolver.sln -p:TreatWarningsAsErrors=true` и `dotnet test NuGetResolver.sln` зелёные, без сети.
- Сквозной программный сценарий на имитации feeds проходит: requirements → `Collector` → кеш → `FileMetadataSnapshot` → `SearchResolver`.
- Snapshot не делает ни одного запроса (проверяется счётчиком транспорта).
- Все три состояния доступности получены в тестах; ни одна выбранная версия не попадает в результат без успешной проверки в snapshot.
- В кеше и логах нет секретов; проверка сертификатов нигде не отключена.
- Ни один путь кеша не выходит за пределы каталога кеша; коллизии регистра обнаруживаются.
- Solver и Domain не изменились (кроме правок, которых требует компиляция контрактов, — каждая объясняется в отчёте), новых пакетов нет.
- Живой прогон выполнен и его вывод в отчёте.
- `AGENTS.md` описывает фактическое состояние: команды, структура, решения этой задачи; про `Output/`, `Commands/` и `Program.cs` говорит, что они до задач 5–7.
