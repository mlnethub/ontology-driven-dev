using TechBase.Api.Security;
using TechBase.Core.Services.System;
using TechBase.Shared;

namespace TechBase.Api.Endpoints;

/// <summary>系统管理：用户 / 角色 / 权限 / 资源。权限码与 techbase 完全一致。</summary>
public static class SystemEndpoints
{
    public static void MapSystemEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/users", async (HttpContext context, int? page, int? size, string? keyword, CancellationToken ct)
            => ApiResults.Ok(await UserService.ListAsync(context.GetData(), page ?? 1, size ?? 10, keyword, ct).ConfigureAwait(false)));

        api.MapGet("/users/options", async (HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await UserService.RoleOptionsAsync(context.GetData(), ct).ConfigureAwait(false)));

        api.MapPost("/users", async (UserCreateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await UserService.CreateAsync(context.GetData(), input, ct).ConfigureAwait(false),
            })).RequirePermission("system:user:add");

        api.MapPut("/users/{id:long}", async (long id, UserUpdateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await UserService.UpdateAsync(context.GetData(), id, input, ct).ConfigureAwait(false),
            })).RequirePermission("system:user:edit");

        api.MapDelete("/users/{id:long}", async (long id, HttpContext context, CancellationToken ct) =>
        {
            await UserService.DeleteAsync(context.GetData(), id, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:user:delete");

        api.MapPut("/users/{id:long}/roles", async (long id, IdsInput input, HttpContext context, CancellationToken ct) =>
        {
            await UserService.AssignRolesAsync(context.GetData(), id, input.RoleIds ?? [], ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:user:assign-role");

        api.MapPut("/users/{id:long}/reset-pwd", async (long id, ResetPasswordInput input, HttpContext context, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Password))
            {
                return ApiResults.Fail("密码不能为空");
            }

            await UserService.ResetPasswordAsync(context.GetData(), id, input.Password, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:user:reset-pwd");

        api.MapGet("/roles", async (HttpContext context, int? page, int? size, string? keyword, CancellationToken ct)
            => ApiResults.Ok(await RoleService.ListAsync(context.GetData(), page ?? 1, size ?? 10, keyword, ct).ConfigureAwait(false)));

        api.MapPost("/roles", async (RoleCreateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await RoleService.CreateAsync(context.GetData(), input, ct).ConfigureAwait(false),
            })).RequirePermission("system:role:add");

        api.MapPut("/roles/{id:long}", async (long id, RoleUpdateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await RoleService.UpdateAsync(context.GetData(), id, input, ct).ConfigureAwait(false),
            })).RequirePermission("system:role:edit");

        api.MapDelete("/roles/{id:long}", async (long id, HttpContext context, CancellationToken ct) =>
        {
            await RoleService.DeleteAsync(context.GetData(), id, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:role:delete");

        api.MapPut("/roles/{id:long}/permissions", async (long id, IdsInput input, HttpContext context, CancellationToken ct) =>
        {
            await RoleService.AssignPermissionsAsync(context.GetData(), id, input.PermissionIds ?? [], ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:role:assign");

        api.MapPut("/roles/{id:long}/resources", async (long id, IdsInput input, HttpContext context, CancellationToken ct) =>
        {
            await RoleService.AssignResourcesAsync(context.GetData(), id, input.ResourceIds ?? [], ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:role:assign");

        api.MapGet("/permissions", async (HttpContext context, int? page, int? size, string? keyword, CancellationToken ct)
            => ApiResults.Ok(await PermissionService.ListAsync(context.GetData(), page ?? 1, size ?? 10, keyword, ct).ConfigureAwait(false)));

        api.MapGet("/permissions/all", async (HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await PermissionService.AllAsync(context.GetData(), ct).ConfigureAwait(false)));

        api.MapPost("/permissions", async (PermissionCreateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await PermissionService.CreateAsync(context.GetData(), input, ct).ConfigureAwait(false),
            })).RequirePermission("system:permission:add");

        api.MapPut("/permissions/{id:long}", async (long id, PermissionUpdateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await PermissionService.UpdateAsync(context.GetData(), id, input, ct).ConfigureAwait(false),
            })).RequirePermission("system:permission:edit");

        api.MapDelete("/permissions/{id:long}", async (long id, HttpContext context, CancellationToken ct) =>
        {
            await PermissionService.DeleteAsync(context.GetData(), id, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:permission:delete");

        api.MapGet("/resources/tree", async (HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await ResourceService.TreeAsync(context.GetData(), ct).ConfigureAwait(false)));

        api.MapGet("/resources", async (HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await ResourceService.ListAsync(context.GetData(), ct).ConfigureAwait(false)));

        api.MapPost("/resources", async (ResourceCreateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await ResourceService.CreateAsync(context.GetData(), input, ct).ConfigureAwait(false),
            })).RequirePermission("system:resource:add");

        api.MapPut("/resources/{id:long}", async (long id, ResourceUpdateInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await ResourceService.UpdateAsync(context.GetData(), id, input, ct).ConfigureAwait(false),
            })).RequirePermission("system:resource:edit");

        api.MapDelete("/resources/{id:long}", async (long id, HttpContext context, CancellationToken ct) =>
        {
            await ResourceService.DeleteAsync(context.GetData(), id, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:resource:delete");
    }

    public sealed record IdsInput(IReadOnlyList<long>? RoleIds, IReadOnlyList<long>? PermissionIds, IReadOnlyList<long>? ResourceIds);

    public sealed record ResetPasswordInput(string? Password);
}
