using System.Globalization;
using NuGetResolver.Collector;
using NuGetResolver.Commands;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Collector;
using Xunit;

namespace NuGetResolver.Tests.Commands;

/// <summary>
/// Разбор командной строки (задача 7): строгий — неизвестная опция, повтор, опция не своего режима и невалидное
/// значение дают ошибку использования (код 5), значения по умолчанию взяты из констант библиотеки, сообщения об
/// ошибке никогда не повторяют адрес источника, учётные данные и идентификатор контекста доступа.
/// </summary>
public sealed class CommandLineParserTests
{
    private const string File = "requirements.json";

    private static readonly Func<string, string?> NoEnvironment = static _ => null;

    private static string[] Arguments(string arguments) => arguments.Split(' ');

    private static CommandLineInvocation Ok(params string[] args) =>
        Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(args, NoEnvironment));

    private static CommandLineError Error(params string[] args) =>
        Assert.IsType<CommandLineError>(CommandLineParser.Parse(args, NoEnvironment));

    private static CommandLineError Error(Func<string, string?> environment, params string[] args) =>
        Assert.IsType<CommandLineError>(CommandLineParser.Parse(args, environment));

    private static Func<string, string?> Environment(params (string Name, string? Value)[] variables)
    {
        var table = variables.ToDictionary(static item => item.Name, static item => item.Value, StringComparer.Ordinal);
        return name => table.TryGetValue(name, out var value) ? value : null;
    }

    // ---- Команда и позиционный аргумент ----

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    [InlineData("collect --help")]
    [InlineData("collect requirements.json -h")]
    [InlineData("resolve requirements.json --offline --help")]
    [InlineData("cache --help")]
    [InlineData("cache -h")]
    [InlineData("cache verify requirements.json -h")]
    public void Help_is_requested_by_three_spellings_anywhere(string arguments) =>
        Assert.IsType<CommandLineHelp>(CommandLineParser.Parse(Arguments(arguments), NoEnvironment));

    [Fact]
    public void No_arguments_is_a_usage_error_not_help()
    {
        var error = Assert.IsType<CommandLineError>(CommandLineParser.Parse([], NoEnvironment));

        Assert.Single(error.Errors);
        Assert.Contains("Команда не указана", error.Errors[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("--cache dir")]
    [InlineData("collect")]
    [InlineData("collect requirements.json --bogus")]
    [InlineData("collect requirements.json -x")]
    [InlineData("collect requirements.json --")]
    [InlineData("collect requirements.json another.json")]
    [InlineData("validate requirements.json")]
    [InlineData("cache")]
    [InlineData("cache foo")]
    [InlineData("cache verify --output x.props")]
    [InlineData("cache verify requirements.json another.json")]
    public void An_unknown_command_or_option_a_missing_or_repeated_file_is_a_usage_error(string arguments)
    {
        var error = Error(Arguments(arguments));

        Assert.NotEmpty(error.Errors);
        Assert.All(error.Errors, static message => Assert.DoesNotContain("\n", message, StringComparison.Ordinal));
    }

    [Fact]
    public void A_command_that_is_not_built_yet_names_its_task_so_the_user_is_not_lost() =>
        Assert.Contains(Error("validate", File).Errors, static message => message.Contains("задача 8", StringComparison.Ordinal));

    // ---- Формы опций ----

    [Fact]
    public void An_option_takes_its_value_after_a_space_or_an_equals_sign()
    {
        var spaced = Ok("collect", File, "--cache", "one/cache", "--max-attempts", "5");
        var equals = Ok("collect", "--cache=two/cache", "--max-attempts=5", File);

        Assert.Equal(Path.GetFullPath("one/cache"), spaced.Options.CachePath);
        Assert.Equal(Path.GetFullPath("two/cache"), equals.Options.CachePath);
        Assert.Equal(5, spaced.Options.MaxAttempts);
        Assert.Equal(5, equals.Options.MaxAttempts);
        Assert.Equal(spaced.Options.OutputPath, equals.Options.OutputPath);
        Assert.Equal(spaced.Options.Sources, equals.Options.Sources);
        Assert.Equal(spaced.Options.AvailabilityTtl, equals.Options.AvailabilityTtl);
    }

    [Fact]
    public void The_same_arguments_give_equal_options_once_the_list_instances_are_shared()
    {
        var first = Ok("collect", File, "--max-attempts", "5").Options;
        var second = Ok("collect", File, "--max-attempts=5").Options;

        // Список источников в record сравнивается по ссылке: равенство — при общем экземпляре списка.
        Assert.Equal(first with { Sources = second.Sources }, second);
        Assert.NotEqual(first with { Sources = second.Sources, MaxAttempts = 4 }, second);
    }

    [Fact]
    public void A_repeated_option_is_a_usage_error()
    {
        var error = Error("collect", File, "--cache", "one", "--cache", "two");

        Assert.Contains(error.Errors, static message => message.Contains("более одного раза", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("collect requirements.json --cache")]
    [InlineData("collect requirements.json --source")]
    [InlineData("collect requirements.json --access-context")]
    public void An_option_without_a_value_is_a_usage_error(string arguments)
    {
        var error = Error(Arguments(arguments));

        Assert.Contains(error.Errors, static message => message.Contains("требует значение", StringComparison.Ordinal));
    }

    [Fact]
    public void The_mode_flags_take_no_value()
    {
        var error = Error("resolve", File, "--offline=yes");

        Assert.Contains(error.Errors, static message => message.Contains("не принимает значение", StringComparison.Ordinal));
    }

    // ---- Значения по умолчанию ----

    [Fact]
    public void The_defaults_are_the_defaults_of_the_library_and_the_paths_of_the_task()
    {
        var options = Ok("collect", File).Options;

        Assert.Equal(Path.GetFullPath(Path.Combine(".nuget-resolver", "cache")), options.CachePath);
        Assert.Equal(Path.GetFullPath("Directory.Packages.props"), options.OutputPath);
        Assert.Null(options.ReportPath);
        Assert.Equal([SourceConfig.NuGetOrg], options.Sources);
        Assert.Null(options.Credentials);
        Assert.Equal(AccessContext.Anonymous, options.AccessContext);
        Assert.False(options.PasswordOnCommandLine);
        Assert.Equal(CollectorOptions.DefaultAvailabilityTtl, options.AvailabilityTtl);
        Assert.Equal(RetryPolicy.DefaultMaxAttempts, options.MaxAttempts);
        Assert.Equal(HttpClientTransport.DefaultRequestTimeout, options.RequestTimeout);
        Assert.Equal(CollectorOptions.DefaultMaxParallelism, options.Parallelism);
        Assert.Equal(CollectorOptions.DefaultOverallTimeout, options.OverallTimeout);
        Assert.Null(options.Strategy);
        Assert.Equal(SearchOptions.DefaultMaxStates, options.MaxStates);
        Assert.Equal(CliOptions.DefaultTimeLimit, options.TimeLimit);
        Assert.Equal(TimeSpan.FromSeconds(60), CliOptions.DefaultTimeLimit);
    }

    [Fact]
    public void Every_option_of_the_synopsis_reaches_the_options()
    {
        var options = Ok(
            "resolve", File, "--refresh", "--cache=cache", "--output=out.props", "--report=report.json",
            "--source", "internal=https://feeds.example.com/internal/v3/index.json", "--auth", "internal",
            "--username", "alice", "--password", "secret", "--access-context", "user:alice",
            "--availability-ttl", "12h", "--max-attempts", "5", "--request-timeout", "45s",
            "--parallelism", "8", "--overall-timeout", "20m",
            "--strategy", "latest", "--max-states", "500", "--time-limit", "90s").Options;

        Assert.Equal(Path.GetFullPath("cache"), options.CachePath);
        Assert.Equal(Path.GetFullPath("out.props"), options.OutputPath);
        Assert.Equal(Path.GetFullPath("report.json"), options.ReportPath);
        Assert.Equal([new SourceConfig("internal", new Uri("https://feeds.example.com/internal/v3/index.json"), Authenticated: true)], options.Sources);
        Assert.Equal(new Credentials("alice", "secret"), options.Credentials);
        Assert.Equal(AccessContext.Create("user:alice"), options.AccessContext);
        Assert.True(options.PasswordOnCommandLine);
        Assert.Equal(TimeSpan.FromHours(12), options.AvailabilityTtl);
        Assert.Equal(5, options.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(45), options.RequestTimeout);
        Assert.Equal(8, options.Parallelism);
        Assert.Equal(TimeSpan.FromMinutes(20), options.OverallTimeout);
        Assert.Equal(OptimizationStrategy.Latest, options.Strategy);
        Assert.Equal(500, options.MaxStates);
        Assert.Equal(TimeSpan.FromSeconds(90), options.TimeLimit);
    }

    // ---- Режимы и принадлежность опций ----

    [Fact]
    public void Resolve_without_a_mode_is_offline_and_the_command_is_told_to_hint()
    {
        var implicitOffline = Ok("resolve", File);
        var explicitOffline = Ok("resolve", File, "--offline");
        var refresh = Ok("resolve", File, "--refresh");

        Assert.Equal((ResolveMode.Offline, true), (implicitOffline.Mode!.Value, implicitOffline.ModeImplicit));
        Assert.Equal((ResolveMode.Offline, false), (explicitOffline.Mode!.Value, explicitOffline.ModeImplicit));
        Assert.Equal((ResolveMode.Refresh, false), (refresh.Mode!.Value, refresh.ModeImplicit));
        Assert.Null(Ok("collect", File).Mode);
    }

    [Theory]
    [InlineData("resolve requirements.json --offline --refresh")]
    [InlineData("collect requirements.json --offline")]
    [InlineData("cache verify requirements.json --offline")]
    [InlineData("cache verify --refresh")]
    public void The_modes_are_exclusive_and_belong_to_resolve(string arguments)
    {
        var error = Error(Arguments(arguments));

        Assert.Single(error.Errors);
    }

    [Theory]
    [InlineData("collect requirements.json --output x.props")]
    [InlineData("collect requirements.json --report x.json")]
    [InlineData("collect requirements.json --strategy latest")]
    [InlineData("collect requirements.json --max-states 5")]
    [InlineData("collect requirements.json --time-limit 5s")]
    [InlineData("resolve requirements.json --offline --source a=https://a.example/v3/index.json")]
    [InlineData("resolve requirements.json --offline --auth a")]
    [InlineData("resolve requirements.json --offline --username u")]
    [InlineData("resolve requirements.json --offline --password p")]
    [InlineData("resolve requirements.json --offline --max-attempts 3")]
    [InlineData("resolve requirements.json --offline --request-timeout 30s")]
    [InlineData("resolve requirements.json --offline --parallelism 4")]
    [InlineData("resolve requirements.json --offline --overall-timeout 10m")]
    [InlineData("cache verify --output x.props")]
    [InlineData("cache verify requirements.json --report x.json")]
    [InlineData("cache verify --source a=https://a.example/v3/index.json")]
    [InlineData("cache verify --auth a")]
    [InlineData("cache verify --username u")]
    [InlineData("cache verify --password p")]
    [InlineData("cache verify --max-attempts 3")]
    [InlineData("cache verify --request-timeout 30s")]
    [InlineData("cache verify --parallelism 4")]
    [InlineData("cache verify --overall-timeout 10m")]
    public void An_option_of_the_other_mode_is_a_usage_error_not_a_silently_ignored_one(string arguments)
    {
        var error = Error(Arguments(arguments));

        Assert.Contains(error.Errors, static message => message.Contains("действует только", StringComparison.Ordinal));
    }

    [Fact]
    public void The_option_errors_name_where_the_option_does_apply()
    {
        Assert.Contains(Error("collect", File, "--strategy", "latest").Errors, static message => message.Contains("только в resolve и cache verify", StringComparison.Ordinal));
        Assert.Contains(Error("cache", "verify", "--output", "x.props").Errors, static message => message.Contains("только в resolve.", StringComparison.Ordinal));
        Assert.Contains(Error("cache", "verify", "--source", "a=https://a.example").Errors, static message => message.Contains("только в collect и resolve --refresh", StringComparison.Ordinal));
    }

    // ---- cache verify: подкоманда, необязательный файл, общие опции и опции поиска ----

    [Fact]
    public void Cache_verify_needs_its_verb_and_takes_the_requirements_file_optionally()
    {
        var inspect = Ok("cache", "verify");
        var withFile = Ok("cache", "verify", "dir/requirements.json", "--cache", "cache", "--access-context", "user:alice", "--availability-ttl", "1h", "--strategy", "latest", "--max-states", "500", "--time-limit", "90s");

        Assert.Equal(CliCommand.Cache, inspect.Command);
        Assert.Null(inspect.RequirementsPath);
        Assert.Null(inspect.Mode);
        Assert.False(inspect.ModeImplicit);

        Assert.Equal(CliCommand.Cache, withFile.Command);
        Assert.Equal(Path.GetFullPath("dir/requirements.json"), withFile.RequirementsPath);
        Assert.Equal(Path.GetFullPath("cache"), withFile.Options.CachePath);
        Assert.Equal(AccessContext.Create("user:alice"), withFile.Options.AccessContext);
        Assert.Equal(TimeSpan.FromHours(1), withFile.Options.AvailabilityTtl);
        Assert.Equal(OptimizationStrategy.Latest, withFile.Options.Strategy);
        Assert.Equal(500, withFile.Options.MaxStates);
        Assert.Equal(TimeSpan.FromSeconds(90), withFile.Options.TimeLimit);
    }

    [Theory]
    [InlineData("cache", "Не указана подкоманда cache")]
    [InlineData("cache bogus", "Неизвестная подкоманда «bogus»")]
    [InlineData("cache verify one.json two.json", "Лишний аргумент")]
    public void Cache_without_verify_or_with_an_extra_positional_argument_is_a_usage_error(string arguments, string expected)
    {
        var error = Error(Arguments(arguments));

        Assert.Contains(error.Errors, message => message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Cache_verify_reads_the_access_context_but_never_the_credentials()
    {
        var environment = Environment(
            (CommandLineParser.UsernameVariable, "u"),
            (CommandLineParser.PasswordVariable, "p"),
            (CommandLineParser.AccessContextVariable, "user:alice"));

        var options = Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["cache", "verify"], environment)).Options;

        Assert.Null(options.Credentials);
        Assert.Equal(AccessContext.Create("user:alice"), options.AccessContext);
        Assert.Equal(AccessContext.Anonymous, Ok("cache", "verify").Options.AccessContext);
    }

    [Fact]
    public void The_shared_options_apply_everywhere_and_the_network_options_to_collect_and_refresh()
    {
        var offline = Ok("resolve", File, "--offline", "--cache", "cache", "--access-context", "user:alice", "--availability-ttl", "1h").Options;
        var refresh = Ok("resolve", File, "--refresh", "--source", "a=https://a.example/v3/index.json", "--auth", "a", "--max-attempts", "2").Options;

        Assert.Equal(AccessContext.Create("user:alice"), offline.AccessContext);
        Assert.Equal(TimeSpan.FromHours(1), offline.AvailabilityTtl);
        Assert.Equal([new SourceConfig("a", new Uri("https://a.example/v3/index.json"), Authenticated: true)], refresh.Sources);
        Assert.Equal(2, refresh.MaxAttempts);
    }

    // ---- Время и числа ----

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("10m", 600)]
    [InlineData("24h", 86400)]
    [InlineData("1.5h", 5400)]
    [InlineData("0.5s", 0.5)]
    [InlineData("007s", 7)]
    [InlineData("00.250s", 0.25)]
    public void A_duration_is_a_number_with_the_unit_s_m_or_h(string text, double seconds)
    {
        Assert.True(CommandLineParser.TryParseDuration(text, out var duration), text);
        Assert.Equal(TimeSpan.FromSeconds(seconds), duration);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("s")]
    [InlineData("1x")]
    [InlineData("3S")]
    [InlineData("3H")]
    [InlineData("-3s")]
    [InlineData("+3s")]
    [InlineData("1h30m")]
    [InlineData("1..5h")]
    [InlineData("1.5.2h")]
    [InlineData(".5h")]
    [InlineData("1.")]
    [InlineData("1.h")]
    [InlineData("h1")]
    [InlineData("1 h")]
    [InlineData(" 30s")]
    [InlineData("30s ")]
    [InlineData("0s")]
    [InlineData("0.00000001s")]
    [InlineData("1e3s")]
    [InlineData("1,5h")]
    [InlineData("１h")]
    [InlineData("999999999999h")]
    [InlineData("922337203686s")]
    [InlineData("1d")]
    public void Anything_else_is_not_a_duration(string? text) =>
        Assert.False(CommandLineParser.TryParseDuration(text, out _), text ?? "null");

    [Fact]
    public void The_edges_of_the_duration_range_are_exact()
    {
        Assert.True(CommandLineParser.TryParseDuration("922337203685s", out var largest));
        Assert.Equal(TimeSpan.FromTicks(9223372036850000000), largest);
        Assert.True(CommandLineParser.TryParseDuration("256204778h", out var hours));
        Assert.Equal(TimeSpan.FromHours(256204778), hours);
        Assert.False(CommandLineParser.TryParseDuration("922337203686s", out _));
        Assert.False(CommandLineParser.TryParseDuration("256204779h", out _));
    }

    [Fact]
    public void A_duration_is_independent_of_the_current_culture()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            Assert.True(CommandLineParser.TryParseDuration("1.5h", out var duration));
            Assert.Equal(TimeSpan.FromMinutes(90), duration);
            Assert.Equal("1.5s", CommandLineParser.FormatDuration(TimeSpan.FromMilliseconds(1500)));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData("24h", 24, 0, 0)]
    [InlineData("10m", 0, 10, 0)]
    [InlineData("30s", 0, 0, 30)]
    [InlineData("90s", 0, 0, 90)]
    [InlineData("90m", 1, 30, 0)]
    [InlineData("0.5s", 0, 0, 0, 500)]
    [InlineData("1.5s", 0, 0, 1, 500)]
    public void A_duration_prints_in_the_form_the_options_accept(string text, int hours, int minutes, int seconds, int milliseconds = 0)
    {
        var value = new TimeSpan(0, hours, minutes, seconds, milliseconds);

        Assert.Equal(text, CommandLineParser.FormatDuration(value));
        Assert.True(CommandLineParser.TryParseDuration(CommandLineParser.FormatDuration(value), out var parsed), text);
        Assert.Equal(value, parsed);
    }

    [Fact]
    public void Time_options_reach_the_options_as_durations()
    {
        var options = Ok(
            "resolve", File, "--refresh", "--availability-ttl", "6h", "--request-timeout", "45s",
            "--overall-timeout", "2m", "--time-limit", "90s").Options;

        Assert.Equal(TimeSpan.FromHours(6), options.AvailabilityTtl);
        Assert.Equal(TimeSpan.FromSeconds(45), options.RequestTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), options.OverallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(90), options.TimeLimit);
    }

    [Theory]
    [InlineData("collect", "--availability-ttl", "5")]
    [InlineData("collect", "--request-timeout", "0s")]
    [InlineData("collect", "--request-timeout", "-1s")]
    [InlineData("collect", "--overall-timeout", "1h30m")]
    [InlineData("resolve", "--time-limit", "60")]
    [InlineData("resolve", "--time-limit", "0s")]
    [InlineData("resolve", "--max-states", "0")]
    [InlineData("resolve", "--max-states", "-1")]
    [InlineData("resolve", "--max-states", "1.5")]
    [InlineData("resolve", "--max-states", "abc")]
    [InlineData("resolve", "--max-states", "+3")]
    [InlineData("resolve", "--max-states", "99999999999")]
    [InlineData("collect", "--max-attempts", "0")]
    [InlineData("collect", "--parallelism", "0")]
    public void An_invalid_time_or_number_is_a_usage_error_naming_the_option_and_the_value(string command, string option, string value)
    {
        var error = Error(command, File, option, value);

        var message = Assert.Single(error.Errors);
        Assert.Contains(option, message, StringComparison.Ordinal);
        Assert.Contains("«" + value + "»", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(" 3")]
    [InlineData("3 ")]
    public void A_number_with_surrounding_spaces_is_a_usage_error(string value)
    {
        var error = Error("resolve", File, "--max-states", value);

        Assert.Single(error.Errors);
    }

    [Fact]
    public void A_number_option_accepts_the_value()
    {
        var options = Ok("collect", File, "--max-attempts", "7", "--parallelism", "16").Options;

        Assert.Equal(7, options.MaxAttempts);
        Assert.Equal(16, options.Parallelism);
    }

    // ---- Источники ----

    [Fact]
    public void Sources_keep_their_order_and_auth_marks_them_case_insensitively()
    {
        var options = Ok(
            "collect", File,
            "--source", "zeta=https://z.example/v3/index.json",
            "--source", "Alpha=https://a.example/v3/index.json",
            "--auth", "ALPHA").Options;

        Assert.Equal(
            [
                new SourceConfig("zeta", new Uri("https://z.example/v3/index.json"), Authenticated: false),
                new SourceConfig("Alpha", new Uri("https://a.example/v3/index.json"), Authenticated: true),
            ],
            options.Sources);
    }

    [Theory]
    [InlineData("--source", "no-equals-sign")]
    [InlineData("--source", "=https://a.example/v3/index.json")]
    [InlineData("--source", "a=")]
    [InlineData("--source", " a=https://a.example/v3/index.json")]
    [InlineData("--source", "a =https://a.example/v3/index.json")]
    [InlineData("--source", "a=feeds.example.com/v3/index.json")]
    [InlineData("--source", "a=ftp://a.example/v3/index.json")]
    [InlineData("--source", "a=https://user:secret@a.example/v3/index.json")]
    [InlineData("--source", "a=https://a.example/v3/index.json?token=abc")]
    [InlineData("--source", "a=https://a.example/v3/index.json#fragment")]
    [InlineData("--auth", "nobody")]
    public void An_invalid_source_or_auth_is_a_usage_error(string option, string value)
    {
        var error = Error("collect", File, option, value);

        Assert.Single(error.Errors);
    }

    [Fact]
    public void A_source_error_never_repeats_the_url()
    {
        var error = Error("collect", File, "--source", "a=https://user:secret@a.example/v3/index.json?token=abc");

        var message = Assert.Single(error.Errors);
        Assert.Contains("«a»", message, StringComparison.Ordinal);
        Assert.DoesNotContain("a.example", message, StringComparison.Ordinal);
        Assert.DoesNotContain("user:secret", message, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_sources_on_one_cache_key_are_a_usage_error()
    {
        var repeated = Error("collect", File, "--source", "a=https://a.example/v3/index.json", "--source", "a=https://b.example/v3/index.json");
        var otherCase = Error("collect", File, "--source", "feed=https://a.example/v3/index.json", "--source", "FEED=https://b.example/v3/index.json");

        Assert.Contains(repeated.Errors, static message => message.Contains("более одного раза", StringComparison.Ordinal));
        Assert.Contains(otherCase.Errors, static message => message.Contains("только регистром", StringComparison.Ordinal));
    }

    [Fact]
    public void An_authenticated_http_source_with_credentials_is_a_usage_error()
    {
        var error = Error("collect", File, "--source", "a=http://a.example/v3/index.json", "--auth", "a", "--username", "u", "--password", "p", "--access-context", "ctx");

        Assert.Contains(error.Errors, static message => message.Contains("должен использовать https", StringComparison.Ordinal));
        Ok("collect", File, "--source", "a=http://a.example/v3/index.json", "--auth", "a");
    }

    // ---- Учётные данные и контекст доступа ----

    [Fact]
    public void Credentials_come_from_the_options_or_the_environment_and_an_option_wins_per_value()
    {
        var environment = Environment(
            (CommandLineParser.UsernameVariable, "env-user"),
            (CommandLineParser.PasswordVariable, "env-password"),
            (CommandLineParser.AccessContextVariable, "env-context"));

        var fromEnvironment = Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["collect", File], environment));
        var fromOptions = Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["collect", File, "--username", "cli-user", "--password", "cli-password", "--access-context", "cli-context"], environment));
        var mixed = Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["collect", File, "--username", "cli-user"], environment));

        Assert.Equal(new Credentials("env-user", "env-password"), fromEnvironment.Options.Credentials);
        Assert.Equal(AccessContext.Create("env-context"), fromEnvironment.Options.AccessContext);
        Assert.False(fromEnvironment.Options.PasswordOnCommandLine);
        Assert.Equal(new Credentials("cli-user", "cli-password"), fromOptions.Options.Credentials);
        Assert.Equal(AccessContext.Create("cli-context"), fromOptions.Options.AccessContext);
        Assert.True(fromOptions.Options.PasswordOnCommandLine);
        Assert.Equal(new Credentials("cli-user", "env-password"), mixed.Options.Credentials);
        Assert.Equal(AccessContext.Create("env-context"), mixed.Options.AccessContext);
        Assert.False(mixed.Options.PasswordOnCommandLine);
    }

    [Theory]
    [InlineData("collect requirements.json --username u")]
    [InlineData("collect requirements.json --password p")]
    [InlineData("resolve requirements.json --refresh --password p")]
    public void Half_a_pair_is_a_usage_error(string arguments)
    {
        var error = Error(Arguments(arguments));

        Assert.Contains(error.Errors, static message => message.Contains("и username, и password", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pair_from_two_sources_is_complete_and_a_half_pair_from_the_environment_is_still_half()
    {
        var onlyPasswordInEnvironment = Environment((CommandLineParser.PasswordVariable, "p"));

        Assert.Contains(Error(onlyPasswordInEnvironment, "collect", File).Errors, static message => message.Contains("и username, и password", StringComparison.Ordinal));
        Assert.Equal(
            new Credentials("u", "p"),
            Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["collect", File, "--username", "u", "--access-context", "ctx"], onlyPasswordInEnvironment)).Options.Credentials);
    }

    [Fact]
    public void Credentials_in_a_networked_command_need_an_explicit_access_context()
    {
        var error = Error("collect", File, "--username", "u", "--password", "p");

        var message = Assert.Single(error.Errors);
        Assert.Contains("--access-context", message, StringComparison.Ordinal);
        Assert.Contains(CommandLineParser.AccessContextVariable, message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_access_context_without_credentials_is_a_usage_error_in_a_networked_command_only()
    {
        var networked = Error("collect", File, "--access-context", "user:alice");

        Assert.Contains(networked.Errors, static message => message.Contains("anonymous", StringComparison.Ordinal));
        Assert.Equal(AccessContext.Create("user:alice"), Ok("resolve", File, "--offline", "--access-context", "user:alice").Options.AccessContext);
    }

    [Fact]
    public void Offline_resolve_reads_the_access_context_but_never_the_credentials()
    {
        var environment = Environment(
            (CommandLineParser.UsernameVariable, "u"),
            (CommandLineParser.PasswordVariable, "p"),
            (CommandLineParser.AccessContextVariable, "user:alice"));

        var offline = Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["resolve", File, "--offline"], environment)).Options;
        var refresh = Assert.IsType<CommandLineInvocation>(CommandLineParser.Parse(["resolve", File, "--refresh"], environment)).Options;

        Assert.Null(offline.Credentials);
        Assert.Equal(AccessContext.Create("user:alice"), offline.AccessContext);
        Assert.Equal(new Credentials("u", "p"), refresh.Credentials);
        Assert.Equal(AccessContext.Anonymous, Ok("resolve", File, "--offline").Options.AccessContext);
    }

    [Fact]
    public void An_access_context_that_contains_the_password_is_a_usage_error_and_the_message_hides_it()
    {
        var error = Error("collect", File, "--username", "u", "--password", "s3cret", "--access-context", "user:s3cret");

        Assert.Contains(error.Errors, static message => message.Contains("не должен содержать пароль", StringComparison.Ordinal));
        Assert.DoesNotContain(error.Errors, static message => message.Contains("s3cret", StringComparison.Ordinal));
        Ok("collect", File, "--username", "alice", "--password", "s3cret", "--access-context", "user:alice");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a b")]
    public void An_invalid_access_context_is_a_usage_error_without_repeating_it(string value)
    {
        var error = Error("resolve", File, "--offline", "--access-context", value);

        var message = Assert.Single(error.Errors);
        Assert.Contains("Идентификатор контекста доступа", message, StringComparison.Ordinal);
        Assert.DoesNotContain("получено", message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_anonymous_access_context_is_refused_with_credentials()
    {
        var error = Error("collect", File, "--username", "u", "--password", "p", "--access-context", "anonymous");

        Assert.Contains(error.Errors, static message => message.Contains("«anonymous»", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a:b")]
    public void A_username_the_library_refuses_is_a_usage_error_with_its_safe_message(string username)
    {
        var error = Error("collect", File, "--username", username, "--password", "p", "--access-context", "ctx");

        Assert.Single(error.Errors);
    }

    [Fact]
    public void The_record_of_the_options_never_prints_the_pair()
    {
        var record = Ok("collect", File, "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword, "--access-context", "user:alice").ToString();

        CollectorTest.AssertNoSecrets(record);
    }

    // ---- Стратегия и пути ----

    [Theory]
    [InlineData("minimal", OptimizationStrategy.Minimal)]
    [InlineData("latest", OptimizationStrategy.Latest)]
    public void The_strategy_is_overridden(string text, OptimizationStrategy expected) =>
        Assert.Equal(expected, Ok("resolve", File, "--strategy", text).Options.Strategy);

    [Theory]
    [InlineData("Latest")]
    [InlineData("MINIMAL")]
    [InlineData("newest")]
    [InlineData("")]
    public void An_unknown_strategy_is_a_usage_error(string text)
    {
        var error = Error("resolve", File, "--strategy", text);

        Assert.Contains(error.Errors, message => message.Contains("--strategy", StringComparison.Ordinal) && message.Contains("«" + text + "»", StringComparison.Ordinal));
    }

    [Fact]
    public void Relative_paths_are_resolved_from_the_current_directory()
    {
        var options = Ok("resolve", File, "--cache", "data/cache", "--output", "out/Directory.Packages.props", "--report", "out/report.json").Options;

        Assert.Equal(Path.GetFullPath("data/cache"), options.CachePath);
        Assert.Equal(Path.GetFullPath("out/Directory.Packages.props"), options.OutputPath);
        Assert.Equal(Path.GetFullPath("out/report.json"), options.ReportPath);
    }

    [Theory]
    [InlineData("--cache", "")]
    [InlineData("--cache", " ")]
    [InlineData("--output", "")]
    [InlineData("--report", " ")]
    public void An_empty_path_is_a_usage_error(string option, string value)
    {
        var error = Error("resolve", File, option, value);

        Assert.Contains(error.Errors, message => message.Contains(option, StringComparison.Ordinal) && message.Contains("не должно быть пустым", StringComparison.Ordinal));
    }

    [Fact]
    public void The_invocation_carries_the_full_path_of_the_requirements_file()
    {
        var invocation = Ok("resolve", "dir/requirements.json");

        Assert.Equal(Path.GetFullPath("dir/requirements.json"), invocation.RequirementsPath);
        Assert.Equal(CliCommand.Resolve, invocation.Command);
        Assert.Equal(CliCommand.Collect, Ok("collect", File).Command);
        Assert.Equal(CliCommand.Cache, Ok("cache", "verify").Command);
    }

    // ---- Справка ----

    [Fact]
    public void The_usage_names_every_command_option_status_and_variable()
    {
        foreach (var option in new[] { "collect", "resolve", "cache verify", "--offline", "--refresh", "--cache", "--source", "--auth", "--username", "--password", "--access-context", "--availability-ttl", "--max-attempts", "--request-timeout", "--parallelism", "--overall-timeout", "--output", "--report", "--strategy", "--max-states", "--time-limit", "--help" })
        {
            Assert.Contains(option, CommandLineParser.Usage, StringComparison.Ordinal);
        }

        foreach (var status in new[] { "Optimal", "Feasible", "Unsatisfiable", "IncompleteMetadata", "SearchLimitReached", "InvalidInput", "CollectionFailed", "ValidationFailed", "130" })
        {
            Assert.Contains(status, CommandLineParser.Usage, StringComparison.Ordinal);
        }

        Assert.Contains(CommandLineParser.PasswordVariable, CommandLineParser.Usage, StringComparison.Ordinal);
        Assert.Contains(CommandLineParser.UsernameVariable, CommandLineParser.Usage, StringComparison.Ordinal);
        Assert.Contains(CommandLineParser.AccessContextVariable, CommandLineParser.Usage, StringComparison.Ordinal);
        Assert.Contains("не проверен стандартным NuGet", CommandLineParser.Usage, StringComparison.Ordinal);
    }
}
