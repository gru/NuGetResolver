# Задача 5. Вывод: Directory.Packages.props

Малая задача для самостоятельной работы, сокращённым циклом (без workflow): около часа. После — коммит.

## Цель

По каталогу результата поиска получить валидный `Directory.Packages.props` по ТЗ §5 и уметь записать его атомарно, не трогая существующий файл при ошибке.

## Что прочитать

`AGENTS.md` (решения задачи 3 — как устроены `Catalog`, `CatalogEntry` и в каком написании выводятся ID и версии; раздел «Status honesty»), ТЗ §5, `src/NuGetResolver/Solver/CatalogEntry.cs` и `SearchResult.cs`.

## Состав работы

`src/NuGetResolver/Output/PropsWriter.cs`, namespace `NuGetResolver.Output` — единственный namespace папки, под-namespace'ы запрещены (`NamespaceLayoutTests`). Файл `.gitkeep` в папке удалить.

- `static string Render(IReadOnlyList<CatalogEntry> catalog)` — XML по образцу §5, без объявления XML: `Project`, `PropertyGroup` с `ManagePackageVersionsCentrally` и `CentralPackageTransitivePinningEnabled` в `true`, затем два `ItemGroup` с записями `PackageVersion Include="…" Version="…"`: первый, `Label="Pins"`, — дополнительные pins, второй, без атрибутов, — roots; внутри каждой группы сортировка по ID, группа без записей не пишется (решение владельца, 23.12.2026).
- `static void WriteAtomically(string path, string xml)` — временный файл в том же каталоге и переименование с заменой; при любой ошибке существующий файл остаётся нетронутым.
- Формат: UTF-8 без BOM, переводы строки CRLF, отступы в два пробела, атрибуты `Include` и `Version` через `XElement` (корректное экранирование), без комментариев и без итогового пробела.
- Ровно одна запись на ID. Root выводится в написании секции `packages`, pin — в написании индекса пакета; версия — `ToNormalizedString()`; порядок внутри группы — `Comparer<PackageId>.Default`. Обычные транзитивные пакеты в каталог не попадают: в `SearchResult.Catalog` их и нет.
- Зависимости — только от типов результата Solver'а. Без JSON, без сети, без консоли; единственный I/O — запись файла.

## Тесты

`tests/NuGetResolver.Tests/Output/PropsWriterTests.cs`, namespace `NuGetResolver.Tests.Output`.

- Образец из §5 как строка: заданный каталог даёт ожидаемый XML побайтово.
- T18: тот же каталог даёт тот же XML; другой порядок записей на входе на результат не влияет.
- Одна запись на ID; root, он же транзитивный, — одна запись (T13); pins присутствуют, лишних записей нет.
- T23: при ошибке записи (каталог недоступен, путь занят каталогом) существующий файл не изменён и временный файл не остался.
- Каталог для проверок берётся настоящий: `SearchResolver` на in-memory snapshot фикстуры `t17-…` — `minimal` даёт A и B без pins, `latest` даёт A, B и pin C.

## Критерии готовности

- `dotnet build NuGetResolver.sln -p:TreatWarningsAsErrors=true` и `dotnet test NuGetResolver.sln` зелёные.
- `dotnet test NuGetResolver.sln --filter "FullyQualifiedName~NuGetResolver.Tests.Output"` зелёный; XML из теста открывается глазами и совпадает с образцом §5.
- В `AGENTS.md` строка про `Output/` говорит, что props пишутся здесь, а отчёт остался за задачей 6.
