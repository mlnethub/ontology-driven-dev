using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Data;

namespace TechBase.Core.Services;

public sealed record SeedResult(Guid TenantId, string Code, int Roles, int Permissions, int Resources, int Users);

/// <summary>
/// 租户初始化（幂等）。走管理连接，绕过 RLS —— 建租户时成员投影还不存在，
/// current_tenant_id() 必然为 NULL。
/// </summary>
public sealed class SeedService(
    DbSessionFactory factory,
    OntologyRegistry registry,
    ILogger<SeedService> logger)
{
    private static readonly (string Code, string Name, string Description)[] Roles =
    [
        ("admin", "系统管理员", "系统内置超级管理员"),
        ("SALES", "业务人员", "客户申请提交人"),
        ("CUSTOMER_MANAGER", "客户经理", "客户审批第一节点"),
        ("DEPT_GENERAL_MANAGER", "部门总经理", "客户审批第二节点"),
    ];

    // (code, name, target_ref)
    private static readonly (string Code, string Name, string TargetRef)[] Permissions =
    [
        ("customer:save", "客户申请暂存", "Customer_SaveAsDraft"),
        ("customer:submit", "客户申请提交", "Customer_Submit"),
        ("customer:query", "客户查询", "Customer_QueryList"),
        ("customer:approve-manager", "客户经理审批", "Customer_ApproveManager"),
        ("customer:approve-gm", "部门总经理审批", "Customer_ApproveGM"),
        ("system:user:add", "用户新增", "User_Add"),
        ("system:user:edit", "用户编辑", "User_Edit"),
        ("system:user:delete", "用户删除", "User_Delete"),
        ("system:user:assign-role", "分配角色", "User_AssignRole"),
        ("system:user:reset-pwd", "重置密码", "User_ResetPassword"),
        ("system:role:add", "角色新增", "Role_Add"),
        ("system:role:edit", "角色编辑", "Role_Edit"),
        ("system:role:delete", "角色删除", "Role_Delete"),
        ("system:role:assign", "分配权限资源", "Role_Assign"),
        ("system:permission:add", "权限新增", "Permission_Add"),
        ("system:permission:edit", "权限编辑", "Permission_Edit"),
        ("system:permission:delete", "权限删除", "Permission_Delete"),
        ("system:resource:add", "资源新增", "Resource_Add"),
        ("system:resource:edit", "资源编辑", "Resource_Edit"),
        ("system:resource:delete", "资源删除", "Resource_Delete"),
        ("flow:definition:add", "流程新增", "Flow_Add"),
        ("flow:definition:edit", "流程编辑", "Flow_Edit"),
        ("flow:definition:publish", "流程发布", "Flow_Publish"),
        ("flow:instance:terminate", "强制终止", "Flow_Terminate"),
        ("flow:task:transfer", "任务转办", "Flow_Transfer"),
        ("flow:task:urge", "任务催办", "Flow_Urge"),
        // 菜单引用了这两个码但 Python 版没入库，导致相关菜单只有超管可见；这里补齐（不改超管行为）
        ("system:manage", "系统管理", "System_Manage"),
        ("flow:manage", "流程管理", "Flow_Manage"),
    ];

    private static readonly (string Role, string[] Permissions)[] RolePermissions =
    [
        ("SALES", ["customer:save", "customer:submit", "customer:query"]),
        ("CUSTOMER_MANAGER", ["customer:approve-manager", "customer:query"]),
        ("DEPT_GENERAL_MANAGER", ["customer:approve-gm", "customer:query"]),
        ("admin", ["system:manage", "flow:manage"]),
    ];

    // (parentCode, name, code, permissionCode, type, path, icon, sortOrder)
    private static readonly (string? Parent, string Name, string Code, string? PermissionCode, string Type, string? Path, string Icon, int SortOrder)[] Resources =
    [
        (null, "客户管理", "menu-customer", null, "DIRECTORY", null, "Users", 10),
        ("menu-customer", "客户申请", "menu-customer-apply", "customer:save", "MENU", "/customer/apply", "UserPlus", 11),
        ("menu-customer", "客户查询", "menu-customer-query", "customer:query", "MENU", "/customer/query", "Search", 12),
        (null, "审批中心", "menu-workbench", null, "DIRECTORY", null, "ClipboardList", 20),
        ("menu-workbench", "我的待办", "menu-workbench-todo", null, "MENU", "/workbench/todo", "Inbox", 21),
        ("menu-workbench", "我的已办", "menu-workbench-done", null, "MENU", "/workbench/done", "CheckSquare", 22),
        ("menu-workbench", "我的申请", "menu-workbench-requested", null, "MENU", "/workbench/requested", "FileText", 23),
        (null, "流程管理", "menu-flow", null, "DIRECTORY", null, "GitBranch", 30),
        ("menu-flow", "流程定义", "menu-flow-definition", "flow:manage", "MENU", "/flow/definitions", "Workflow", 31),
        ("menu-flow", "流程实例", "menu-flow-instance", "flow:manage", "MENU", "/flow/instances", "List", 32),
        ("menu-flow", "任务管理", "menu-flow-task", "flow:manage", "MENU", "/flow/tasks", "ListChecks", 33),
        (null, "系统管理", "menu-system", null, "DIRECTORY", null, "Settings", 40),
        ("menu-system", "用户管理", "menu-system-user", "system:manage", "MENU", "/system/users", "User", 41),
        ("menu-system", "角色管理", "menu-system-role", "system:manage", "MENU", "/system/roles", "Shield", 42),
        ("menu-system", "权限管理", "menu-system-permission", "system:manage", "MENU", "/system/permissions", "Key", 43),
        ("menu-system", "资源管理", "menu-system-resource", "system:manage", "MENU", "/system/resources", "Menu", 44),
    ];

    // (username, password, realName, role)
    private static readonly (string Username, string Password, string RealName, string Role)[] Users =
    [
        ("admin", "admin123", "管理员", "admin"),
        ("sales", "123456", "王业务", "SALES"),
        ("cmanager", "123456", "张经理", "CUSTOMER_MANAGER"),
        ("gm", "123456", "李总", "DEPT_GENERAL_MANAGER"),
    ];

    public async Task<Guid> EnsureTenantAsync(
        string code,
        string name,
        Guid? keycloakOrgId,
        string? keycloakOrgAlias,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.OpenAdminAsync(cancellationToken).ConfigureAwait(false);

        var existing = await db.QueryRowAsync(
            "select id from techbase.tenants where code = @code",
            new { code },
            cancellationToken).ConfigureAwait(false);

        if (existing is not null)
        {
            await db.ExecuteAsync(
                """
                update techbase.tenants
                set name = @name,
                    keycloak_org_id = coalesce(@orgId, keycloak_org_id),
                    keycloak_org_alias = coalesce(@orgAlias, keycloak_org_alias),
                    updated_at = now()
                where id = @id
                """,
                new
                {
                    id = (Guid)existing["id"]!,
                    name,
                    orgId = keycloakOrgId,
                    orgAlias = keycloakOrgAlias,
                },
                cancellationToken).ConfigureAwait(false);
            return (Guid)existing["id"]!;
        }

        var tenantId = await db.ScalarAsync<Guid>(
            """
            insert into techbase.tenants (code, name, keycloak_org_id, keycloak_org_alias)
            values (@code, @name, @orgId, @orgAlias)
            returning id
            """,
            new { code, name, orgId = keycloakOrgId, orgAlias = keycloakOrgAlias },
            cancellationToken).ConfigureAwait(false);

        logger.LogInformation("已创建租户 {Code}（{Id}）", code, tenantId);
        return tenantId;
    }

    public async Task EnsureMemberAsync(
        Guid tenantId,
        string subject,
        string username,
        string? email,
        string? realName,
        string appRole,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.OpenAdminAsync(cancellationToken).ConfigureAwait(false);
        await db.ExecuteAsync(
            """
            insert into techbase.tenant_members (tenant_id, subject, username, email, real_name, app_role)
            values (@tenantId, @subject, @username, @email, @realName, @appRole)
            on conflict (tenant_id, subject) do update
              set username = excluded.username,
                  email = coalesce(excluded.email, techbase.tenant_members.email),
                  real_name = coalesce(excluded.real_name, techbase.tenant_members.real_name),
                  synced_at = now()
            """,
            new { tenantId, subject, username, email, realName, appRole },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 把一个 Keycloak 用户落到租户里：成员投影 + sys_user（按用户名绑定 subject）+ 指定角色。
    /// 用户名已存在时把该行重新绑定到 Keycloak subject（租户要么走 Keycloak，要么走本地口令，不混用）。
    /// </summary>
    public async Task ProvisionMemberAsync(
        Guid tenantId,
        string subject,
        string username,
        string? email,
        string? realName,
        string roleCode,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.OpenAdminAsync(cancellationToken).ConfigureAwait(false);

        await EnsureMemberRowsAsync(db, tenantId, subject, username, email, realName, cancellationToken).ConfigureAwait(false);

        var userId = await db.ScalarAsync<long>(
            """
            insert into techbase.sys_user (tenant_id, username, real_name, email, actor_type, status, subject)
            values (@tenantId, @username, @realName, @email, 'HUMAN', 1, @subject)
            on conflict (tenant_id, username) do update
              set subject = excluded.subject,
                  real_name = coalesce(excluded.real_name, techbase.sys_user.real_name),
                  email = coalesce(excluded.email, techbase.sys_user.email),
                  updated_at = now()
            returning id
            """,
            new { tenantId, username, realName = realName ?? username, email, subject },
            cancellationToken).ConfigureAwait(false);

        var roleId = await db.ScalarAsync<long?>(
            "select id from techbase.sys_role where tenant_id = @tenantId and code = @roleCode and status = 1",
            new { tenantId, roleCode },
            cancellationToken).ConfigureAwait(false)
            ?? throw new Shared.BusinessException($"角色「{roleCode}」在租户中不存在，请先执行种子。");

        await db.ExecuteAsync(
            """
            insert into techbase.sys_user_role (tenant_id, user_id, role_id)
            values (@tenantId, @userId, @roleId)
            on conflict do nothing
            """,
            new { tenantId, userId, roleId },
            cancellationToken).ConfigureAwait(false);

        logger.LogInformation("已绑定成员 {Username}（subject={Subject}）→ 角色 {Role}", username, subject, roleCode);
    }

    private static Task EnsureMemberRowsAsync(
        DbSession db,
        Guid tenantId,
        string subject,
        string username,
        string? email,
        string? realName,
        CancellationToken cancellationToken)
        => db.ExecuteAsync(
            """
            insert into techbase.tenant_members (tenant_id, subject, username, email, real_name, app_role)
            values (@tenantId, @subject, @username, @email, @realName, 'USER')
            on conflict (tenant_id, subject) do update
              set username = excluded.username,
                  email = coalesce(excluded.email, techbase.tenant_members.email),
                  real_name = coalesce(excluded.real_name, techbase.tenant_members.real_name),
                  synced_at = now()
            """,
            new { tenantId, subject, username, email, realName },
            cancellationToken);

    public async Task<SeedResult> SeedTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.OpenAdminAsync(cancellationToken).ConfigureAwait(false);
        await db.BeginAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var (code, name, description) in Roles)
            {
                await db.ExecuteAsync(
                    """
                    insert into techbase.sys_role (tenant_id, name, code, parent_id, description, status)
                    values (@tenantId, @name, @code, 0, @description, 1)
                    on conflict (tenant_id, code) do nothing
                    """,
                    new { tenantId, name, code, description },
                    cancellationToken).ConfigureAwait(false);
            }

            foreach (var (code, name, targetRef) in Permissions)
            {
                await db.ExecuteAsync(
                    """
                    insert into techbase.sys_permission (tenant_id, code, name, target_type, target_ref, data_scope, status)
                    values (@tenantId, @code, @name, 'BEHAVIOR', @targetRef, 'ALL', 1)
                    on conflict (tenant_id, code) do nothing
                    """,
                    new { tenantId, code, name, targetRef },
                    cancellationToken).ConfigureAwait(false);
            }

            var roleIds = await LoadIdMapAsync(db, "techbase.sys_role", tenantId, cancellationToken).ConfigureAwait(false);
            var permissionIds = await LoadIdMapAsync(db, "techbase.sys_permission", tenantId, cancellationToken).ConfigureAwait(false);

            foreach (var (role, permissionCodes) in RolePermissions)
            {
                if (!roleIds.TryGetValue(role, out var roleId))
                {
                    continue;
                }

                foreach (var permissionCode in permissionCodes)
                {
                    if (!permissionIds.TryGetValue(permissionCode, out var permissionId))
                    {
                        continue;
                    }

                    await db.ExecuteAsync(
                        """
                        insert into techbase.sys_role_permission (tenant_id, role_id, permission_id)
                        values (@tenantId, @roleId, @permissionId)
                        on conflict do nothing
                        """,
                        new { tenantId, roleId, permissionId },
                        cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var (parent, name, code, permissionCode, type, path, icon, sortOrder) in Resources)
            {
                // 数组顺序保证父目录先插入
                var parentId = parent is null
                    ? 0L
                    : await ResolveResourceIdAsync(db, tenantId, parent, cancellationToken).ConfigureAwait(false);
                await db.ExecuteAsync(
                    """
                    insert into techbase.sys_resource
                      (tenant_id, parent_id, name, code, permission_code, type, path, icon, sort_order, status)
                    values (@tenantId, @parentId, @name, @code, @permissionCode, @type, @path, @icon, @sortOrder, 1)
                    on conflict (tenant_id, code) do nothing
                    """,
                    new { tenantId, parentId, name, code, permissionCode, type, path, icon, sortOrder },
                    cancellationToken).ConfigureAwait(false);
            }

            var userIds = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (username, password, realName, role) in Users)
            {
                var subject = $"local:{username}";
                var userId = await db.ScalarAsync<long>(
                    """
                    insert into techbase.sys_user (tenant_id, username, password_hash, real_name, actor_type, status, subject)
                    values (@tenantId, @username, @passwordHash, @realName, 'HUMAN', 1, @subject)
                    on conflict (tenant_id, username) do update set subject = excluded.subject
                    returning id
                    """,
                    new
                    {
                        tenantId,
                        username,
                        passwordHash = PasswordHasher.Hash(password),
                        realName,
                        subject,
                    },
                    cancellationToken).ConfigureAwait(false);
                userIds[username] = userId;

                await db.ExecuteAsync(
                    """
                    insert into techbase.tenant_members (tenant_id, subject, username, real_name, app_role)
                    values (@tenantId, @subject, @username, @realName, 'USER')
                    on conflict (tenant_id, subject) do nothing
                    """,
                    new { tenantId, subject, username, realName },
                    cancellationToken).ConfigureAwait(false);

                if (roleIds.TryGetValue(role, out var roleId))
                {
                    await db.ExecuteAsync(
                        """
                        insert into techbase.sys_user_role (tenant_id, user_id, role_id)
                        values (@tenantId, @userId, @roleId)
                        on conflict do nothing
                        """,
                        new { tenantId, userId, roleId },
                        cancellationToken).ConfigureAwait(false);
                }
            }

            var flow = registry.Flows.Values.FirstOrDefault(f => f.Id == CustomerService.FlowCode);
            if (flow?.NodeGraph is not null)
            {
                await db.ExecuteAsync(
                    """
                    insert into techbase.flow_definition
                      (tenant_id, code, name, flow_type, trigger_type, trigger_behavior, description, node_graph, version, status, created_by)
                    values (@tenantId, @code, @name, @flowType, 'BEHAVIOR', @triggerBehavior, @description, @nodeGraph, 1, 1, @createdBy)
                    on conflict (tenant_id, code) do update
                      set node_graph = excluded.node_graph,
                          trigger_behavior = excluded.trigger_behavior,
                          updated_at = now()
                    """,
                    new
                    {
                        tenantId,
                        code = flow.Id,
                        name = flow.Name,
                        flowType = flow.FlowType,
                        triggerBehavior = flow.TriggerBehavior ?? "Customer_Submit",
                        description = flow.Description,
                        nodeGraph = flow.NodeGraph,
                        createdBy = userIds.GetValueOrDefault("admin"),
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning("本体里没有 {Flow} 流程定义，租户 {Tenant} 未播种流程。", CustomerService.FlowCode, tenantId);
            }

            await db.ExecuteAsync(
                """
                insert into techbase.ai_config (tenant_id, enabled)
                values (@tenantId, false)
                on conflict (tenant_id) do nothing
                """,
                new { tenantId },
                cancellationToken).ConfigureAwait(false);

            await db.CommitAsync(cancellationToken).ConfigureAwait(false);

            var tenantCode = await db.ScalarAsync<string>(
                "select code from techbase.tenants where id = @tenantId",
                new { tenantId },
                cancellationToken).ConfigureAwait(false);

            return new SeedResult(tenantId, tenantCode ?? string.Empty, Roles.Length, Permissions.Length, Resources.Length, Users.Length);
        }
        catch (Exception)
        {
            await db.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<Dictionary<string, long>> LoadIdMapAsync(
        DbSession db,
        string table,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var rows = await db.QueryRowsAsync(
            $"select id, code from {table} where tenant_id = @tenantId",
            new { tenantId },
            cancellationToken).ConfigureAwait(false);

        return rows.ToDictionary(
            r => Convert.ToString(r["code"]) ?? string.Empty,
            r => Convert.ToInt64(r["id"]),
            StringComparer.Ordinal);
    }

    private static async Task<long> ResolveResourceIdAsync(
        DbSession db,
        Guid tenantId,
        string code,
        CancellationToken cancellationToken)
        => await db.ScalarAsync<long>(
            "select id from techbase.sys_resource where tenant_id = @tenantId and code = @code",
            new { tenantId, code },
            cancellationToken).ConfigureAwait(false);
}
