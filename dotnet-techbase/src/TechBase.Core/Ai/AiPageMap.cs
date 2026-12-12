using System.Text.Json.Nodes;

namespace TechBase.Core.Ai;

/// <summary>
/// 固定业务页面路径表：写操作被拒时用它给出「去哪个页面做」的 action 引导。
/// 页面名与本体模型的菜单名一致，路径与前端路由一致。
/// </summary>
public static class AiPageMap
{
    private static readonly (string Name, string Path)[] Pages =
    [
        ("客户申请", "/customer/apply"),
        ("客户查询", "/customer/query"),
        ("我的待办", "/workbench/todo"),
        ("我的已办", "/workbench/done"),
        ("我的申请", "/workbench/requested"),
        ("流程定义", "/flow/definitions"),
        ("流程实例", "/flow/instances"),
        ("任务管理", "/flow/tasks"),
        ("用户管理", "/system/users"),
        ("角色管理", "/system/roles"),
        ("权限管理", "/system/permissions"),
        ("资源管理", "/system/resources"),
    ];

    /// <summary>按用户问题里出现的页面名找最匹配的一条；找不到返回 null（调用方只回文本）。</summary>
    public static JsonObject? TryResolve(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        (string Name, string Path)? best = null;
        var bestLength = 0;
        foreach (var page in Pages)
        {
            var length = MatchLength(message, page.Name);
            if (length > bestLength)
            {
                best = page;
                bestLength = length;
            }
        }

        if (best is null)
        {
            return null;
        }

        return new JsonObject
        {
            ["label"] = $"前往「{best.Value.Name}」页面",
            ["path"] = best.Value.Path,
            ["behavior"] = null,
            ["description"] = "该操作需要在固定业务页面完成，AI 对话不代替人工执行。",
        };
    }

    /// <summary>页面名与问题文本的最长公共子串长度（至少 2 个字符才算命中）。</summary>
    private static int MatchLength(string message, string pageName)
    {
        var best = 0;
        for (var start = 0; start < pageName.Length; start++)
        {
            for (var length = Math.Min(4, pageName.Length - start); length >= 2; length--)
            {
                var candidate = pageName.Substring(start, length);
                if (message.Contains(candidate, StringComparison.Ordinal))
                {
                    best = Math.Max(best, length);
                    break;
                }
            }
        }

        return best;
    }
}
