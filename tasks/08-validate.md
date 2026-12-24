# Задача 8. CLI: validate — проверка результата стандартным NuGet Restore

Малая задача для самостоятельной работы, сокращённым циклом: около двух часов. После — коммит. Зависит от задач 4, 5 и 7. Здесь нужны ваши глаза: первое настоящее сравнение нашей модели с restore почти всегда показывает расхождения, которые надо разобрать.

## Цель

Закрыть последнее обязательное требование ТЗ: результат не считается NuGet-проверенным, пока один настоящий `dotnet restore` на синтетическом проекте его не подтвердил.

## Что прочитать

ТЗ §11, §12 (`ValidationFailed`, статус проверки отдельно от статуса поиска), `AGENTS.md` (раздел «Architecture boundaries» — про приближение NuGet и один restore на итоговом графе; решения задачи 3 — `NuGetValidation` всегда `NotRun`), `tasks/07-cli-collect-resolve.md` (как устроены команды и exit codes).

## Состав работы

Файлы в `src/NuGetResolver/Commands/`: `RestoreValidator.cs`, `SyntheticProject.cs`, `AssetsFileReader.cs`, `AssetsComparator.cs`, `ValidationReport.cs`, `ValidateCommand.cs`.

```text
nuget-resolver validate <requirements.json> --props <Directory.Packages.props> [--cache <dir>]
                                  [--source Name=Url]... [--auth Name]... [--username <u>] [--password <p>]
                                  [--access-context <id>] [--output <props для resolve>]
```

- `validate` сначала получает решение так же, как `resolve` (offline по кешу; `--props` указывает файл, который проверяем: свой или пришедший со стороны), затем проверяет его restore'ом. Если решение не получено — код как у `resolve`, restore не запускается.
- `SyntheticProject` создаёт во временном каталоге (`Path.GetTempPath()`): `validate.csproj` с целевым TFM из требований и `<PackageReference Include="X" />` без `Version` на каждый root (constraint-only пакетов там нет); копию props рядом под именем `Directory.Packages.props`; центральное управление версиями и transitive pinning проект включает сам — в `validate.csproj` или в `Directory.Build.props` временного каталога, потому что props из задачи 5 их больше не содержит (решение владельца, 24.12.2026); `nuget.config` с `<clear/>` и источниками в порядке приоритета — теми же, что давали метаданные; `global.json`, выбирающий SDK той же мажорной версии, что целевой TFM, если такой установлен (`dotnet --list-sdks`), иначе не создаётся.
- Credentials для restore — только через `packageSourceCredentials` в этом временном `nuget.config`; файл создаётся с правами только владельца и удаляется в `finally`. В props, отчёт и логи секреты не попадают. Это описывается в README (задача 10).
- Один запуск `dotnet restore` в этом каталоге, с токеном и таймаутом; вывод NuGet перехватывается.
- `AssetsFileReader` читает `obj/project.assets.json`: `targets` с `libraries` и зависимостями, `project.frameworks` с прямыми зависимостями.
- `AssetsComparator.Compare(expected, assets, restoreOutput)` — чистая функция, возвращает `ValidationReport` с перечнем расхождений «ожидалось / фактически». Проверяется: код возврата 0 и ни одной ошибки или предупреждения NuGet (`NU1107`, `NU1108`, `NU1605`, `NU1608`, `NU1701` и другие `NU1xxx`); каждый root разрешён в версию каталога; каждый pin — в версию каталога; версии удовлетворяют диапазонам roots и пользовательским constraints; зависимости каждой библиотеки удовлетворены разрешёнными версиями; лишних прямых зависимостей нет.
- Итог: `Passed` → код 0, `Failed` → код 7 и список расхождений в stderr. Статус проверки не меняет результат поиска и не переписывает props.

## Тесты

`tests/NuGetResolver.Tests/Commands/` (фикстуры — `tests/NuGetResolver.Tests/Fixtures/assets/`).

- T25: подготовленный `project.assets.json` с расхождением (версия root не совпадает с каталогом) → `Failed`, в отчёте названо, что разошлось; совпадающий файл → `Passed`.
- T24: настоящий `dotnet restore` без сети. Folder feed во временном каталоге с `.nupkg`, собранными в тесте (`System.IO.Compression`: nuspec с зависимостями, мета-пакеты без lib), props из задачи 5, пример с CPM и transitive pinning → `Passed`, граф соответствует требованиям. Если restore в окружении недоступен, тест пропускается с причиной, а не падает.
- Отчёт о расхождении читается глазами: по нему понятно, какая версия и почему не совпала.

## Критерии готовности

- Сборка с warnings-as-errors и все тесты зелёные, без сети.
- `dotnet run --project src/NuGetResolver -- validate examples/requirements.smoke.json --props /tmp/nr/Directory.Packages.props --cache /tmp/nr/cache` на результате ручного прогона задачи 7 даёт `Passed`; любое расхождение разобрано и объяснено — в коде, если ошибка наша, или в README, как ограничение модели.
- В `AGENTS.md` команда `validate` описана как реализованная.
