using System.Text.Json;
using System.Text.Json.Nodes;
using TechBase.Core.Common;
using TechBase.Core.Ontology;
using TechBase.Core.Rules;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;

namespace TechBase.Core.Flow;

public sealed record FlowResult(long InstanceId, string Status, IReadOnlyList<string> CurrentActivityIds);

/// <summary>
/// C# 算好的动作序列：交给数据库函数按顺序落库。
/// op 约定见 migrations/005_flow_api.sql：
///   {"op":"task", ...}                新建待办任务
///   {"op":"history", ...}             追加一条历史
///   {"op":"end","instance_status":""} 到达结束节点
/// </summary>
public sealed class FlowPlan
{
    private readonly List<Dictionary<string, object?>> _ops = new();

    /// <summary>动作序列（jsonb 数组）。</summary>
    public JsonArray Ops => (JsonArray)JsonSerializer.SerializeToNode(_ops)!;

    public void AddTask(
        string activityId,
        string activityType,
        string? activityName,
        string? roleRef,
        string? behaviorRef,
        long? assigneeId,
        string? assigneeName)
    {
        _ops.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "task",
            ["activity_id"] = activityId,
            ["activity_type"] = activityType,
            ["activity_name"] = activityName,
            ["role_ref"] = roleRef,
            ["behavior_ref"] = behaviorRef,
            ["assignee_id"] = assigneeId,
            ["assignee_name"] = assigneeName,
            ["task_status"] = "TODO",
        });
    }

    public void AddHistory(
        string? activityId,
        string? activityName,
        long? operatorId,
        string? operatorName,
        string action,
        string? comment,
        string? fromActivity,
        string? toActivity)
    {
        _ops.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "history",
            ["activity_id"] = activityId,
            ["activity_name"] = activityName,
            ["operator_id"] = operatorId,
            ["operator_name"] = operatorName,
            ["action"] = action,
            ["comment"] = comment,
            ["from_activity"] = fromActivity,
            ["to_activity"] = toActivity,
        });
    }

    public void AddEnd(string instanceStatus)
    {
        _ops.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "end",
            ["instance_status"] = instanceStatus,
        });
    }
}

/// <summary>
/// 轻量工作流引擎：start / approve / reject / return / terminate / transfer / urge。
/// 语义对齐 techbase 的 engine/flow_engine.py。
///
/// 切到 PostgREST 之后没有跨调用事务，所以引擎改成「C# 算图 → jsonb 传参 → 单函数落库」：
///   · 图遍历、网关分支选择、表达式求值、role→assignee 解析全部留在 C#；
///   · 每个业务动作收口成一个 RPC，动作内部的 INSERT/UPDATE 由数据库函数一次提交
///     （见 migrations/005_flow_api.sql）。
///
/// 与 Python 版的唯一有意差异：approve/reject 推进后会同步更新 flow_instance.current_activity_ids
/// （Python 版计算了但丢弃，导致该列停在启动时的旧值）。
/// </summary>
public sealed class FlowEngine(TenantData data, OntologyRegistry registry)
{
    /// <summary>流程定义（按主键）。</summary>
    public async Task<FlowDefinitionRow?> GetDefinitionAsync(long id, CancellationToken cancellationToken = default)
        => (await data.Table<FlowDefinitionRow>()
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false)).Models.FirstOrDefault();

    /// <summary>流程定义（按编码）。</summary>
    public async Task<FlowDefinitionRow?> GetDefinitionByCodeAsync(string code, CancellationToken cancellationToken = default)
        => (await data.Table<FlowDefinitionRow>()
            .Filter("code", Operator.Equals, code)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false)).Models.FirstOrDefault();

    /// <summary>流程实例（按主键）。</summary>
    public async Task<FlowInstanceRow?> GetInstanceAsync(long id, CancellationToken cancellationToken = default)
        => (await data.Table<FlowInstanceRow>()
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false)).Models.FirstOrDefault();

    /// <summary>流程任务（按主键）。</summary>
    public async Task<FlowTaskRow?> GetTaskAsync(long id, CancellationToken cancellationToken = default)
        => (await data.Table<FlowTaskRow>()
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false)).Models.FirstOrDefault();

    /// <summary>
    /// 算「启动」的动作序列：解析流程图 → 找开始节点 → 逐层激活后继节点。
    /// 落库由调用方决定（流程自带实例走 fn_flow_start；客户提交走 fn_customer_submit）。
    /// </summary>
    public async Task<FlowPlan> PlanStartAsync(
        long definitionId,
        IReadOnlyDictionary<string, object?> variables,
        long operatorId,
        CancellationToken cancellationToken = default)
    {
        var definition = await GetDefinitionAsync(definitionId, cancellationToken).ConfigureAwait(false)
                         ?? throw new BusinessException("流程定义不存在");
        return await PlanStartAsync(definition, variables, operatorId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>算「启动」的动作序列（流程定义已读出来时用这个重载，避免多读一次）。</summary>
    public async Task<FlowPlan> PlanStartAsync(
        FlowDefinitionRow definition,
        IReadOnlyDictionary<string, object?> variables,
        long operatorId,
        CancellationToken cancellationToken = default)
    {
        var graph = FlowGraph.Parse(definition.NodeGraph);
        var startNode = graph.Nodes.FirstOrDefault(n => FlowGraph.Str(n, "type") == "start")
                        ?? throw new BusinessException("流程缺少开始节点");

        var plan = new FlowPlan();
        await ActivateAsync(plan, startNode, graph, variables, operatorId, cancellationToken).ConfigureAwait(false);
        return plan;
    }

    /// <summary>启动流程实例（一个 RPC 落库）。</summary>
    public async Task<long> StartAsync(
        long definitionId,
        string businessKey,
        IReadOnlyList<string> businessObjectRefs,
        IDictionary<string, object?> variables,
        long creatorId,
        CancellationToken cancellationToken = default)
    {
        var plan = await PlanStartAsync(definitionId, new Dictionary<string, object?>(variables), creatorId, cancellationToken)
            .ConfigureAwait(false);

        return await data.ScalarAsync<long>("fn_flow_start", new Dictionary<string, object?>
        {
            ["p_def_id"] = definitionId,
            ["p_business_key"] = businessKey,
            ["p_business_object_refs"] = JsonUtil.ToNode(businessObjectRefs),
            ["p_variables"] = JsonUtil.ToNode(variables),
            ["p_creator_id"] = creatorId,
            ["p_ops"] = plan.Ops,
        }).ConfigureAwait(false);
    }

    /// <summary>审批通过。</summary>
    public Task<FlowResult> ApproveAsync(
        long taskId,
        string? comment,
        long operatorId,
        string? operatorName,
        IReadOnlyDictionary<string, string>? customerStatusMap = null,
        CancellationToken cancellationToken = default)
        => CompleteAsync(taskId, "APPROVE", comment, operatorId, operatorName, customerStatusMap, cancellationToken);

    /// <summary>审批驳回。</summary>
    public Task<FlowResult> RejectAsync(
        long taskId,
        string? comment,
        long operatorId,
        string? operatorName,
        IReadOnlyDictionary<string, string>? customerStatusMap = null,
        CancellationToken cancellationToken = default)
        => CompleteAsync(taskId, "REJECT", comment, operatorId, operatorName, customerStatusMap, cancellationToken);

    /// <summary>退回指定活动节点。</summary>
    public async Task<FlowResult> ReturnToAsync(
        long taskId,
        string targetActivityId,
        string? comment,
        long operatorId,
        string? operatorName,
        IReadOnlyDictionary<string, string>? customerStatusMap = null,
        CancellationToken cancellationToken = default)
    {
        var task = await GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false)
                   ?? throw new BusinessException("任务不存在或已处理");
        if (task.Status != "TODO")
        {
            throw new BusinessException("任务不存在或已处理");
        }

        var instance = await GetInstanceAsync(task.InstanceId, cancellationToken).ConfigureAwait(false)
                       ?? throw new BusinessException("流程实例不存在");
        var definition = await GetDefinitionAsync(instance.DefId, cancellationToken).ConfigureAwait(false)
                         ?? throw new BusinessException("流程定义不存在");
        var graph = FlowGraph.Parse(definition.NodeGraph);

        var target = graph.Node(targetActivityId)
                     ?? throw new BusinessException($"退回目标节点「{targetActivityId}」不存在");

        var variables = JsonUtil.ToVariables(JsonUtil.Parse(instance.Variables));
        var plan = new FlowPlan();
        await ActivateAsync(plan, target, graph, variables, operatorId, cancellationToken).ConfigureAwait(false);

        await data.ExecuteAsync("fn_flow_return", new Dictionary<string, object?>
        {
            ["p_task_id"] = taskId,
            ["p_target_activity_id"] = targetActivityId,
            ["p_comment"] = comment,
            ["p_operator_id"] = operatorId,
            ["p_operator_name"] = operatorName,
            ["p_ops"] = plan.Ops,
            ["p_customer_status_map"] = ToStatusMap(customerStatusMap),
        }).ConfigureAwait(false);

        return await ResultAsync(instance.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>终止流程实例。</summary>
    public async Task<FlowResult> TerminateAsync(
        long instanceId,
        long operatorId,
        string? operatorName,
        string? comment,
        CancellationToken cancellationToken = default)
    {
        await data.ExecuteAsync("fn_flow_terminate", new Dictionary<string, object?>
        {
            ["p_instance_id"] = instanceId,
            ["p_operator_id"] = operatorId,
            ["p_operator_name"] = operatorName,
            ["p_comment"] = comment,
        }).ConfigureAwait(false);

        return await ResultAsync(instanceId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>催办：给待办任务追加一条历史。</summary>
    public async Task UrgeAsync(
        long taskId,
        long operatorId,
        string? operatorName,
        CancellationToken cancellationToken = default)
    {
        await data.ExecuteAsync("fn_flow_urge", new Dictionary<string, object?>
        {
            ["p_task_id"] = taskId,
            ["p_operator_id"] = operatorId,
            ["p_operator_name"] = operatorName,
        }).ConfigureAwait(false);
    }

    /// <summary>转办：把待办任务换给另一个用户。</summary>
    public async Task TransferAsync(long taskId, long assigneeId, CancellationToken cancellationToken = default)
    {
        var task = await GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false)
                   ?? throw new BusinessException("任务不存在");
        if (task.Status != "TODO")
        {
            throw new BusinessException("任务已处理，不能转办");
        }

        var target = (await data.Table<SysUserRow>()
                .Select("id,real_name,username")
                .Filter("id", Operator.Equals, assigneeId)
                .Filter("status", Operator.Equals, 1)
                .Limit(1)
                .Get(cancellationToken)
                .ConfigureAwait(false))
            .Models.FirstOrDefault()
            ?? throw new BusinessException("目标用户不存在或已禁用");

        await data.ExecuteAsync("fn_flow_transfer", new Dictionary<string, object?>
        {
            ["p_task_id"] = taskId,
            ["p_assignee_id"] = assigneeId,
            ["p_assignee_name"] = target.RealName ?? target.Username,
        }).ConfigureAwait(false);
    }

    /// <summary>流程实例当前状态与待办节点。</summary>
    public async Task<FlowResult> ResultAsync(long instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await GetInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false)
                       ?? throw new BusinessException("流程实例不存在");
        var current = await CurrentIdsAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return new FlowResult(instanceId, instance.Status, current);
    }

    private async Task<FlowResult> CompleteAsync(
        long taskId,
        string action,
        string? comment,
        long operatorId,
        string? operatorName,
        IReadOnlyDictionary<string, string>? customerStatusMap,
        CancellationToken cancellationToken)
    {
        var task = await GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false)
                   ?? throw new BusinessException("任务不存在");
        if (task.Status != "TODO")
        {
            throw new BusinessException("任务已处理，不能重复操作");
        }

        var instance = await GetInstanceAsync(task.InstanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null || instance.Status != "RUNNING")
        {
            throw new BusinessException("流程实例已结束");
        }

        var definition = await GetDefinitionAsync(instance.DefId, cancellationToken).ConfigureAwait(false)
                         ?? throw new BusinessException("流程定义不存在");
        var graph = FlowGraph.Parse(definition.NodeGraph);

        var plan = new FlowPlan();
        await AdvanceAsync(plan, instance, graph, task.ActivityId ?? string.Empty, action, operatorId, cancellationToken)
            .ConfigureAwait(false);

        await data.ExecuteAsync("fn_flow_complete", new Dictionary<string, object?>
        {
            ["p_task_id"] = taskId,
            ["p_action"] = action,
            ["p_comment"] = comment,
            ["p_operator_id"] = operatorId,
            ["p_operator_name"] = operatorName,
            ["p_ops"] = plan.Ops,
            ["p_customer_status_map"] = ToStatusMap(customerStatusMap),
        }).ConfigureAwait(false);

        return await ResultAsync(instance.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 推进：按当前节点的出边选目标节点，再逐个激活。
    /// 网关走分支条件，其余节点按 approval_outcome 过滤。
    /// </summary>
    private async Task AdvanceAsync(
        FlowPlan plan,
        FlowInstanceRow instance,
        FlowGraph graph,
        string fromActivityId,
        string outcome,
        long operatorId,
        CancellationToken cancellationToken)
    {
        var node = graph.Node(fromActivityId);
        if (node is null || FlowGraph.Str(node, "type") == "end")
        {
            return;
        }

        var outgoing = graph.Outgoing(fromActivityId);
        var variables = JsonUtil.ToVariables(JsonUtil.Parse(instance.Variables));
        List<string> selected;
        if (FlowGraph.Str(node, "type") == "gateway")
        {
            selected = SelectGatewayTargets(node, outgoing, variables);
        }
        else
        {
            selected = outgoing
                .Where(edge =>
                {
                    var edgeOutcome = FlowGraph.Str(edge, "approval_outcome");
                    return string.IsNullOrEmpty(edgeOutcome) || edgeOutcome == outcome;
                })
                .Select(edge => FlowGraph.Str(edge, "target") ?? string.Empty)
                .Where(target => target.Length > 0)
                .ToList();
        }

        foreach (var target in selected)
        {
            await ActivateAsync(plan, graph.Node(target), graph, variables, operatorId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 激活节点，产出动作序列（不再直接写库）：
    ///   end            → 结束实例（取消剩余待办）
    ///   user_task      → 建待办任务（分配人由 fn_flow_assignee 解析）
    ///   approval_task  → 同上
    ///   system_task    → 记一条 EXECUTE 历史，然后激活后继
    ///   behavior_call  → 同上
    ///   gateway        → 选分支后逐个激活
    /// </summary>
    private async Task ActivateAsync(
        FlowPlan plan,
        JsonObject? node,
        FlowGraph graph,
        IReadOnlyDictionary<string, object?> variables,
        long operatorId,
        CancellationToken cancellationToken)
    {
        if (node is null)
        {
            return;
        }

        var nodeId = FlowGraph.Str(node, "id") ?? string.Empty;
        var nodeType = FlowGraph.Str(node, "type");
        var nodeName = FlowGraph.Str(node, "name");

        switch (nodeType)
        {
            case "end":
                plan.AddEnd(FlowGraph.Str(node, "result") == "REJECTED" ? "REJECTED" : "APPROVED");
                return;

            case "user_task":
            case "approval_task":
            {
                var roleRef = FlowGraph.Str(node, "role_ref");
                var (assigneeId, assigneeName) = await ResolveAssigneeAsync(roleRef, cancellationToken).ConfigureAwait(false);
                plan.AddTask(nodeId, nodeType, nodeName, roleRef, FlowGraph.Str(node, "behavior_ref"), assigneeId, assigneeName);
                return;
            }

            case "start":
            case "sub_flow_call":
                await ActivateSuccessorsAsync(plan, node, graph, variables, operatorId, cancellationToken).ConfigureAwait(false);
                return;

            case "system_task":
            case "behavior_call":
                plan.AddHistory(nodeId, nodeName, operatorId, null, "EXECUTE", "自动执行", null, null);
                await ActivateSuccessorsAsync(plan, node, graph, variables, operatorId, cancellationToken).ConfigureAwait(false);
                return;

            case "gateway":
            {
                var targets = SelectGatewayTargets(node, graph.Outgoing(nodeId), variables);
                foreach (var target in targets)
                {
                    await ActivateAsync(plan, graph.Node(target), graph, variables, operatorId, cancellationToken)
                        .ConfigureAwait(false);
                }

                return;
            }

            default:
                return;
        }
    }

    private async Task ActivateSuccessorsAsync(
        FlowPlan plan,
        JsonObject node,
        FlowGraph graph,
        IReadOnlyDictionary<string, object?> variables,
        long operatorId,
        CancellationToken cancellationToken)
    {
        var nodeId = FlowGraph.Str(node, "id") ?? string.Empty;
        foreach (var edge in graph.Outgoing(nodeId))
        {
            var target = FlowGraph.Str(edge, "target");
            await ActivateAsync(plan, graph.Node(target), graph, variables, operatorId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private List<string> SelectGatewayTargets(
        JsonObject node,
        IReadOnlyList<JsonObject> outgoing,
        IReadOnlyDictionary<string, object?> variables)
    {
        var branches = (node["branches"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var targets = new List<string>();
        string? defaultTarget = null;

        foreach (var branch in branches)
        {
            var target = FlowGraph.Str(branch, "target");
            if (branch["is_default"]?.GetValue<bool>() == true)
            {
                defaultTarget = target;
                continue;
            }

            var ruleRef = FlowGraph.Str(branch, "rule_ref");
            if (!string.IsNullOrEmpty(ruleRef) && EvalRule(ruleRef, variables))
            {
                targets.Add(target ?? string.Empty);
                break;
            }

            var branchOutcome = FlowGraph.Str(branch, "approval_outcome");
            if (!string.IsNullOrEmpty(branchOutcome)
                && variables.TryGetValue("outcome", out var outcome)
                && string.Equals(Convert.ToString(outcome), branchOutcome, StringComparison.Ordinal))
            {
                targets.Add(target ?? string.Empty);
                break;
            }

            var condition = FlowGraph.Str(branch, "condition");
            if (!string.IsNullOrEmpty(condition)
                && ExpressionEvaluator.TryEvaluate(condition, variables, out var passed)
                && passed)
            {
                targets.Add(target ?? string.Empty);
                break;
            }
        }

        if (targets.Count == 0 && !string.IsNullOrEmpty(defaultTarget))
        {
            targets.Add(defaultTarget);
        }

        if (targets.Count == 0 && outgoing.Count > 0)
        {
            targets.Add(FlowGraph.Str(outgoing[0], "target") ?? string.Empty);
        }

        return targets.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    private bool EvalRule(string ruleRef, IReadOnlyDictionary<string, object?> variables)
    {
        if (!registry.Rules.TryGetValue(ruleRef, out var rule))
        {
            return false;
        }

        var parameters = new Dictionary<string, object?>(variables, StringComparer.Ordinal);
        foreach (var input in rule.InputParams)
        {
            if (parameters.ContainsKey(input.Name))
            {
                continue;
            }

            var snake = input.Name.ToSnakeCase();
            if (variables.TryGetValue(snake, out var value))
            {
                parameters[input.Name] = value;
            }
        }

        return ExpressionEvaluator.TryEvaluate(rule.Expression, parameters, out var passed) && passed;
    }

    /// <summary>角色 → 分配人（3 表 JOIN + order by u.id limit 1，收在 fn_flow_assignee 里）。</summary>
    private async Task<(long? Id, string? Name)> ResolveAssigneeAsync(
        string? roleRef,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(roleRef))
        {
            return (null, null);
        }

        var rows = await data.CallAsync<FlowAssigneeRow>(
            "fn_flow_assignee",
            new Dictionary<string, object?> { ["p_role_ref"] = roleRef },
            cancellationToken).ConfigureAwait(false);

        var row = rows.FirstOrDefault();
        if (row is null)
        {
            return (null, null);
        }

        return (row.Id, row.Name);
    }

    private async Task<List<string>> CurrentIdsAsync(long instanceId, CancellationToken cancellationToken)
    {
        var rows = await data.Table<FlowTaskRow>()
            .Select("activity_id")
            .Filter("instance_id", Operator.Equals, instanceId)
            .Filter("status", Operator.Equals, "TODO")
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);
        return rows.Models.Select(r => r.ActivityId).ToList();
    }

    /// <summary>业务状态映射（角色码 / 实例状态 → 业务状态）；null 表示不投影。</summary>
    private static JsonNode? ToStatusMap(IReadOnlyDictionary<string, string>? customerStatusMap)
        => customerStatusMap is null ? null : JsonUtil.ToNode(customerStatusMap);
}
