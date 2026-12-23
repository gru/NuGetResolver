using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using NuGet.Frameworks;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Output;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Collector;
using NuGetResolver.Tests.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;
using static NuGetResolver.Tests.Solver.SearchScenarioHelpers;

namespace NuGetResolver.Tests.Output;

/// <summary>
/// JSON-отчёт (задача 6; ТЗ §5, §12 — T04, T05, T06, T08, T17, T18, T19, T35): каждый пункт §5 по результату поиска
/// на настоящей фикстуре, все четыре статуса constraints, детерминированность, отчёт без решения, секреты в отчёте
/// отсутствуют. Вид отчёта — решения владельца; образец лежит строковой константой и просматривается глазами.
/// </summary>
public sealed class ReportWriterTests
{
    private const string T04Fixture = SearchFixtureScenarios.T04Fixture;
    private const string T05Fixture = "t05-constraint-satisfied-naturally.json";
    private const string T06Fixture = SearchFixtureScenarios.T06Fixture;
    private const string T08Fixture = SearchFixtureScenarios.T08Fixture;
    private const string T17Fixture = SearchFixtureScenarios.T17Fixture;
    private const string T19Fixture = SearchFixtureScenarios.T19Fixture;

    // Ключи верхнего уровня — в порядке ТЗ §5; последний — эффективные настройки.
    private static readonly string[] Sections =
    [
        "targetFramework", "optimization", "cache", "roots", "pins", "graph", "availability", "constraints",
        "search", "incompleteness", "conflicts", "diagnostics", "nuGetValidation", "settings",
    ];

    // Образец остаётся во временном каталоге после прогона, чтобы его можно было прочитать глазами.
    private static readonly string SampleDirectory = Path.Combine(Path.GetTempPath(), "nuget-resolver-report-tests");

    private static readonly NuGetFramework Net8 = TargetFrameworks.ParseInput("net8.0");

    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoSettings = [];

    /// <summary>Пример ТЗ §7: roots A и B, constraint C ≥ 2.10.0.</summary>
    private static TestRequirementsBuilder ExampleOfSection7(OptimizationStrategy strategy) =>
        TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(strategy);

    private static TestRequirementsBuilder Exactly210(string rootRange) =>
        TestRequirements.Roots(("A", rootRange)).Constraints(("C", "[2.10.0]"));

    private static KeyValuePair<string, string> Setting(string name, string value) => new(name, value);

    private static (SearchResult Result, InMemorySnapshot Snapshot) SearchOn(string fixture, TestRequirementsBuilder requirements, SearchOptions? options = null)
    {
        var snapshot = RepositoryFixtures.Load(fixture).Snapshot;
        return (Search(snapshot, requirements, options: options), snapshot);
    }

    private static string Render((SearchResult Result, InMemorySnapshot Snapshot) run, IReadOnlyList<KeyValuePair<string, string>>? settings = null) =>
        ReportWriter.Render(new ReportInput(run.Result, run.Snapshot, settings ?? NoSettings, Net8));

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static string[] Keys(JsonNode node) => [.. node.AsObject().Select(static property => property.Key)];

    private static string[] Texts(JsonNode array, string property) => [.. array.AsArray().Select(entry => (string)entry![property]!)];

    // Сравнение поддеревьев: при расхождении печатает обе стороны целиком.
    private static void AssertJson(string expected, JsonNode? actual) =>
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(expected), actual),
            $"Ожидается:{Environment.NewLine}{expected}{Environment.NewLine}Фактически:{Environment.NewLine}{actual?.ToJsonString()}");

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonArray array => array.SelectMany(Strings),
        JsonObject @object => @object.SelectMany(static property => Strings(property.Value)),
        JsonValue value when value.TryGetValue<string>(out var text) => [text],
        _ => [],
    };

    // ---- T17: каждый пункт §5 есть в отчёте по результату поиска на t17 (стратегия latest: root, pin, транзитивные пакеты, диапазоны) ----

    [Fact]
    public void T17_Latest_report_carries_every_section_of_spec_section_5()
    {
        var run = SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));
        var report = Parse(Render(run, [Setting("strategy", "latest"), Setting("maxStates", "20000")]));

        Assert.Equal(Sections, Keys(report));

        // TFM, стратегия и кеш: идентификатор snapshot и источники по именам с состоянием.
        Assert.Equal("net8.0", (string)report["targetFramework"]!);
        Assert.Equal("latest", (string)report["optimization"]!);
        AssertJson($$"""
            { "snapshotId": "{{run.Snapshot.SnapshotId}}", "sources": [ { "name": "nuget.org", "state": "Available", "reason": null, "detail": null } ] }
            """, report["cache"]);

        // Roots с рангами свежести и кандидатами, относительно которых ранг считается; дополнительный pin с причиной,
        // доказательством и текстом диагностики.
        AssertJson("""
            [ { "id": "A", "version": "5.0.0", "rank": 0, "candidates": [ "5.0.0" ] }, { "id": "B", "version": "4.0.0", "rank": 0, "candidates": [ "4.0.0", "3.0.0" ] } ]
            """, report["roots"]);
        var pin = Assert.Single(report["pins"]!.AsArray());
        Assert.Equal(["id", "version", "reason", "proven", "diagnostic", "withoutPin"], Keys(pin!));
        Assert.Equal("C", (string)pin!["id"]!);
        Assert.Equal("2.10.0", (string)pin["version"]!);
        Assert.Equal("UserConstraint", (string)pin["reason"]!);
        Assert.True((bool)pin["proven"]!);
        Assert.Equal("PinAdded", (string)pin["diagnostic"]!["code"]!);
        var withoutPin = Assert.Single(pin["withoutPin"]!.AsArray());
        Assert.Equal(
            ["rule", "kind", "severity", "code", "package", "version", "source", "message", "constraints"],
            Keys(withoutPin!));
        Assert.Equal("ConstraintViolated", (string)withoutPin!["kind"]!);
        Assert.Equal("NoCandidateInRange", (string)withoutPin!["code"]!);
        Assert.Equal("Error", (string)withoutPin!["severity"]!);
        Assert.Equal("C", (string)withoutPin!["package"]!);
        Assert.Equal("2.0.0", (string)withoutPin!["version"]!);

        // Полный граф: ID, версия, источник, зависимости с диапазонами.
        Assert.Equal(["A", "B", "C", "E"], Texts(report["graph"]!, "id"));
        AssertJson("""
            { "id": "A", "version": "5.0.0", "source": "nuget.org", "group": { "kind": "WithDependencies", "framework": "net8.0", "origin": "Nearest", "reason": null, "detail": null }, "dependencies": [ { "id": "C", "range": "[2.0.0, )" } ] }
            """, report["graph"]![0]);
        AssertJson("[ { \"id\": \"E\", \"range\": \"[1.0.0, )\" } ]", report["graph"]![1]!["dependencies"]);
        Assert.Empty(report["graph"]![2]!["dependencies"]!.AsArray());

        // Скачиваемость выбранных версий: статус, причина, HTTP-статус, попытки и время проверки.
        Assert.Equal(["A", "B", "C", "E"], Texts(report["availability"]!, "id"));
        AssertJson("""
            { "source": "nuget.org", "id": "A", "version": "5.0.0", "status": "Available", "reason": "Confirmed", "httpStatus": 206, "attempts": 1, "checkedAt": "2026-01-01T10:00:00+00:00", "exclusion": null, "message": null }
            """, report["availability"]![0]);

        // Constraint: пакет закреплён pin-ом, закреплённая версия удовлетворяет диапазону.
        AssertJson("""
            [ { "id": "C", "range": "[2.10.0, )", "status": "pinned", "version": "2.10.0" } ]
            """, report["constraints"]);

        // Статус поиска, причина остановки, оценка и статистика; неполноты и конфликтов нет.
        AssertJson($$"""
            { "status": "Optimal", "stopReason": "Exhausted", "score": { "pinCount": 1, "rankSum": 0 }, "statistics": { "statesEvaluated": {{run.Result.Statistics.StatesEvaluated}}, "validFound": {{run.Result.Statistics.ValidFound}}, "maxStates": 20000 } }
            """, report["search"]);
        AssertJson("[]", report["incompleteness"]);
        AssertJson("[]", report["conflicts"]);
        Assert.Contains(report["diagnostics"]!.AsArray(), static entry => (string)entry!["code"]! == "PinAdded");

        // Статус проверки NuGet отдельно от статуса поиска; эффективные настройки — объект по именам.
        Assert.Equal("NotRun", (string)report["nuGetValidation"]!);
        AssertJson("{ \"maxStates\": \"20000\", \"strategy\": \"latest\" }", report["settings"]);
    }

    // ---- T04, T05, T06, T08: статусы constraints — absent, satisfied, pinned, conflict ----

    [Theory]
    [InlineData(T04Fixture, "*", "A", "Zzz", "[2.10.0,)", "[2.10.0, )", "absent", null)]
    [InlineData(T05Fixture, "*", "PackageA", "PackageC", "[2.0.0,)", "[2.0.0, )", "satisfied", "3.0.0")]
    [InlineData(T06Fixture, "*", "A", "C", "[2.10.0,)", "[2.10.0, )", "pinned", "2.10.0")]
    [InlineData(T08Fixture, "[5.0.0]", "A", "C", "[2.10.0]", "[2.10.0, 2.10.0]", "conflict", "3.0.0")]
    public void T04_T05_T06_T08_Constraint_statuses_absent_satisfied_pinned_conflict(
        string fixture, string rootRange, string root, string constrained, string requirement, string range, string status, string? version)
    {
        // T08: A закреплён на 5.0.0 — C естественно 3.0.0, требуется ровно 2.10.0; решения нет, и конфликт называет
        // ограничение нарушенным — статус conflict выводится из конфликтов результата.
        var report = Parse(Render(SearchOn(fixture, TestRequirements.Roots((root, rootRange)).Constraints((constrained, requirement)))));

        var expected = $$"""
            [ { "id": "{{constrained}}", "range": "{{range}}", "status": "{{status}}", "version": {{(version is null ? "null" : $"\"{version}\"")}} } ]
            """;
        AssertJson(expected, report["constraints"]);
    }

    // ---- T17: образец отчёта — побайтово и файлом во временном каталоге ----

    // Образец для примера ТЗ §7 (t17, latest) без настроек: просмотрен глазами — по каждой выбранной версии видно,
    // почему она выбрана (ранги и кандидаты roots, у pin — причина и нарушения без него).
    private const string Sample = """
    {
      "targetFramework": "net8.0",
      "optimization": "latest",
      "cache": {
        "snapshotId": "t17-strategies",
        "sources": [
          {
            "name": "nuget.org",
            "state": "Available",
            "reason": null,
            "detail": null
          }
        ]
      },
      "roots": [
        {
          "id": "A",
          "version": "5.0.0",
          "rank": 0,
          "candidates": [
            "5.0.0"
          ]
        },
        {
          "id": "B",
          "version": "4.0.0",
          "rank": 0,
          "candidates": [
            "4.0.0",
            "3.0.0"
          ]
        }
      ],
      "pins": [
        {
          "id": "C",
          "version": "2.10.0",
          "reason": "UserConstraint",
          "proven": true,
          "diagnostic": {
            "severity": "Info",
            "code": "PinAdded",
            "message": "Добавлен дополнительный pin: C 2.10.0 — естественная версия пакета не удовлетворяет условному ограничению.",
            "package": "C",
            "version": "2.10.0",
            "source": "nuget.org",
            "targetFramework": "net8.0",
            "detail": null,
            "metadataReason": null,
            "availability": null,
            "constraints": [
              {
                "id": "C",
                "range": "[2.10.0, )",
                "from": "requirements",
                "section": "constraints",
                "parent": null
              }
            ]
          },
          "withoutPin": [
            {
              "rule": "ActiveConstraintsSatisfied",
              "kind": "ConstraintViolated",
              "severity": "Error",
              "code": "NoCandidateInRange",
              "package": "C",
              "version": "2.0.0",
              "source": "nuget.org",
              "message": "C [2.10.0, ) — requirements.json (constraints)\nC [2.0.0, ) — зависимость A 5.0.0 (nuget.org)\nВерсия C 2.0.0 не удовлетворяет: C [2.10.0, ) — requirements.json (constraints); A зафиксирован как root на версии 5.0.0.\nЗатронутые roots: A.\nРазрешение невозможно для net8.0.",
              "constraints": [
                {
                  "id": "C",
                  "range": "[2.10.0, )",
                  "from": "requirements",
                  "section": "constraints",
                  "parent": null
                },
                {
                  "id": "C",
                  "range": "[2.0.0, )",
                  "from": "dependency",
                  "section": null,
                  "parent": {
                    "id": "A",
                    "version": "5.0.0",
                    "source": "nuget.org"
                  }
                }
              ]
            }
          ]
        }
      ],
      "graph": [
        {
          "id": "A",
          "version": "5.0.0",
          "source": "nuget.org",
          "group": {
            "kind": "WithDependencies",
            "framework": "net8.0",
            "origin": "Nearest",
            "reason": null,
            "detail": null
          },
          "dependencies": [
            {
              "id": "C",
              "range": "[2.0.0, )"
            }
          ]
        },
        {
          "id": "B",
          "version": "4.0.0",
          "source": "nuget.org",
          "group": {
            "kind": "WithDependencies",
            "framework": "net8.0",
            "origin": "Nearest",
            "reason": null,
            "detail": null
          },
          "dependencies": [
            {
              "id": "E",
              "range": "[1.0.0, )"
            }
          ]
        },
        {
          "id": "C",
          "version": "2.10.0",
          "source": "nuget.org",
          "group": {
            "kind": "NoDependencies",
            "framework": null,
            "origin": "Nearest",
            "reason": null,
            "detail": null
          },
          "dependencies": []
        },
        {
          "id": "E",
          "version": "1.0.0",
          "source": "nuget.org",
          "group": {
            "kind": "NoDependencies",
            "framework": null,
            "origin": "Nearest",
            "reason": null,
            "detail": null
          },
          "dependencies": []
        }
      ],
      "availability": [
        {
          "source": "nuget.org",
          "id": "A",
          "version": "5.0.0",
          "status": "Available",
          "reason": "Confirmed",
          "httpStatus": 206,
          "attempts": 1,
          "checkedAt": "2026-01-01T10:00:00+00:00",
          "exclusion": null,
          "message": null
        },
        {
          "source": "nuget.org",
          "id": "B",
          "version": "4.0.0",
          "status": "Available",
          "reason": "Confirmed",
          "httpStatus": 206,
          "attempts": 1,
          "checkedAt": "2026-01-01T10:00:00+00:00",
          "exclusion": null,
          "message": null
        },
        {
          "source": "nuget.org",
          "id": "C",
          "version": "2.10.0",
          "status": "Available",
          "reason": "Confirmed",
          "httpStatus": 206,
          "attempts": 1,
          "checkedAt": "2026-01-01T10:00:00+00:00",
          "exclusion": null,
          "message": null
        },
        {
          "source": "nuget.org",
          "id": "E",
          "version": "1.0.0",
          "status": "Available",
          "reason": "Confirmed",
          "httpStatus": 206,
          "attempts": 1,
          "checkedAt": "2026-01-01T10:00:00+00:00",
          "exclusion": null,
          "message": null
        }
      ],
      "constraints": [
        {
          "id": "C",
          "range": "[2.10.0, )",
          "status": "pinned",
          "version": "2.10.0"
        }
      ],
      "search": {
        "status": "Optimal",
        "stopReason": "Exhausted",
        "score": {
          "pinCount": 1,
          "rankSum": 0
        },
        "statistics": {
          "statesEvaluated": 2,
          "validFound": 1,
          "maxStates": 20000
        }
      },
      "incompleteness": [],
      "conflicts": [],
      "diagnostics": [
        {
          "severity": "Info",
          "code": "PinAdded",
          "message": "Добавлен дополнительный pin: C 2.10.0 — естественная версия пакета не удовлетворяет условному ограничению.",
          "package": "C",
          "version": "2.10.0",
          "source": "nuget.org",
          "targetFramework": "net8.0",
          "detail": null,
          "metadataReason": null,
          "availability": null,
          "constraints": [
            {
              "id": "C",
              "range": "[2.10.0, )",
              "from": "requirements",
              "section": "constraints",
              "parent": null
            }
          ]
        }
      ],
      "nuGetValidation": "NotRun",
      "settings": {}
    }
    """;

    [Fact]
    public void T17_Latest_report_is_rendered_byte_for_byte_like_the_sample()
    {
        var json = Render(SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest)));

        Assert.Equal(Sample, json);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
    }

    [Fact]
    public void T17_The_report_is_saved_for_reading()
    {
        // Критерий готовности задачи: отчёт, сохранённый тестом во временный каталог, читается глазами. Файл
        // остаётся после прогона; пишется атомарно, как это будет делать CLI, — а каталог назначения, как и в CLI,
        // создаёт вызывающий код.
        var json = Render(SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest)));
        Directory.CreateDirectory(SampleDirectory);
        var path = Path.Combine(SampleDirectory, "t17-latest.json");

        PropsWriter.WriteAtomically(path, json);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(Encoding.UTF8.GetBytes(json), bytes);
        Assert.Equal((byte)'{', bytes[0]);
        Assert.StartsWith("{\n", json, StringComparison.Ordinal);
        Assert.EndsWith("}", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
    }

    // ---- T18: повторный запуск с теми же требованиями, политикой и snapshot — та же строка ----

    [Fact]
    public void T18_The_same_input_gives_the_same_string_whatever_the_order_of_settings()
    {
        var run = SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));
        IReadOnlyList<KeyValuePair<string, string>> settings = [Setting("strategy", "latest"), Setting("maxStates", "20000")];

        Assert.Equal(Render(run), Render(run));
        Assert.Equal(Render(run, settings), Render(run, settings));
        Assert.Equal(Render(run, settings), Render(run, [Setting("maxStates", "20000"), Setting("strategy", "latest")]));
        Assert.NotEqual(Render(run, settings), Render(run, [Setting("strategy", "minimal"), Setting("maxStates", "20000")]));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public void T18_Rendering_does_not_depend_on_the_current_culture(string cultureName)
    {
        // В турецкой культуре «i» и «I» — не пара «строчная/прописная», в немецкой «ß» сортируется как «ss».
        var run = SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));
        IReadOnlyList<KeyValuePair<string, string>> settings = [Setting("strategy", "latest"), Setting("timeLimit", "00:05:00")];
        var expected = Render(run, settings);
        var previous = CultureInfo.CurrentCulture;
        string json;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            json = Render(run, settings);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Equal(expected, json);
    }

    [Fact]
    public void T18_Another_snapshot_id_gives_another_report_and_nothing_else_changes()
    {
        var requirements = ExampleOfSection7(OptimizationStrategy.Latest);
        var fromFixture = SearchOn(T17Fixture, requirements);
        var built = SearchFixtureScenarios.T17().WithSnapshotId("t17-another").Build();
        var fromBuilder = ReportWriter.Render(new ReportInput(Search(built, requirements), built, NoSettings, Net8));

        Assert.Equal(fromFixture.Result, Search(built, requirements));
        Assert.NotEqual(Render(fromFixture), fromBuilder);
        Assert.Equal(
            Render(fromFixture).Replace("\"snapshotId\": \"t17-strategies\"", "\"snapshotId\": \"t17-another\"", StringComparison.Ordinal),
            fromBuilder);
    }

    // ---- T19: отчёт без решения и с оговоркой — та же форма, проверка NuGet всегда NotRun ----

    [Theory]
    [InlineData("optimal", "Optimal")]
    [InlineData("feasible", "Feasible")]
    [InlineData("unsatisfiable", "Unsatisfiable")]
    [InlineData("incomplete", "IncompleteMetadata")]
    [InlineData("limit", "SearchLimitReached")]
    public void T19_The_report_keeps_its_shape_in_every_status_and_the_nuget_validation_is_never_run(string scenario, string status)
    {
        var run = Scenario(scenario);
        var report = Parse(Render(run));

        Assert.Equal(Sections, Keys(report));
        Assert.Equal(status, (string)report["search"]!["status"]!);
        Assert.Equal("NotRun", (string)report["nuGetValidation"]!);

        if (run.Result.Status.HasSolution())
        {
            Assert.NotEmpty(report["roots"]!.AsArray());
            Assert.NotEmpty(report["graph"]!.AsArray());
            Assert.NotNull(report["search"]!["score"]);
            AssertJson("[]", report["conflicts"]);
            return;
        }

        // Без решения каталог, граф и проверки пусты, оценки нет; конфликты, неполнота и статусы constraints — по статусу.
        AssertJson("[]", report["roots"]);
        AssertJson("[]", report["pins"]);
        AssertJson("[]", report["graph"]);
        AssertJson("[]", report["availability"]);
        Assert.Null(report["search"]!["score"]);
        switch (status)
        {
            // Доказанная невозможность: конфликты доказаны, неполноты нет; ограничения, которые конфликты называют
            // нарушенными, — со статусом conflict.
            case "Unsatisfiable":
                Assert.NotEmpty(report["conflicts"]!.AsArray());
                AssertJson("[]", report["incompleteness"]);
                Assert.Equal(["conflict"], Texts(report["constraints"]!, "status"));
                break;

            // Неполнота: недостающее названо, и никакой конфликт не утверждает невозможность.
            case "IncompleteMetadata":
                Assert.NotEmpty(report["incompleteness"]!.AsArray());
                AssertJson("[]", report["constraints"]);
                Assert.DoesNotContain(
                    report["conflicts"]!.AsArray(),
                    entry => ((string)entry!["message"]!).Contains("Разрешение невозможно", StringComparison.Ordinal));
                break;

            // Остановка по пределу: для неисследованного пространства ничего не доказано.
            default:
                AssertJson("[]", report["conflicts"]);
                AssertJson("[]", report["constraints"]);
                break;
        }
    }

    private static (SearchResult Result, InMemorySnapshot Snapshot) Scenario(string scenario)
    {
        switch (scenario)
        {
            // T19, root N: единственная версия V не подтверждена — решения нет, и это неполнота.
            case "incomplete":
                return SearchOn(T19Fixture, TestRequirements.Roots(("N", "*")));
            // T19, root R: 2.0.0 не проверена, выбрана 1.0.0 — решение с оговоркой.
            case "feasible":
                return SearchOn(T19Fixture, TestRequirements.Roots(("R", "*")));
            // T17 (latest): первое состояние (A 5.0.0, B 4.0.0) без pin недопустимо, pin требует второго состояния.
            case "limit":
                return SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest), new SearchOptions(maxStates: 1));
            case "optimal":
                return SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));
            // T08 без альтернативной версии родителя: решения нет, и это доказано.
            case "unsatisfiable":
                var snapshot = SearchFixtureScenarios.T08(withAlternative: false).Build();
                return (Search(snapshot, Exactly210("*")), snapshot);
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Неизвестный сценарий.");
        }
    }

    [Fact]
    public void T19_Incompleteness_names_the_unconfirmed_access()
    {
        // ТЗ §12: при неполноте сообщить недостающие ID, версии, feeds и причины неподтверждённого доступа.
        var report = Parse(Render(SearchOn(T19Fixture, TestRequirements.Roots(("N", "*")))));
        var item = Assert.Single(report["incompleteness"]!.AsArray(), static entry => (string)entry!["kind"]! == "AvailabilityUnknown");

        Assert.Equal(["kind", "collectable", "blocksProof", "diagnostic"], Keys(item!));
        Assert.True((bool)item!["collectable"]!);
        Assert.True((bool)item!["blocksProof"]!);
        var diagnostic = item!["diagnostic"]!;
        Assert.Equal("AvailabilityUnknown", (string)diagnostic["code"]!);
        Assert.Equal("V", (string)diagnostic["package"]!);
        Assert.Equal("1.0.0", (string)diagnostic["version"]!);
        AssertJson("""
            { "status": "Unknown", "reason": "TemporaryFailure", "httpStatus": 429, "attempts": 3, "checkedAt": "2026-01-01T10:00:00+00:00" }
            """, diagnostic["availability"]);
    }

    // ---- Исключения: причина исключения версии и результат её проверки ----

    [Fact]
    public void An_excluded_version_carries_its_availability_and_the_reason_of_exclusion()
    {
        // У root A версия 2.0.0 подтверждённо недоступна (404) — выбрана 1.0.0, а 2.0.0 названа исключённой.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", package => package.Version("1.0.0").Version("2.0.0", version => version.Unavailable(404)))
            .Build();
        var result = Search(snapshot, TestRequirements.Roots(("A", "*")));
        var report = Parse(ReportWriter.Render(new ReportInput(result, snapshot, NoSettings, Net8)));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal(["1.0.0", "2.0.0"], Texts(report["availability"]!, "version"));
        var excluded = report["availability"]![1]!;
        Assert.Equal(
            ["source", "id", "version", "status", "reason", "httpStatus", "attempts", "checkedAt", "exclusion", "message"],
            Keys(excluded));
        Assert.Equal("nuget.org", (string)excluded["source"]!);
        Assert.Equal("A", (string)excluded["id"]!);
        Assert.Equal("Unavailable", (string)excluded["status"]!);
        Assert.Equal("NotFound", (string)excluded["reason"]!);
        Assert.Equal(404, (int)excluded["httpStatus"]!);
        Assert.Equal(1, (int)excluded["attempts"]!);
        Assert.Equal("2026-01-01T10:00:00+00:00", (string)excluded["checkedAt"]!);
        Assert.Equal("VersionUnavailable", (string)excluded["exclusion"]!);
        Assert.Contains("подтверждённо недоступна", (string)excluded["message"]!, StringComparison.Ordinal);
    }

    // ---- T35: два закрытых feeds и публичный, одна пара username/password — секретов в отчёте нет ----

    [Fact]
    public async Task T35_Canaries_and_addresses_with_credentials_appear_in_no_report()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();

        // Сбор с неудачами, чтобы в отчёте были тексты состояний источников, неудач и диагностики: 403 на service
        // index закрытого feed, 401 на содержимом, исчерпанные повторы на публичном.
        feed.OnGet(feed.ServiceIndexUrl("feed-b"), FakeResponse.Status(403));
        feed.OnGet(feed.ContentUrl("feed-a", "A", "1.0.0"), FakeResponse.Status(401));
        feed.OnGet(feed.ContentUrl("nuget.org", "C", "1.0.0"), FakeResponse.Status(503));
        var sources = feed.SourceConfigs.Select(static source => source with { Authenticated = source.Name != FixtureDefaults.NuGetOrg }).ToArray();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, sources, credentials: CollectorTest.Credentials(), accessContext: CollectorScenario.Alice);
        var requirements = TestRequirements.Roots(("A", "[1.0.0]"), ("C", "[1.0.0]")).Build();
        var collect = await CollectorScenario.Collect(requirements, options);
        var json = ReportWriter.Render(new ReportInput(collect.Result, CollectorScenario.Open(directory.CacheRoot, options), [Setting("strategy", "minimal")], requirements.TargetFramework));

        Assert.NotEqual(SearchStatus.Optimal, collect.Result.Status);
        Assert.NotEmpty(collect.Result.Incompleteness);
        CollectorTest.AssertNoSecrets(json);

        // Источники — по именам и с состоянием; идентификатор контекста доступа отчёт не печатает.
        var report = Parse(json);
        Assert.Equal(["feed-a", "feed-b", "nuget.org"], Texts(report["cache"]!["sources"]!, "name"));
        Assert.Equal("Unavailable", (string)report["cache"]!["sources"]![1]!["state"]!);
        Assert.Equal("SourceAccessDenied", (string)report["cache"]!["sources"]![1]!["reason"]!);
        Assert.DoesNotContain(CollectorScenario.Alice.Id, json, StringComparison.Ordinal);

        // Адрес встречается только внутри безопасных деталей неудач — и всегда без userinfo.
        Assert.Contains(Strings(report), static text => text.Contains("://", StringComparison.Ordinal));
        Assert.All(Strings(report).Where(static text => text.Contains("://", StringComparison.Ordinal)), static text => Assert.DoesNotContain("@", text, StringComparison.Ordinal));
    }

    // A (feed-a) → B (feed-b); C — публичный nuget.org; корни A и C. Оба закрытых feed требуют заголовок.
    private static FakeV3Feed ClosedFeeds()
    {
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("feed-a", "https://feed-a.example/v3/index.json")
            .Source("feed-b", "https://feed-b.example/v3/index.json")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", package => package.From("feed-a", block => block.Version("1.0.0", version => version.DependsOn("B", "[1.0.0,)"))))
            .Package("B", package => package.From("feed-b", block => block.Version("1.0.0")))
            .Package("C", package => package.From(FixtureDefaults.NuGetOrg, block => block.Version("1.0.0")))
            .BuildRepository());
        feed.RequireAuthentication("feed-a");
        feed.RequireAuthentication("feed-b");
        return feed;
    }

    // ---- Аргументы ----

    [Fact]
    public void A_null_argument_is_an_error()
    {
        var run = SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));

        Assert.Throws<ArgumentNullException>(() => ReportWriter.Render(null!));
        Assert.Throws<ArgumentNullException>(() => new ReportInput(null!, run.Snapshot, NoSettings, Net8));
        Assert.Throws<ArgumentNullException>(() => new ReportInput(run.Result, null!, NoSettings, Net8));
        Assert.Throws<ArgumentNullException>(() => new ReportInput(run.Result, run.Snapshot, null!, Net8));
        Assert.Throws<ArgumentNullException>(() => new ReportInput(run.Result, run.Snapshot, NoSettings, null!));
    }

    [Fact]
    public void An_invalid_target_framework_or_settings_are_errors()
    {
        var run = SearchOn(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));

        Assert.Throws<ArgumentException>(() => new ReportInput(run.Result, run.Snapshot, NoSettings, NuGetFramework.AnyFramework));
        Assert.Throws<ArgumentException>(() => new ReportInput(run.Result, run.Snapshot, [Setting(" ", "1")], Net8));
        Assert.Throws<ArgumentException>(() => new ReportInput(run.Result, run.Snapshot, [Setting("a", null!)], Net8));
        Assert.Throws<ArgumentException>(() => new ReportInput(run.Result, run.Snapshot, [Setting("a", "1"), Setting("a", "2")], Net8));
    }
}
