# Задача 6. Вывод: JSON-отчёт

Малая задача для самостоятельной работы, сокращённым циклом: 1–1,5 часа. После — коммит. Не зависит от задач 5 и 7 — от результата Solver'а и snapshot.

## Цель

Машиночитаемый отчёт по ТЗ §5: что выбрано и почему, что исключено и по какой причине, насколько можно доверять результату. Детерминированный и без секретов.

## Что прочитать

ТЗ §5 (список содержимого отчёта) и §12 (эффективные значения настроек, статус проверки NuGet отдельно от статуса поиска), `AGENTS.md` (решения задачи 3 — состав `SearchResult`), `src/NuGetResolver/Solver/SearchResult.cs`, `src/NuGetResolver/Domain/Statuses.cs` (`Diagnostic` и его структурные поля), `src/NuGetResolver/Domain/IMetadataSnapshot.cs`.

## Состав работы

`src/NuGetResolver/Output/ReportWriter.cs`, namespace `NuGetResolver.Output` (под-namespace'ы запрещены). JSON через System.Text.Json — в `Output/` он разрешён.

- `static string Render(ReportInput input)`; `ReportInput(SearchResult result, IMetadataSnapshot snapshot, IReadOnlyList<KeyValuePair<string, string>> effectiveSettings, NuGetFramework targetFramework)` — TFM передаётся отдельным аргументом: результат поиска его не несёт, а §5 требует его в отчёте (решение владельца, 23.12.2026). Модель отчёта — небольшие record'ы в этом же файле, сериализуемые `JsonSerializer` с отступом и фиксированным порядком свойств.
- Содержимое, по пунктам §5:
  - `targetFramework`, `optimization`, `cache`: `snapshotId`, источники с именем и состоянием (`GetSourceState`);
  - `roots`: ID, версия, rank (`CatalogEntry.Root`, `Freshness`); `pins`: ID, версия, причина (`PinJustification.Kind`, `Proven`, текст диагностики);
  - `graph`: каждый пакет — ID, версия, источник, зависимости с диапазонами (`SearchResult.Graph`, `ApplicableGroups`);
  - `availability` — результаты проверки скачиваемости и причины исключения версий: источник, ID, версия, статус, причина, HTTP-статус, число попыток, время проверки (выбранные версии из `SearchResult.Graph` и исключённые из `SearchResult.Exclusions` с записями доступности в них — решение владельца, 23.12.2026: на `t17` исключать нечего);
  - `constraints`: ID, диапазон, статус `absent` / `satisfied` / `pinned` / `conflict` (`SearchResult.ConstraintEvaluations`);
  - `search`: статус, причина остановки, оценка (`Score`), статистика; затем `incompleteness`, `conflicts`, `diagnostics`;
  - `nuGetValidation`: всегда `NotRun` — его меняет только `validate` (задача 8);
  - `settings`: эффективные значения, которые передал вызывающий код.
- Секретов нет по построению: в отчёт попадают только имена источников и то, что передано в `effectiveSettings`; URL с userinfo, заголовки и credentials сюда не попадают никогда. Имена источников в отчёт — без userinfo.
- Тот же ввод даёт побайтово ту же строку.

## Тесты

`tests/NuGetResolver.Tests/Output/ReportWriterTests.cs`.

- Каждый пункт §5 присутствует в отчёте по результату фикстуры `t17-…` (стратегия `latest`: есть root, pin, транзитивные пакеты, диапазоны).
- Статусы constraints — все четыре на подходящих фикстурах (T04 — `absent`, T05 — `satisfied`, T06 — `pinned`, T08 — `conflict`). В оценках найденного решения `conflict` недостижим, без решения оценки пусты — статус выводится из конфликтов результата (решение владельца, 23.12.2026).
- Детерминизм: тот же ввод → та же строка; другой `SnapshotId` → другая строка.
- T35: значения-маячки credentials не встречаются в отчёте.
- `nuGetValidation` — `NotRun` во всех случаях.

## Критерии готовности

- Сборка с warnings-as-errors и все тесты зелёные.
- `dotnet test NuGetResolver.sln --filter "FullyQualifiedName~NuGetResolver.Tests.Output"` зелёный; отчёт, сохранённый тестом во временный каталог, читается глазами: по нему понятно, почему выбрана каждая версия.
- В `AGENTS.md` строка про `Output/` актуальна.
