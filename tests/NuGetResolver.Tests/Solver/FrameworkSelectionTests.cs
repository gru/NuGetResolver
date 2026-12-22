using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Репетиция NuGet.Frameworks 7.9.1 (SDK 8.0.x, net8.0): факты о выборе ближайшей совместимой платформы и о
/// совместимости, на которые опирается выбор dependency group (задача 2, п. 3; ТЗ §8, §10.3 — «правила выбора
/// ближайшей совместимой группы … согласованы с используемой версией NuGet»).
/// </summary>
/// <remarks>
/// Это факты библиотеки, а не нашего кода: если после обновления пакета они изменятся, тесты укажут, какое именно
/// допущение Solver'а перестало быть верным — в первую очередь то, что <c>FrameworkReducer.GetNearest</c> не
/// применяет группы .NET Framework выше 4.6.1 и потому fallback реализован явной функцией (<see cref="FrameworkFallback"/>).
/// </remarks>
public sealed class FrameworkSelectionTests
{
    private static NuGetFramework F(string text) => NuGetFramework.Parse(text);

    private static string? Folder(NuGetFramework? framework) => framework?.GetShortFolderName();

    private static NuGetFramework? Nearest(string target, params string[] groups) =>
        new FrameworkReducer().GetNearest(F(target), groups.Select(F));

    // ---- Ближайшая совместимая группа: та же платформа, иначе ближайшая снизу, иначе совместимый стандарт ----

    [Theory]
    [InlineData("net6.0", "net6.0,net8.0,net10.0", "net6.0")]
    [InlineData("net8.0", "net6.0,net8.0,net10.0", "net8.0")]
    [InlineData("net10.0", "net6.0,net8.0,net10.0", "net10.0")]
    [InlineData("net8.0", "net6.0,net10.0,netstandard2.0", "net6.0")]
    [InlineData("net6.0", "net8.0,netstandard2.0", "netstandard2.0")]
    [InlineData("net8.0", "netstandard2.0,netstandard2.1", "netstandard2.1")]
    [InlineData("net8.0", "net7.0,net9.0", "net7.0")]
    [InlineData("net48", "net472,netstandard2.0", "net472")]
    [InlineData("net8.0", "net8.0-windows7.0,netstandard2.0", "netstandard2.0")]
    public void GetNearest_returns_the_nearest_compatible_framework(string target, string groups, string expected)
        => Assert.Equal(expected, Folder(Nearest(target, groups.Split(','))));

    [Theory]
    [InlineData("net8.0", "")]
    [InlineData("net8.0", "garbage")]
    public void GetNearest_returns_null_without_a_compatible_framework(string target, string groups)
        => Assert.Null(Nearest(target, groups.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    [Fact]
    public void GetNearest_skips_unparseable_frameworks()
        => Assert.Equal("net8.0", Folder(Nearest("net8.0", "net8.0", "garbage")));

    // ---- Группы .NET Framework выше 4.6.1 GetNearest не применяет — поэтому fallback не может быть им ----

    [Theory]
    [InlineData("net472,net48")]
    [InlineData("net462,net472")]
    [InlineData("net482")]
    public void GetNearest_returns_null_for_groups_above_the_anchor(string groups)
        => Assert.Null(Nearest("net461", groups.Split(',')));

    [Theory]
    [InlineData("net472,net45", "net45")]
    [InlineData("net461,net462,net472", "net461")]
    public void GetNearest_returns_a_group_at_or_below_the_anchor(string groups, string expected)
        => Assert.Equal(expected, Folder(Nearest("net461", groups.Split(','))));

    [Theory]
    [InlineData("net45", true)]
    [InlineData("net461", true)]
    [InlineData("net462", false)]
    [InlineData("net472", false)]
    [InlineData("net482", false)]
    public void IsCompatible_reads_the_anchor_net461_as_the_upper_bound(string candidate, bool expected)
        => Assert.Equal(expected, DefaultCompatibilityProvider.Instance.IsCompatible(F("net461"), F(candidate)));

    [Theory]
    [InlineData("net48", true)]
    [InlineData("net481", true)]
    [InlineData("net482", false)]
    public void IsCompatible_reads_net481_as_the_top_of_the_fallback_set(string candidate, bool expected)
        => Assert.Equal(expected, DefaultCompatibilityProvider.Instance.IsCompatible(F("net481"), F(candidate)));

    // ---- any и agnostic: применяются, когда нет более конкретной совместимой группы ----

    [Theory]
    [InlineData("net8.0", "any", "any")]
    [InlineData("net8.0", "any,netstandard2.0", "netstandard2.0")]
    [InlineData("net8.0", "any,net6.0", "net6.0")]
    [InlineData("net8.0", "any,net472", "any")]
    [InlineData("net472", "any,net472", "net472")]
    [InlineData("netstandard2.0", "any,netstandard2.1", "any")]
    [InlineData("net8.0", "agnostic", "agnostic")]
    [InlineData("net8.0", "agnostic,netstandard2.0", "netstandard2.0")]
    [InlineData("net8.0", "agnostic,net472", "agnostic")]
    [InlineData("net472", "agnostic,net472", "net472")]
    public void Any_and_agnostic_yield_to_a_compatible_specific_framework(string target, string groups, string expected)
        => Assert.Equal(expected, Folder(Nearest(target, groups.Split(','))));

    [Fact]
    public void Any_and_agnostic_are_compatible_with_every_target()
    {
        Assert.True(DefaultCompatibilityProvider.Instance.IsCompatible(F("net8.0"), F("agnostic")));
        Assert.True(DefaultCompatibilityProvider.Instance.IsCompatible(F("net8.0"), F("any")));
        Assert.True(DefaultCompatibilityProvider.Instance.IsCompatible(F("net472"), NuGetFramework.AnyFramework));
    }

    [Theory]
    [InlineData("net8.0", "any,netstandard2.0", "netstandard2.0,any")]
    [InlineData("net8.0", "agnostic,net472", "net472,agnostic")]
    [InlineData("net6.0", "net6.0,net8.0,net10.0", "net10.0,net6.0,net8.0")]
    [InlineData("net8.0", "netstandard2.0,netstandard2.1", "netstandard2.1,netstandard2.0")]
    public void Framework_order_does_not_change_the_nearest_one(string target, string groups, string sameGroupsReordered)
        => Assert.Equal(Folder(Nearest(target, groups.Split(','))), Folder(Nearest(target, sameGroupsReordered.Split(','))));

    // Extension над IFrameworkSpecific (его вызывает Solver над DependencyGroup) и FrameworkReducer над
    // NuGetFramework — один и тот же выбор.
    [Theory]
    [InlineData("net6.0", "net6.0,net8.0,net10.0,netstandard2.0")]
    [InlineData("net10.0", "net6.0,net8.0,net10.0,netstandard2.0")]
    [InlineData("net8.0", "any,netstandard2.0")]
    [InlineData("net472", "any,net472")]
    [InlineData("net8.0", "net472,net48")]
    public void GetNearest_extension_and_FrameworkReducer_agree(string target, string groups)
    {
        var targetFramework = F(target);
        var named = groups.Split(',').Select(name => new DependencyGroup(TargetFrameworks.ParseFromFeed(name), [], frameworkName: name)).ToArray();

        Assert.Equal(
            Folder(new FrameworkReducer().GetNearest(targetFramework, named.Select(static group => group.Framework))),
            Folder(named.GetNearest(targetFramework)?.Framework));
    }

    // ---- Совместимость платформ (DefaultCompatibilityProvider): что считается совместимой группой или папкой lib ----

    [Theory]
    [InlineData("net8.0", "net6.0", true)]
    [InlineData("net6.0", "net8.0", false)]
    [InlineData("net8.0", "netstandard2.0", true)]
    [InlineData("net8.0", "netstandard1.0", true)]
    [InlineData("net8.0", "net472", false)]
    [InlineData("net8.0", "net8.0-windows7.0", false)]
    [InlineData("net8.0-windows", "net8.0", true)]
    [InlineData("net8.0", "netcoreapp3.1", true)]
    [InlineData("net8.0", "net5.0", true)]
    [InlineData("net10.0", "net8.0", true)]
    [InlineData("net8.0", "net10.0", false)]
    [InlineData("netstandard2.0", "netstandard2.1", false)]
    [InlineData("netstandard2.0", "net6.0", false)]
    [InlineData("net472", "netstandard2.0", true)]
    [InlineData("net472", "net45", true)]
    [InlineData("net8.0", "any", true)]
    [InlineData("net8.0", "garbage", false)]
    public void IsCompatible_follows_NuGet(string target, string candidate, bool expected)
        => Assert.Equal(expected, DefaultCompatibilityProvider.Instance.IsCompatible(F(target), F(candidate)));

    // Порядок аргументов значим: совместимость направлена от целевого TFM к кандидату.
    [Fact]
    public void IsCompatible_is_not_symmetric()
    {
        var provider = DefaultCompatibilityProvider.Instance;

        Assert.True(provider.IsCompatible(F("net8.0"), F("net6.0")));
        Assert.False(provider.IsCompatible(F("net6.0"), F("net8.0")));
    }
}
