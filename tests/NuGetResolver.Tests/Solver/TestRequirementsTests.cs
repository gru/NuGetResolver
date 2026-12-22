using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Помощники тестов Solver'а: доменные <see cref="Requirements"/> и фиксированные версии без JSON.
/// </summary>
public sealed class TestRequirementsTests
{
    [Fact]
    public void Roots_and_Constraints_build_domain_requirements_with_defaults()
    {
        var requirements = TestRequirements.Roots(("PackageA", "*"), ("B", "[3.0.0,4.0.0)"))
            .Constraints(("C", "[2.10.0,)"))
            .Build();

        Assert.Equal(NuGetFramework.Parse("net8.0"), requirements.TargetFramework);
        Assert.Equal((OptimizationStrategy.Minimal, PrereleasePolicy.Disallowed), (requirements.Optimization, requirements.Prerelease));
        // Roots упорядочены по ID — стабильный порядок доменной модели.
        Assert.Equal(
            [("B", "[3.0.0, 4.0.0)"), ("PackageA", "(, )")],
            requirements.Roots.Select(root => (root.Id.Value, root.Range.ToString())).ToArray());
        Assert.Equal(
            [("C", "[2.10.0, )")],
            requirements.Constraints.Select(constraint => (constraint.Id.Value, constraint.Range.ToString())).ToArray());
    }

    [Fact]
    public void Build_accepts_target_framework_prerelease_policy_and_Optimization_sets_the_strategy()
    {
        var requirements = TestRequirements.Roots(("A", "*"))
            .Optimization(OptimizationStrategy.Latest)
            .Build(targetFramework: "net10.0", prerelease: PrereleasePolicy.Allowed);

        Assert.Equal(
            (NuGetFramework.Parse("net10.0"), OptimizationStrategy.Latest, PrereleasePolicy.Allowed),
            (requirements.TargetFramework, requirements.Optimization, requirements.Prerelease));
    }

    [Fact]
    public void WithConstraint_attaches_the_second_range_to_the_root_regardless_of_id_case()
    {
        var requirements = TestRequirements.Roots(("PackageC", "[2.10.0,)")).WithConstraint("packagec", "[2.0.0,2.5.0)").Build();
        var root = Assert.Single(requirements.Roots);

        Assert.Equal(("[2.10.0, )", "[2.0.0, 2.5.0)"), (root.Range.ToString(), root.ConstraintRange!.ToString()));
        Assert.Empty(requirements.Constraints);
    }

    [Fact]
    public void Build_rejects_target_frameworks_that_the_input_policy_rejects()
    {
        Assert.Throws<FormatException>(() => TestRequirements.Roots(("A", "*")).Build(targetFramework: "net10"));
        Assert.Throws<FormatException>(() => TestRequirements.Roots(("A", "*")).Build(targetFramework: "any"));
    }

    [Fact]
    public void WithConstraint_for_an_unknown_root_is_an_error()
    {
        var builder = TestRequirements.Roots(("A", "*"));

        Assert.Throws<InvalidOperationException>(() => builder.WithConstraint("B", "*"));
    }

    [Fact]
    public void Fixed_Roots_and_Pins_are_dictionaries_keyed_by_id_ignoring_case()
    {
        var roots = Fixed.Roots(("PackageA", "1.0.0"), ("b", "2.0.0.0"));
        var pins = Fixed.Pins(("C", "2.10.0"));

        Assert.Equal(PackageVersion.Parse("1.0.0"), roots[PackageId.Create("packagea")]);
        Assert.Equal(PackageVersion.Parse("2.0.0"), roots[PackageId.Create("B")]);
        Assert.Equal(PackageVersion.Parse("2.10.0"), pins[PackageId.Create("c")]);
        Assert.Empty(Fixed.Pins());
    }

    [Fact]
    public void Fixed_Roots_and_Pins_reject_the_same_id_twice_and_invalid_input()
    {
        Assert.Throws<InvalidOperationException>(() => Fixed.Roots(("A", "1.0.0"), ("a", "2.0.0")));
        Assert.Throws<FormatException>(() => Fixed.Pins(("A", "not-a-version")));
        Assert.Throws<FormatException>(() => Fixed.Pins(("bad/id", "1.0.0")));
    }
}
