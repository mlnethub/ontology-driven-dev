using System.Text.Json.Nodes;
using TechBase.Core.Flow;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Core.Services;

namespace TechBase.Core.Capabilities;

/// <summary>
/// 能力层单点实现：HTTP 端点、MCP 工具、AI 对话工具都从这里取能力，
/// 保证「同一份业务能力，三个入口」而不是三套实现。
/// </summary>
public sealed class CapabilityRegistry(OntologyRegistry ontology) : ICapabilityRegistry
{
    private readonly List<Capability> _capabilities = Build(ontology);

    public IReadOnlyList<Capability> All => _capabilities;

    public Capability? Find(string id)
        => _capabilities.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));

    public IReadOnlyList<Capability> ForUser(UserContext user, bool includeBehaviors)
        => _capabilities
            .Where(c => (includeBehaviors || c.Kind == CapabilityKind.Query)
                        && (string.IsNullOrEmpty(c.PermissionCode) || user.Has(c.PermissionCode)))
            .ToList();

    private static List<Capability> Build(OntologyRegistry ontology)
    {
        var capabilities = new List<Capability>
        {
            new()
            {
                Id = "customer.list",
                Name = "客户查询",
                Kind = CapabilityKind.Query,
                PermissionCode = "customer:query",
                BehaviorRef = "Customer_QueryList",
                Description = "按条件分页查询客户申请列表（编号/名称模糊、状态精确）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["page"] = ("integer", "页码，从 1 开始，默认 1"),
                        ["size"] = ("integer", "每页条数，默认 10，最大 200"),
                        ["customer_no"] = ("string", "客户编号，模糊匹配"),
                        ["customer_name"] = ("string", "客户名称，模糊匹配"),
                        ["status"] = ("string", "审批状态，精确匹配：草稿/待客户经理审批/待部门总经理审批/已通过/已驳回"),
                    }),
                Invoke = async (args, ctx) =>
                {
                    var page = await CustomerService.ListAsync(
                        ctx.Data!,
                        Int(args, "page", 1),
                        Int(args, "size", 10),
                        Str(args, "customer_no"),
                        Str(args, "customer_name"),
                        Str(args, "status"),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return RenderHelper.Table(page.List, ontology, $"共 {page.Total} 条客户申请");
                },
            },
            new()
            {
                Id = "customer.get",
                Name = "客户详情",
                Kind = CapabilityKind.Query,
                PermissionCode = "customer:query",
                BehaviorRef = "Customer_QueryList",
                Description = "按主键取单条客户申请详情。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["id"] = ("integer", "客户申请主键 id"),
                    },
                    "id"),
                Invoke = async (args, ctx) =>
                {
                    var row = await CustomerService.GetAsync(ctx.Data!, Long(args, "id") ?? 0, ctx.CancellationToken)
                        .ConfigureAwait(false);
                    return RenderHelper.Table([row], ontology, $"客户 {row["customer_no"]}");
                },
            },
            new()
            {
                Id = "customer.save_draft",
                Name = "客户申请暂存",
                Kind = CapabilityKind.Behavior,
                PermissionCode = "customer:save",
                BehaviorRef = "Customer_SaveAsDraft",
                Description = "新建一条客户申请草稿（不启动审批流）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["customer_name"] = ("string", "客户名称（必填）"),
                        ["customer_type"] = ("string", "客户类型字典 code（必填）：PERSONAL/ENTERPRISE/GOVERNMENT"),
                        ["customer_level"] = ("string", "客户等级字典 code（必填）：NORMAL/IMPORTANT/STRATEGIC"),
                        ["industry"] = ("string", "所属行业"),
                        ["contact_person"] = ("string", "联系人"),
                        ["contact_phone"] = ("string", "联系电话"),
                        ["address"] = ("string", "客户地址"),
                        ["remark"] = ("string", "备注"),
                    },
                    "customer_name", "customer_type", "customer_level"),
                Invoke = async (args, ctx) =>
                {
                    var row = await CustomerService.CreateDraftAsync(ctx.Data!, ToCustomerInput(args), ctx.User, ctx.CancellationToken)
                        .ConfigureAwait(false);
                    return CapabilityResult.Text($"已暂存客户申请，编号 {row["customer_no"]}（状态：{row["status"]}）。");
                },
            },
            new()
            {
                Id = "customer.submit",
                Name = "客户申请提交",
                Kind = CapabilityKind.Behavior,
                PermissionCode = "customer:submit",
                BehaviorRef = "Customer_Submit",
                Description = "提交草稿并启动客户审批流（客户经理 → 部门总经理）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["id"] = ("integer", "客户申请主键 id"),
                    },
                    "id"),
                Invoke = async (args, ctx) =>
                {
                    var row = await CustomerService.SubmitAsync(
                        ctx.Data!,
                        Long(args, "id") ?? 0,
                        ctx.User,
                        new FlowEngine(ctx.Data!, ontology),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return CapabilityResult.Text($"已提交客户申请 {row["customer_no"]}，当前状态：{row["status"]}。");
                },
            },
            new()
            {
                Id = "customer.withdraw",
                Name = "客户申请撤回",
                Kind = CapabilityKind.Behavior,
                PermissionCode = "customer:submit",
                Description = "撤回尚无人处理的客户申请，流程终止并回到草稿。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["id"] = ("integer", "客户申请主键 id"),
                    },
                    "id"),
                Invoke = async (args, ctx) =>
                {
                    var row = await CustomerService.WithdrawAsync(
                        ctx.Data!,
                        Long(args, "id") ?? 0,
                        ctx.User,
                        new FlowEngine(ctx.Data!, ontology),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return CapabilityResult.Text($"已撤回客户申请 {row["customer_no"]}，当前状态：{row["status"]}。");
                },
            },
            new()
            {
                Id = "workbench.todo",
                Name = "我的待办",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "查询当前用户可处理的审批待办。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["page"] = ("integer", "页码，默认 1"),
                        ["size"] = ("integer", "每页条数，默认 10"),
                    }),
                Invoke = async (args, ctx) =>
                {
                    var page = await WorkbenchService.TodoAsync(
                        ctx.Data!, ctx.User, Int(args, "page", 1), Int(args, "size", 10), ctx.CancellationToken)
                        .ConfigureAwait(false);
                    return RenderHelper.Table(page.List, ontology, $"共 {page.Total} 条待办");
                },
            },
            new()
            {
                Id = "workbench.done",
                Name = "我的已办",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "查询当前用户已处理的审批任务。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["page"] = ("integer", "页码，默认 1"),
                        ["size"] = ("integer", "每页条数，默认 10"),
                    }),
                Invoke = async (args, ctx) =>
                {
                    var page = await WorkbenchService.DoneAsync(
                        ctx.Data!, ctx.User, Int(args, "page", 1), Int(args, "size", 10), ctx.CancellationToken)
                        .ConfigureAwait(false);
                    return RenderHelper.Table(page.List, ontology, $"共 {page.Total} 条已办");
                },
            },
            new()
            {
                Id = "workbench.requested",
                Name = "我的申请",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "查询当前用户发起的客户申请及其流程状态。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["page"] = ("integer", "页码，默认 1"),
                        ["size"] = ("integer", "每页条数，默认 10"),
                    }),
                Invoke = async (args, ctx) =>
                {
                    var page = await WorkbenchService.RequestedAsync(
                        ctx.Data!, ctx.User, Int(args, "page", 1), Int(args, "size", 10), ctx.CancellationToken)
                        .ConfigureAwait(false);
                    return RenderHelper.Table(page.List, ontology, $"共 {page.Total} 条申请");
                },
            },
            new()
            {
                Id = "workbench.approve",
                Name = "审批通过",
                Kind = CapabilityKind.Behavior,
                PermissionCode = string.Empty,
                Description = "通过一条待办审批任务。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["task_id"] = ("integer", "待办任务 id"),
                        ["comment"] = ("string", "审批意见"),
                    },
                    "task_id"),
                Invoke = async (args, ctx) =>
                {
                    await WorkbenchService.ApproveAsync(
                        ctx.Data!,
                        Long(args, "task_id") ?? 0,
                        Str(args, "comment"),
                        ctx.User,
                        new FlowEngine(ctx.Data!, ontology),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return CapabilityResult.Text("已通过该审批任务。");
                },
            },
            new()
            {
                Id = "workbench.reject",
                Name = "审批驳回",
                Kind = CapabilityKind.Behavior,
                PermissionCode = string.Empty,
                Description = "驳回一条待办审批任务。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["task_id"] = ("integer", "待办任务 id"),
                        ["comment"] = ("string", "驳回意见"),
                    },
                    "task_id"),
                Invoke = async (args, ctx) =>
                {
                    await WorkbenchService.RejectAsync(
                        ctx.Data!,
                        Long(args, "task_id") ?? 0,
                        Str(args, "comment"),
                        ctx.User,
                        new FlowEngine(ctx.Data!, ontology),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return CapabilityResult.Text("已驳回该审批任务。");
                },
            },
            new()
            {
                Id = "workbench.return",
                Name = "审批退回",
                Kind = CapabilityKind.Behavior,
                PermissionCode = string.Empty,
                Description = "把待办退回指定活动节点（不填则退回第一个审批节点）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["task_id"] = ("integer", "待办任务 id"),
                        ["comment"] = ("string", "退回意见"),
                        ["target_activity_id"] = ("string", "目标活动节点 id，可空"),
                    },
                    "task_id"),
                Invoke = async (args, ctx) =>
                {
                    await WorkbenchService.ReturnAsync(
                        ctx.Data!,
                        Long(args, "task_id") ?? 0,
                        Str(args, "comment"),
                        Str(args, "target_activity_id"),
                        ctx.User,
                        new FlowEngine(ctx.Data!, ontology),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return CapabilityResult.Text("已退回该审批任务。");
                },
            },
            new()
            {
                Id = "flow.instances",
                Name = "流程实例查询",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "分页查询流程实例（可按状态与业务键过滤）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["page"] = ("integer", "页码，默认 1"),
                        ["size"] = ("integer", "每页条数，默认 10"),
                        ["status"] = ("string", "RUNNING/APPROVED/REJECTED/TERMINATED"),
                        ["keyword"] = ("string", "业务键模糊匹配"),
                    }),
                Invoke = async (args, ctx) =>
                {
                    var page = await FlowService.ListInstancesAsync(
                        ctx.Data!,
                        Int(args, "page", 1),
                        Int(args, "size", 10),
                        Str(args, "status"),
                        Str(args, "keyword"),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return RenderHelper.Table(page.List, ontology, $"共 {page.Total} 个流程实例");
                },
            },
            new()
            {
                Id = "flow.tasks",
                Name = "流程任务查询",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "分页查询流程任务（可按状态过滤）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["page"] = ("integer", "页码，默认 1"),
                        ["size"] = ("integer", "每页条数，默认 10"),
                        ["status"] = ("string", "TODO/DONE/CANCEL"),
                    }),
                Invoke = async (args, ctx) =>
                {
                    var page = await FlowService.ListTasksAsync(
                        ctx.Data!,
                        Int(args, "page", 1),
                        Int(args, "size", 10),
                        Str(args, "status"),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return RenderHelper.Table(page.List, ontology, $"共 {page.Total} 个任务");
                },
            },
            new()
            {
                Id = "meta.dictionaries",
                Name = "数据字典",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "列出全部数据字典项（code + 中文 label），用于解释枚举值含义。",
                InputSchema = ObjectSchema(new Dictionary<string, (string Type, string Description)>()),
                Invoke = (_, _) =>
                {
                    var rows = new List<Dictionary<string, object?>>();
                    foreach (var (typeCode, items) in MetaService.Dictionaries(ontology))
                    {
                        foreach (var item in items)
                        {
                            rows.Add(new Dictionary<string, object?>
                            {
                                ["type_code"] = typeCode,
                                ["code"] = item["code"],
                                ["label"] = item["label"],
                            });
                        }
                    }

                    return Task.FromResult(RenderHelper.Table(rows, ontology, $"共 {rows.Count} 个字典项"));
                },
            },
            new()
            {
                Id = "menu.navigate",
                Name = "功能导航",
                Kind = CapabilityKind.Query,
                PermissionCode = string.Empty,
                Description = "按关键词找到功能页面并给出可点击的跳转动作（不要用它执行写操作）。",
                InputSchema = ObjectSchema(
                    new Dictionary<string, (string Type, string Description)>
                    {
                        ["keyword"] = ("string", "菜单名称关键词，如「客户申请」「我的待办」"),
                    },
                    "keyword"),
                Invoke = async (args, ctx) =>
                {
                    var keyword = Str(args, "keyword") ?? string.Empty;
                    var menus = await MenuService.BuildMenusAsync(ctx.Data!, ctx.User, ctx.CancellationToken)
                        .ConfigureAwait(false);

                    foreach (var directory in menus)
                    {
                        if (directory["children"] is not List<Dictionary<string, object?>> children)
                        {
                            continue;
                        }

                        foreach (var child in children)
                        {
                            var name = Convert.ToString(child["name"]) ?? string.Empty;
                            if (!name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            return CapabilityResult.Action(
                                $"打开「{name}」",
                                Convert.ToString(child["path"]),
                                null,
                                $"位于「{directory["name"]}」菜单下");
                        }
                    }

                    return CapabilityResult.Text($"没有找到名称包含「{keyword}」的菜单。");
                },
            },
        };

        return capabilities;
    }

    private static CustomerInput ToCustomerInput(JsonObject args) => new(
        Str(args, "customer_no"),
        Str(args, "customer_name"),
        Str(args, "customer_type"),
        Str(args, "industry"),
        Str(args, "contact_person"),
        Str(args, "contact_phone"),
        Str(args, "customer_level"),
        Str(args, "address"),
        Str(args, "remark"));

    private static string? Str(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return node.ToString();
    }

    private static long? Long(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return (long)real;
        }

        return value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed) ? parsed : null;
    }

    private static int Int(JsonObject args, string key, int fallback)
    {
        var value = Long(args, key);
        return value is null ? fallback : (int)value.Value;
    }

    private static JsonNode ObjectSchema(
        Dictionary<string, (string Type, string Description)> properties,
        params string[] required)
    {
        var jsonProperties = new JsonObject();
        foreach (var (name, (type, description)) in properties)
        {
            jsonProperties[name] = new JsonObject
            {
                ["type"] = type,
                ["description"] = description,
            };
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = jsonProperties,
        };

        if (required.Length > 0)
        {
            var requiredArray = new JsonArray();
            foreach (var name in required)
            {
                requiredArray.Add(name);
            }

            schema["required"] = requiredArray;
        }

        return schema;
    }
}
