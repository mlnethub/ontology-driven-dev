using TechBase.Core.Services.System;
using TechBase.Shared;
using Xunit;

namespace TechBase.Tests.System;

/// <summary>
/// 系统管理服务的纯逻辑单测（不连库）：
/// 分页钳制、关键字通配、CUSTOM 数据范围校验。
/// 需要连库的行为（唯一性、RLS、关联表写入）见交付说明，不在本文件覆盖。
/// </summary>
public class SystemHelpersTests
{
    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(-5, 5000, 1, 200)]
    [InlineData(3, 20, 3, 20)]
    [InlineData(1, 1, 1, 1)]
    [InlineData(2, 200, 2, 200)]
    [InlineData(2, 201, 2, 200)]
    public void NormalizePaging_clamps_page_and_size(int page, int size, int expectedPage, int expectedSize)
    {
        var (actualPage, actualSize) = SystemHelpers.NormalizePaging(page, size);

        Assert.Equal(expectedPage, actualPage);
        Assert.Equal(expectedSize, actualSize);
    }

    [Fact]
    public void NormalizePaging_defaults_are_one_and_ten()
    {
        Assert.Equal(1, SystemHelpers.DefaultPage);
        Assert.Equal(10, SystemHelpers.DefaultSize);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("abc", "%abc%")]
    [InlineData("  abc  ", "%abc%")]
    public void BuildKeywordPattern_wraps_with_wildcards(string? keyword, string expected)
    {
        Assert.Equal(expected, SystemHelpers.BuildKeywordPattern(keyword));
    }

    [Fact]
    public void EnsureAbacCondition_custom_scope_requires_condition()
    {
        var ex = Assert.Throws<BusinessException>(
            () => SystemHelpers.EnsureAbacCondition("CUSTOM", null));

        Assert.Equal("CUSTOM 数据范围必须填写 abac_condition", ex.Message);
    }

    [Theory]
    [InlineData("CUSTOM", "owner_id = user_id")]
    [InlineData("ALL", null)]
    [InlineData(null, null)]
    [InlineData("SELF", "")]
    public void EnsureAbacCondition_passes_for_other_scopes(string? scope, string? condition)
    {
        var ex = Record.Exception(() => SystemHelpers.EnsureAbacCondition(scope, condition));

        Assert.Null(ex);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(32767)]
    public void ToSmallInt_accepts_range(int value)
    {
        Assert.Equal((short)value, SystemHelpers.ToSmallInt(value, "状态"));
    }

    [Fact]
    public void ToSmallInt_rejects_out_of_range()
    {
        var ex = Assert.Throws<BusinessException>(() => SystemHelpers.ToSmallInt(32768, "状态"));

        Assert.Contains("状态", ex.Message, StringComparison.Ordinal);
    }
}
