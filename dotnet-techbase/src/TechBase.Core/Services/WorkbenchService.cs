using Supabase.Postgrest.Interfaces;
using TechBase.Core.Flow;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using CountType = Supabase.Postgrest.Constants.CountType;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using QueryFilter = Supabase.Postgrest.QueryFilter;

namespace TechBase.Core.Services;

/// <summary>
/// 工作台：我的待办 / 我的已办 / 我的申请 + 审批动作（通过 / 驳回 / 退回）。
/// 可见性口径与 techbase 一致：超管看全部；其他人看「指派给自己」或「角色命中」的待办。
/// 读走 PostgREST 视图 + 过滤器，写走流程域的 RPC（每个动作一次调用，库里原子完成）。
/// </summary>
public static class WorkbenchService
{
    public static async Task<PageResult<Dictionary<string, object?>>> TodoAsync(
        TenantData data,
        UserContext user,
        int page,
        int size,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);
        var scope = ScopeFilter(user);

        IPostgrestTable<WorkbenchTodoViewRow> Apply(IPostgrestTable<WorkbenchTodoViewRow> table)
        {
            table = table.Filter("status", Operator.Equals, "TODO");
            return scope is null ? table : table.Or(scope);
        }

        var total = await Apply(data.Table<WorkbenchTodoViewRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await Apply(data.Table<WorkbenchTodoViewRow>())
            .Order("created_at", Ordering.Descending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models.Select(row => RowMapper.ToRow(row)).ToList();
        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    public static async Task<PageResult<Dictionary<string, object?>>> DoneAsync(
        TenantData data,
        UserContext user,
        int page,
        int size,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);
        var scope = ScopeFilter(user);

        IPostgrestTable<WorkbenchDoneViewRow> Apply(IPostgrestTable<WorkbenchDoneViewRow> table)
        {
            table = table
                .Filter("status", Operator.Equals, "DONE")
                .Filter("action", Operator.In, new[] { "APPROVE", "REJECT" });
            return scope is null ? table : table.Or(scope);
        }

        var total = await Apply(data.Table<WorkbenchDoneViewRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await Apply(data.Table<WorkbenchDoneViewRow>())
            .Order("done_at", Ordering.Descending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models.Select(row => RowMapper.ToRow(row)).ToList();
        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    public static async Task<PageResult<Dictionary<string, object?>>> RequestedAsync(
        TenantData data,
        UserContext user,
        int page,
        int size,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);

        var total = await data.Table<CustomerRequestViewRow>()
            .Filter("applicant_id", Operator.Equals, user.UserId)
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await data.Table<CustomerRequestViewRow>()
            .Filter("applicant_id", Operator.Equals, user.UserId)
            .Order("id", Ordering.Descending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models.Select(row => RowMapper.ToRow(row)).ToList();
        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    public static Task ApproveAsync(
        TenantData data,
        long taskId,
        string? comment,
        UserContext user,
        FlowEngine engine,
        CancellationToken cancellationToken = default)
        => CompleteAsync(data, taskId, comment, user, engine, "APPROVE", null, cancellationToken);

    public static Task RejectAsync(
        TenantData data,
        long taskId,
        string? comment,
        UserContext user,
        FlowEngine engine,
        CancellationToken cancellationToken = default)
        => CompleteAsync(data, taskId, comment, user, engine, "REJECT", null, cancellationToken);

    public static Task ReturnAsync(
        TenantData data,
        long taskId,
        string? comment,
        string? targetActivityId,
        UserContext user,
        FlowEngine engine,
        CancellationToken cancellationToken = default)
        => CompleteAsync(data, taskId, comment, user, engine, "RETURN", targetActivityId, cancellationToken);

    private static async Task CompleteAsync(
        TenantData data,
        long taskId,
        string? comment,
        UserContext user,
        FlowEngine engine,
        string action,
        string? targetActivityId,
        CancellationToken cancellationToken)
    {
        var task = await LoadTaskAndCheckAsync(data, taskId, user, cancellationToken).ConfigureAwait(false);
        var operatorName = user.RealName ?? user.Username;

        switch (action)
        {
            case "APPROVE":
                await engine.ApproveAsync(
                    taskId, comment, user.UserId, operatorName, CustomerService.CustomerStatusMap, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case "REJECT":
                await engine.RejectAsync(
                    taskId, comment, user.UserId, operatorName, CustomerService.CustomerStatusMap, cancellationToken)
                    .ConfigureAwait(false);
                break;
            default:
                var target = string.IsNullOrWhiteSpace(targetActivityId)
                    ? await ResolveDefaultReturnTargetAsync(engine, task.InstanceId, cancellationToken).ConfigureAwait(false)
                    : targetActivityId!;
                await engine.ReturnToAsync(
                    taskId, target, comment, user.UserId, operatorName, CustomerService.CustomerStatusMap, cancellationToken)
                    .ConfigureAwait(false);
                break;
        }
    }

    private static async Task<FlowTaskRow> LoadTaskAndCheckAsync(
        TenantData data,
        long taskId,
        UserContext user,
        CancellationToken cancellationToken)
    {
        var rows = await data.Table<FlowTaskRow>()
            .Filter("id", Operator.Equals, taskId)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var task = rows.Models.FirstOrDefault()
                   ?? throw new BusinessException("任务不存在");

        if (user.IsSuperAdmin)
        {
            return task;
        }

        var owned = task.AssigneeId == user.UserId
                    || (task.RoleRef is not null && user.RoleCodes.Contains(task.RoleRef, StringComparer.Ordinal));

        if (!owned)
        {
            throw new BusinessException("该任务不属于当前用户");
        }

        return task;
    }

    /// <summary>退回未指定目标时，回到开始节点的第一条出边目标（与 Python 版 _first_approval_node 一致）。</summary>
    private static async Task<string> ResolveDefaultReturnTargetAsync(
        FlowEngine engine,
        long instanceId,
        CancellationToken cancellationToken)
    {
        var instance = await engine.GetInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false)
                       ?? throw new BusinessException("流程实例不存在");
        var definition = await engine.GetDefinitionAsync(instance.DefId, cancellationToken).ConfigureAwait(false)
                             ?? throw new BusinessException("流程定义不存在");

        var graph = FlowGraph.Parse(definition.NodeGraph);
        var start = graph.Nodes.FirstOrDefault(n => FlowGraph.Str(n, "type") == "start")
                    ?? throw new BusinessException("流程缺少开始节点");
        var firstEdge = graph.Outgoing(FlowGraph.Str(start, "id") ?? string.Empty).FirstOrDefault()
                        ?? throw new BusinessException("流程开始节点没有后继");
        return FlowGraph.Str(firstEdge, "target") ?? throw new BusinessException("流程开始节点没有后继");
    }

    /// <summary>可见性口径：超管不过滤；其他人「指派给自己」或「角色命中」。</summary>
    private static List<IPostgrestQueryFilter>? ScopeFilter(UserContext user)
    {
        if (user.IsSuperAdmin)
        {
            return null;
        }

        var filters = new List<IPostgrestQueryFilter>
        {
            new QueryFilter("assignee_id", Operator.Equals, user.UserId),
        };

        foreach (var roleCode in user.RoleCodes)
        {
            filters.Add(new QueryFilter("role_ref", Operator.Equals, roleCode));
        }

        return filters;
    }
}
