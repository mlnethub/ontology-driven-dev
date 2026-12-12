using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using TechBase.Core.Ai;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Shared;
using Xunit;

namespace TechBase.Tests.Ai;

/// <summary>
/// 系统提示词判据（架构文档 §9.4 / §9.5）：四类业务语义缺一不可，且必须带 NL2SQL 硬规则。
/// 全部离线，不连数据库。
/// </summary>
public class AiPromptBuilderTests
{
    private static OntologyRegistry CreateRegistry() => new()
    {
        Domain = "客户管理",
        ApplicationName = "客户管理技术底座",
        Aggregates = new Dictionary<string, OntologyAggregate>(StringComparer.Ordinal)
        {
            ["AGG-CUSTOMER-001"] = new OntologyAggregate(
                "AGG-CUSTOMER-001",
                "客户",
                "Customer",
                "customer_application",
                "客户申请登记对象",
                ["草稿", "待客户经理审批", "已通过", "已驳回"],
                [
                    new OntologyAttribute("customerNo", "客户编号", "String", true, null, null, [], null),
                    new OntologyAttribute("customerName", "客户名称", "String", true, null, null, [], null),
                ],
                []),
        },
        DataDictionaries = new Dictionary<string, DataDictionary>(StringComparer.Ordinal)
        {
            ["DICT-CUSTOMER-LEVEL"] = new DataDictionary("DICT-CUSTOMER-LEVEL", "客户等级", [
                new DictionaryType("CUSTOMER_LEVEL", "客户等级", [
                    new DictItem("A", "重点客户", true, 1),
                    new DictItem("B", "普通客户", true, 2),
                ]),
            ]),
        },
        Behaviors = new Dictionary<string, OntologyBehavior>(StringComparer.Ordinal)
        {
            ["BEH-CUSTOMER-SUBMIT"] = new OntologyBehavior(
                "BEH-CUSTOMER-SUBMIT", "提交客户申请", "COMMAND", "AGG-CUSTOMER-001", "提交客户申请单", []),
        },
        Rules = new Dictionary<string, OntologyRule>(StringComparer.Ordinal)
        {
            ["RULE-001"] = new OntologyRule("RULE-001", "客户编号必填", "VALIDATION", "客户编号必填", "customerNo != null", []),
        },
        Flows = new Dictionary<string, OntologyFlow>(StringComparer.Ordinal)
        {
            ["FLOW-001"] = new OntologyFlow("FLOW-001", "客户申请审批流", "APPROVAL", "客户申请审批", ["SALES"], null, "a1", ["a2"], null),
        },
        Menus = new List<MenuNode>
        {
            new MenuNode("menu-customer", "客户管理", "frmCustomerApply", [
                new MenuNode("menu-customer-apply", "客户申请", "frmCustomerApply", []),
            ]),
        },
        BusinessTables = new Dictionary<string, DbTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["customer_application"] = new DbTable("customer_application", "客户申请", [
                new DbColumn("id", "主键", "Long"),
                new DbColumn("customer_no", "客户编号", "String"),
                new DbColumn("customer_name", "客户名称", "String"),
                new DbColumn("instance_id", "流程实例ID", "Long"),
            ]),
        },
    };

    private static FakeCapabilityRegistry CreateCapabilities() => new([
        new Capability
        {
            Id = "customer.list",
            Name = "客户列表",
            Kind = CapabilityKind.Query,
            PermissionCode = "customer:read",
            Description = "查询客户申请列表",
            InputSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["keyword"] = new JsonObject { ["type"] = "string", ["description"] = "客户名称关键词" },
                },
            },
            Invoke = (_, _) => Task.FromResult(CapabilityResult.Text("ok")),
        },
        new Capability
        {
            Id = "customer.submit",
            Name = "提交客户申请",
            Kind = CapabilityKind.Behavior,
            PermissionCode = "customer:write",
            Description = "提交客户申请单",
            InputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Invoke = (_, _) => Task.FromResult(CapabilityResult.Text("ok")),
        },
    ]);

    private static UserContext CreateUser() => new()
    {
        UserId = 1,
        Username = "tester",
        RealName = "测试用户",
        RoleCodes = ["SALES"],
        Permissions = new HashSet<string>(StringComparer.Ordinal) { "customer:read" },
    };

    private static AiPromptBuilder CreateBuilder() => new(
        CreateRegistry(),
        CreateCapabilities(),
        Options.Create(new AiOptions { MaxRows = 200 }));

    [Fact]
    public void Build_ContainsAllFourSemanticSections()
    {
        var prompt = CreateBuilder().Build(CreateUser());

        // ① 业务域概述
        Assert.Contains("业务域概述", prompt, StringComparison.Ordinal);
        Assert.Contains("客户管理", prompt, StringComparison.Ordinal);
        Assert.Contains("草稿 → 待客户经理审批 → 已通过 → 已驳回", prompt, StringComparison.Ordinal);

        // ② 本体模型语义
        Assert.Contains("本体模型语义", prompt, StringComparison.Ordinal);
        Assert.Contains("客户编号(customer_no)", prompt, StringComparison.Ordinal);
        Assert.Contains("BEH-CUSTOMER-SUBMIT", prompt, StringComparison.Ordinal);
        Assert.Contains("RULE-001", prompt, StringComparison.Ordinal);
        Assert.Contains("FLOW-001", prompt, StringComparison.Ordinal);
        Assert.Contains("重点客户", prompt, StringComparison.Ordinal);
        Assert.Contains("客户申请", prompt, StringComparison.Ordinal);

        // ③ 只读 API 能力清单
        Assert.Contains("只读 API 能力清单", prompt, StringComparison.Ordinal);
        Assert.Contains("customer_list", prompt, StringComparison.Ordinal);
        Assert.Contains("readonly_sql_query", prompt, StringComparison.Ordinal);

        // ④ 完整数据库表结构
        Assert.Contains("完整数据库表结构", prompt, StringComparison.Ordinal);
        Assert.Contains("customer_application", prompt, StringComparison.Ordinal);
        Assert.Contains("customer_name（客户名称", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ContainsRelationNotes()
    {
        var prompt = CreateBuilder().Build(CreateUser());

        Assert.Contains("customer_application.instance_id → flow_instance.id", prompt, StringComparison.Ordinal);
        Assert.Contains("flow_task.instance_id → flow_instance.id", prompt, StringComparison.Ordinal);
        Assert.Contains("flow_instance.def_id → flow_definition.id", prompt, StringComparison.Ordinal);
        Assert.Contains("flow_task.assignee_id → sys_user.id", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ContainsNl2SqlHardRule()
    {
        var prompt = CreateBuilder().Build(CreateUser());

        Assert.Contains("readonly_sql_query", prompt, StringComparison.Ordinal);
        Assert.Contains("必须由你自己构造只读 SQL", prompt, StringComparison.Ordinal);
        Assert.Contains("禁止使用返回固定列的查询 / 报表工具", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ContainsSecurityBoundaryAndRenderProtocol()
    {
        var prompt = CreateBuilder().Build(CreateUser());

        Assert.Contains("只读安全边界", prompt, StringComparison.Ordinal);
        Assert.Contains(ChatEvent.ReadOnlyDeniedText, prompt, StringComparison.Ordinal);
        Assert.Contains("渲染协议约定", prompt, StringComparison.Ordinal);
        Assert.Contains("chart_type", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ExcludesWriteCapability_WhenBehaviorsNotIncluded()
    {
        var prompt = CreateBuilder().Build(CreateUser(), includeBehaviors: false);

        Assert.Contains("customer_list", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("customer_submit", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_IncludesWriteCapability_WhenBehaviorsIncluded()
    {
        var prompt = CreateBuilder().Build(CreateUser(), includeBehaviors: true);

        Assert.Contains("customer_submit", prompt, StringComparison.Ordinal);
    }

    private sealed class FakeCapabilityRegistry : ICapabilityRegistry
    {
        private readonly List<Capability> _capabilities;

        public FakeCapabilityRegistry(List<Capability> capabilities) => _capabilities = capabilities;

        public IReadOnlyList<Capability> All => _capabilities;

        public Capability? Find(string id) => _capabilities.FirstOrDefault(c => c.Id == id);

        public IReadOnlyList<Capability> ForUser(UserContext user, bool includeBehaviors)
            => includeBehaviors ? _capabilities : _capabilities.Where(c => c.Kind != CapabilityKind.Behavior).ToList();
    }
}
