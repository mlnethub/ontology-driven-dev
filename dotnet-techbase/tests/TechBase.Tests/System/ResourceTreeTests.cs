using TechBase.Core.Services.System;
using Xunit;

namespace TechBase.Tests.System;

/// <summary>
/// 资源树构建的单测（不连库）：顶层判定、子节点挂载、孤儿节点、成环保护。
/// </summary>
public class ResourceTreeTests
{
    [Fact]
    public void BuildResourceTree_puts_root_nodes_on_top_level()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            Row(1, 0, "系统管理"),
            Row(2, 1, "用户管理"),
            Row(3, 1, "角色管理"),
            Row(4, 0, "流程管理"),
        };

        var tree = SystemHelpers.BuildResourceTree(rows);

        Assert.Equal(2, tree.Count);
        Assert.Equal("系统管理", tree[0]["name"]);
        Assert.Equal("流程管理", tree[1]["name"]);

        var children = Children(tree[0]);
        Assert.Equal(2, children.Count);
        Assert.Equal("用户管理", children[0]["name"]);
        Assert.Equal("角色管理", children[1]["name"]);
        Assert.Empty(Children(tree[1]));
    }

    [Fact]
    public void BuildResourceTree_keeps_input_order()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            Row(10, 0, "b"),
            Row(11, 0, "a"),
        };

        var tree = SystemHelpers.BuildResourceTree(rows);

        Assert.Equal("b", tree[0]["name"]);
        Assert.Equal("a", tree[1]["name"]);
    }

    [Fact]
    public void BuildResourceTree_treats_orphan_as_root()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            Row(5, 99, "孤儿节点"),
        };

        var tree = SystemHelpers.BuildResourceTree(rows);

        Assert.Single(tree);
        Assert.Equal("孤儿节点", tree[0]["name"]);
        Assert.Empty(Children(tree[0]));
    }

    [Fact]
    public void BuildResourceTree_supports_multi_level_nesting()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            Row(1, 0, "一级"),
            Row(2, 1, "二级"),
            Row(3, 2, "三级"),
        };

        var tree = SystemHelpers.BuildResourceTree(rows);

        Assert.Single(tree);
        var level2 = Children(tree[0]);
        Assert.Single(level2);
        var level3 = Children(level2[0]);
        Assert.Single(level3);
        Assert.Equal("三级", level3[0]["name"]);
    }

    [Fact]
    public void BuildResourceTree_does_not_hang_on_cycle()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            Row(1, 2, "a"),
            Row(2, 1, "b"),
        };

        var tree = SystemHelpers.BuildResourceTree(rows);

        // 成环时按根处理：两个节点都出现在顶层，且不会无限递归
        Assert.Equal(2, tree.Count);
    }

    [Fact]
    public void BuildResourceTree_preserves_resource_fields()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = 7L,
                ["parent_id"] = 0L,
                ["name"] = "用户管理",
                ["code"] = "menu-system-user",
                ["permission_code"] = "system:manage",
                ["type"] = "MENU",
                ["path"] = "/system/users",
                ["component"] = null,
                ["icon"] = "User",
                ["http_method"] = null,
                ["sort_order"] = 41,
                ["status"] = 1,
            },
        };

        var tree = SystemHelpers.BuildResourceTree(rows);

        Assert.Single(tree);
        Assert.Equal("menu-system-user", tree[0]["code"]);
        Assert.Equal("system:manage", tree[0]["permission_code"]);
        Assert.Equal("/system/users", tree[0]["path"]);
        Assert.Equal(41, tree[0]["sort_order"]);
        Assert.True(tree[0].ContainsKey("children"));
    }

    private static List<Dictionary<string, object?>> Children(Dictionary<string, object?> node)
        => Assert.IsType<List<Dictionary<string, object?>>>(node["children"]);

    private static Dictionary<string, object?> Row(long id, long parentId, string name)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = id,
            ["parent_id"] = parentId,
            ["name"] = name,
            ["code"] = $"code-{id}",
            ["permission_code"] = null,
            ["type"] = "MENU",
            ["path"] = null,
            ["component"] = null,
            ["icon"] = null,
            ["http_method"] = null,
            ["sort_order"] = 0,
            ["status"] = 1,
        };
}
