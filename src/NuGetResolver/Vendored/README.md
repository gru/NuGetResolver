# Vendored: исходники NuGet.Versioning и NuGet.Frameworks 7.9.1

Байт в байт копии исходников из [NuGet/NuGet.Client](https://github.com/NuGet/NuGet.Client), коммит
`a15b8284a0dced747ff434cd44404ed23c8c4d3c` — тот, что записан в nuspec пакетов `NuGet.Versioning` 7.9.1 и
`NuGet.Frameworks` 7.9.1 («[7.9.x] Update patch version to 7.9.1», 2026-11-14). Лицензия — Apache-2.0, текст в
[LICENSE.txt](LICENSE.txt); заголовки с уведомлением об авторских правах стоят в каждом файле.

Пакетных ссылок у приложения нет: эти файлы компилируются прямо в сборку `NuGetResolver` (ТЗ §8 — ровно два
`.csproj`), namespaces и содержимое — как у upstream. Файлы лежат как есть: их не редактируют и не переименовывают
(включая BOM в `Resources.Designer.cs` и `Strings.Designer.cs`).

## Что откуда

| Здесь | В NuGet.Client | Кем подключён upstream |
|---|---|---|
| `NuGet.Versioning/*.cs`, `NuGet.Versioning/Resources.resx` | `src/NuGet.Core/NuGet.Versioning/` | `NuGet.Versioning.csproj` — файлы своего каталога |
| `NuGet.Frameworks/*.cs`, `comparers/`, `def/`, `NuGet.Frameworks/Strings.resx` | `src/NuGet.Core/NuGet.Frameworks/` | `NuGet.Frameworks.csproj` — файлы своего каталога |
| `Shared/EqualityUtility.cs` | `build/Shared/EqualityUtility.cs` | только `NuGet.Versioning.csproj` (`<Compile Include>`) |
| `Shared/` — остальные шесть файлов | `build/Shared/` | обе библиотеки (`<Compile Include>`) |

Шесть общих файлов upstream компилирует в каждую библиотеку отдельно; здесь сборка одна, поэтому они лежат один раз.
Namespaces: `NuGet.Versioning`, `NuGet.Frameworks`, `NuGet.Shared` и `NuGet` (общие файлы).

Оба `.resx` встроены в сборку под исходными именами — `NuGet.Versioning.Resources.resources` и
`NuGet.Frameworks.Strings.resources`; их задаёт `LogicalName` в `NuGetResolver.csproj`, а читает
`ResourceManager` в `Resources.Designer.cs` и `Strings.Designer.cs`. Designer-файлы — часть upstream-копии,
пересоздавать их из IDE не нужно.

## Что не перенесено

- `Properties/AssemblyInfo.cs` обеих библиотек: там только `[assembly: CLSCompliant(true)]`. В одной сборке две такие
  записи конфликтуют, а одна потребовала бы CLS-совместимости от всех публичных типов приложения. На поведение не
  влияет.
- `*.csproj`, `PublicAPI.*.txt`, `README.md` — служебные файлы сборки и анализаторов upstream.
- `xlf/` — переводы строк ресурсов. Сателлитных сборок в nupkg нет, так что приложение их не получало и раньше:
  сообщения библиотек на английском — как и с пакетами.

## Как обновить

Взять коммит из `repository` в nuspec нужной версии, заменить файлы таблицы выше целиком и сверить отличия:

```sh
git clone --filter=blob:none --no-checkout https://github.com/NuGet/NuGet.Client.git NuGet.Client
git -C NuGet.Client fetch --depth 1 --filter=blob:none origin <коммит>
git -C NuGet.Client checkout FETCH_HEAD -- src/NuGet.Core/NuGet.Versioning src/NuGet.Core/NuGet.Frameworks build/Shared LICENSE.txt
diff -r NuGet.Client/src/NuGet.Core/NuGet.Versioning src/NuGetResolver/Vendored/NuGet.Versioning
```

Если в новой версии в csproj библиотек добавятся общие файлы или изменятся условия компиляции — перенести и это.
Целостность самой копии держат тесты `NamespaceLayoutTests` (ровно четыре vendor-namespace в сборке) и
`DomainBoundaryTests` (типы `NuGetVersion` и `NuGetFramework` объявлены в сборке приложения), NuGet-семантику —
репетиционные тесты `NuGetVersioningRehearsalTests`, `NuGetFrameworksRehearsalTests` и `FrameworkSelectionTests`.
