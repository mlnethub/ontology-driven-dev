using TechBase.Data;
using TechBase.Data.Models;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;

namespace TechBase.Core.Security;

/// <summary>
/// 菜单树构建：口径与 techbase 的 get_menus 完全一致（两级、目录至少一个可见子项）。
/// 读走 PostgREST（单表读 + 过滤器），两级树与可见性过滤仍在 C# 侧组装。
/// </summary>
public static class MenuService
{
    public static async Task<List<Dictionary<string, object?>>> BuildMenusAsync(
        TenantData data,
        UserContext user,
        CancellationToken cancellationToken = default)
    {
        var rows = await data.Table<SysResourceRow>()
            .Select("id,parent_id,name,code,permission_code,type,path,icon,sort_order")
            .Filter("status", Operator.Equals, 1)
            .Filter("type", Operator.In, new List<string> { "DIRECTORY", "MENU" })
            .Order("sort_order", Ordering.Ascending, NullPosition.First)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var allowedIds = new HashSet<long>();
        foreach (var row in rows.Models.Where(r => r.Type == "MENU"))
        {
            if (string.IsNullOrEmpty(row.PermissionCode) || user.Has(row.PermissionCode))
            {
                allowedIds.Add(row.Id);
            }
        }

        var menus = new List<Dictionary<string, object?>>();
        foreach (var directory in rows.Models.Where(r => r.Type == "DIRECTORY"))
        {
            var children = rows.Models
                .Where(r => r.ParentId == directory.Id && allowedIds.Contains(r.Id))
                .Select(r => new Dictionary<string, object?>
                {
                    ["id"] = r.Id,
                    ["name"] = r.Name,
                    ["code"] = r.Code,
                    ["icon"] = r.Icon,
                    ["path"] = r.Path,
                    ["permission_code"] = r.PermissionCode,
                })
                .ToList();

            if (children.Count == 0)
            {
                // 目录下一个可见子项都没有 → 不输出
                continue;
            }

            menus.Add(new Dictionary<string, object?>
            {
                ["id"] = directory.Id,
                ["name"] = directory.Name,
                ["code"] = directory.Code,
                ["icon"] = directory.Icon,
                ["path"] = directory.Path,
                ["children"] = children,
            });
        }

        return menus;
    }
}
