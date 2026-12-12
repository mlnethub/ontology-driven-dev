using System.Globalization;
using Supabase.Postgrest.Interfaces;
using TechBase.Core.Common;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using CountType = Supabase.Postgrest.Constants.CountType;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;

namespace TechBase.Core.Services;

internal static class Paging
{
    public static (int Page, int Size, int Offset) Normalize(int page, int size, int maxSize = 200)
    {
        var normalizedPage = page < 1 ? 1 : page;
        var normalizedSize = size < 1 ? 10 : Math.Min(size, maxSize);
        return (normalizedPage, normalizedSize, (normalizedPage - 1) * normalizedSize);
    }
}

public sealed record CustomerInput(
    string? CustomerNo,
    string? CustomerName,
    string? CustomerType,
    string? Industry,
    string? ContactPerson,
    string? ContactPhone,
    string? CustomerLevel,
    string? Address,
    string? Remark);

/// <summary>
/// 客户申请示例业务。状态机：草稿 → 待客户经理审批 → 待部门总经理审批 → 已通过 / 已驳回。
/// 对齐 techbase 的 customer_service.py，差异：补齐指导书要求的 5 默认字段（created_by/updated_by/flag 逻辑删除）。
///
/// 读走 PostgREST 视图 + 过滤器；写走 SQL 函数 + RPC：
/// 提交（建实例 + 建任务 + 写历史 + 回写申请）与撤回（终止实例 + 回写申请）各自单函数原子。
/// </summary>
public static class CustomerService
{
    public const string FlowCode = "FLOW-CUSTOMER-APPROVAL";
    public const string AggregateRef = "AGG-CUSTOMER-001";

    /// <summary>
    /// 实例状态 / 角色码 → 客户申请状态。
    /// 工作台审批时随流程动作一起落库（fn_flow_complete / fn_flow_return 的 p_customer_status_map），
    /// 保证「流程推进」与「业务状态同步」在同一次提交里完成。
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> CustomerStatusMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["APPROVED"] = "已通过",
            ["REJECTED"] = "已驳回",
            ["CUSTOMER_MANAGER"] = "待客户经理审批",
            ["DEPT_GENERAL_MANAGER"] = "待部门总经理审批",
        };

    public static async Task<PageResult<Dictionary<string, object?>>> ListAsync(
        TenantData data,
        int page,
        int size,
        string? customerNo,
        string? customerName,
        string? status,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);

        IPostgrestTable<CustomerApplicationViewRow> Apply(IPostgrestTable<CustomerApplicationViewRow> table)
        {
            if (!string.IsNullOrWhiteSpace(customerNo))
            {
                table = table.Filter("customer_no", Operator.ILike, $"*{customerNo}*");
            }

            if (!string.IsNullOrWhiteSpace(customerName))
            {
                table = table.Filter("customer_name", Operator.ILike, $"*{customerName}*");
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                table = table.Filter("status", Operator.Equals, status);
            }

            return table;
        }

        var total = await Apply(data.Table<CustomerApplicationViewRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await Apply(data.Table<CustomerApplicationViewRow>())
            .Order("id", Ordering.Descending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models.Select(row => RowMapper.ToRow(row)).ToList();
        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    public static async Task<Dictionary<string, object?>> GetAsync(
        TenantData data,
        long id,
        CancellationToken cancellationToken = default)
    {
        var rows = await data.Table<CustomerApplicationViewRow>()
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var row = rows.Models.FirstOrDefault()
                  ?? throw new BusinessException("客户申请不存在", ErrorCodes.NotFound);
        return RowMapper.ToRow(row);
    }

    public static async Task<Dictionary<string, object?>> CreateDraftAsync(
        TenantData data,
        CustomerInput input,
        UserContext user,
        CancellationToken cancellationToken = default)
    {
        Validate(input);
        var customerNo = string.IsNullOrWhiteSpace(input.CustomerNo) ? GenerateCustomerNo() : input.CustomerNo!;

        var id = await data.ScalarAsync<long>("fn_customer_create_draft", new Dictionary<string, object?>
        {
            ["p_customer_no"] = customerNo,
            ["p_customer_name"] = input.CustomerName,
            ["p_customer_type"] = input.CustomerType,
            ["p_industry"] = input.Industry,
            ["p_contact_person"] = input.ContactPerson,
            ["p_contact_phone"] = input.ContactPhone,
            ["p_customer_level"] = input.CustomerLevel,
            ["p_address"] = input.Address,
            ["p_remark"] = input.Remark,
            ["p_applicant_id"] = user.UserId,
            ["p_applicant_name"] = user.RealName ?? user.Username,
            ["p_user_id"] = user.UserId,
        }).ConfigureAwait(false);

        return await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Dictionary<string, object?>> UpdateDraftAsync(
        TenantData data,
        long id,
        CustomerInput input,
        UserContext user,
        CancellationToken cancellationToken = default)
    {
        Validate(input);
        var current = await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
        var status = Convert.ToString(current["status"]);
        if (status is not ("草稿" or "已驳回"))
        {
            throw new BusinessException($"当前状态「{status}」不允许修改");
        }

        await data.ExecuteAsync("fn_customer_update_draft", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_customer_name"] = input.CustomerName,
            ["p_customer_type"] = input.CustomerType,
            ["p_industry"] = input.Industry,
            ["p_contact_person"] = input.ContactPerson,
            ["p_contact_phone"] = input.ContactPhone,
            ["p_customer_level"] = input.CustomerLevel,
            ["p_address"] = input.Address,
            ["p_remark"] = input.Remark,
            ["p_user_id"] = user.UserId,
        }).ConfigureAwait(false);

        return await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Dictionary<string, object?>> SubmitAsync(
        TenantData data,
        long id,
        UserContext user,
        Flow.FlowEngine engine,
        CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
        var status = Convert.ToString(current["status"]);
        if (status is not ("草稿" or "已驳回"))
        {
            throw new BusinessException($"当前状态「{status}」不允许提交");
        }

        var definition = await engine.GetDefinitionByCodeAsync(FlowCode, cancellationToken).ConfigureAwait(false);
        if (definition is null || definition.Status != 1)
        {
            throw new BusinessException("客户申请审批流程未发布");
        }

        var variables = new Dictionary<string, object?> { ["customer_id"] = id };
        var plan = await engine.PlanStartAsync(definition, variables, user.UserId, cancellationToken).ConfigureAwait(false);

        // 建实例 + 建任务 + 写历史 + 回写申请状态：一次 RPC 原子完成
        await data.ExecuteAsync("fn_customer_submit", new Dictionary<string, object?>
        {
            ["p_application_id"] = id,
            ["p_def_code"] = FlowCode,
            ["p_business_object_refs"] = JsonUtil.ToNode(new[] { AggregateRef }),
            ["p_variables"] = JsonUtil.ToNode(variables),
            ["p_creator_id"] = user.UserId,
            ["p_applicant_id"] = user.UserId,
            ["p_applicant_name"] = user.RealName ?? user.Username,
            ["p_ops"] = plan.Ops,
        }).ConfigureAwait(false);

        return await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Dictionary<string, object?>> WithdrawAsync(
        TenantData data,
        long id,
        UserContext user,
        Flow.FlowEngine engine,
        CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
        var status = Convert.ToString(current["status"]);
        if (status != "待客户经理审批")
        {
            throw new BusinessException("只有待客户经理审批的申请可以撤回");
        }

        // 终止流程实例 + 回写申请状态：一次 RPC 原子完成
        // （流程终止由 fn_customer_withdraw 内部调用 fn_flow_terminate，engine 参数只保留调用方签名）
        _ = engine;
        await data.ExecuteAsync("fn_customer_withdraw", new Dictionary<string, object?>
        {
            ["p_application_id"] = id,
            ["p_operator_id"] = user.UserId,
            ["p_operator_name"] = user.RealName ?? user.Username,
        }).ConfigureAwait(false);

        return await GetAsync(data, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 审批动作完成后，把流程实例状态同步回业务状态。
    /// 工作台审批时已经在流程动作里一起落库，这里保留独立入口（按实例单独同步）。
    /// </summary>
    public static Task SyncStatusFromInstanceAsync(
        TenantData data,
        long instanceId,
        CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_customer_sync_status", new Dictionary<string, object?>
        {
            ["p_instance_id"] = instanceId,
            ["p_status_map"] = JsonUtil.ToNode(CustomerStatusMap),
        });

    private static void Validate(CustomerInput input)
    {
        if (string.IsNullOrWhiteSpace(input.CustomerName)
            || string.IsNullOrWhiteSpace(input.CustomerType)
            || string.IsNullOrWhiteSpace(input.CustomerLevel))
        {
            throw new BusinessException("客户名称、客户类型、客户等级为必填项");
        }
    }

    /// <summary>编号规则沿用 Python 版：CUS + 本地时间到微秒（靠唯一约束兜底）。</summary>
    private static string GenerateCustomerNo()
        => "CUS" + DateTime.Now.ToString("yyyyMMddHHmmssffffff", CultureInfo.InvariantCulture);
}
