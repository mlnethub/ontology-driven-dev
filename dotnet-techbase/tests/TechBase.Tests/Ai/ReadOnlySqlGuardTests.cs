using Microsoft.Extensions.Options;
using TechBase.Core.Ai;
using TechBase.Core.Ontology;
using TechBase.Shared;
using Xunit;

namespace TechBase.Tests.Ai;

/// <summary>
/// 只读 SQL 守卫的判据（架构文档 §10.2 / §10.3）。全部离线，不连数据库。
/// </summary>
public class ReadOnlySqlGuardTests
{
    private static ReadOnlySqlGuard CreateGuard(int maxRows = 200)
    {
        var registry = new OntologyRegistry
        {
            Domain = "客户管理",
            ApplicationName = "客户管理技术底座",
            BusinessTables = new Dictionary<string, DbTable>(StringComparer.OrdinalIgnoreCase)
            {
                ["customer_application"] = new DbTable("customer_application", "客户申请", [
                    new DbColumn("id", "主键", "Long"),
                    new DbColumn("customer_no", "客户编号", "String"),
                    new DbColumn("customer_name", "客户名称", "String"),
                    new DbColumn("status", "客户状态", "String"),
                    new DbColumn("remark", "备注", "String"),
                    new DbColumn("instance_id", "流程实例ID", "Long"),
                ]),
            },
        };

        return new ReadOnlySqlGuard(registry, Options.Create(new AiOptions { MaxRows = maxRows }));
    }

    [Fact]
    public void Validate_LegalSelect_Passes_AndAppendsLimit()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id, customer_name from customer_application");

        Assert.Contains("customer_application", sql, StringComparison.Ordinal);
        Assert.Contains("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_ExistingLimit_IsNotEnlarged()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id from customer_application limit 5");

        Assert.Contains("limit 5", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_Insert_IsRejected()
    {
        var guard = CreateGuard();

        var ex = Assert.Throws<BusinessException>(() =>
            guard.Validate("insert into customer_application (customer_no) values ('C001')"));

        Assert.Equal(ErrorCodes.SqlRejected, ex.ErrorCode);
        Assert.Contains("请通过系统固定业务页面执行对应操作", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Update_IsRejected()
    {
        var guard = CreateGuard();

        Assert.Throws<BusinessException>(() =>
            guard.Validate("update customer_application set status = '已通过' where id = 1"));
    }

    [Fact]
    public void Validate_MultipleStatements_AreRejected()
    {
        var guard = CreateGuard();

        var ex = Assert.Throws<BusinessException>(() =>
            guard.Validate("select id from customer_application; select id from customer_application"));

        Assert.Contains("多语句", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_TableOutsideWhitelist_IsRejected()
    {
        var guard = CreateGuard();

        var ex = Assert.Throws<BusinessException>(() => guard.Validate("select * from secret_table"));

        Assert.Contains("不在只读白名单内", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_KeywordInsideStringLiteral_IsNotRejected()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id from customer_application where remark = '待客户经理审批'");

        Assert.Contains("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_SelectLiteralOfKeyword_IsNotRejected()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select 'insert' as marker from customer_application");

        Assert.Contains("marker", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_CommentedKeyword_IsNotRejected()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id from customer_application -- drop table customer_application");

        Assert.Contains("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_WithCte_Passes()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("with t as (select id, customer_name from customer_application) select * from t");

        Assert.Contains("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_TechbaseSchemaPrefix_Passes()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id from techbase.customer_application");

        Assert.Contains("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_PublicSchemaPrefix_IsRejected()
    {
        // 业务对象只在 techbase schema；public 是 Supabase 自带 schema，不该被 AI 只读查询碰到
        var guard = CreateGuard();

        Assert.Throws<BusinessException>(() => guard.Validate("select id from public.customer_application"));
    }

    [Fact]
    public void Validate_OtherSchema_IsRejected()
    {
        var guard = CreateGuard();

        Assert.Throws<BusinessException>(() => guard.Validate("select * from pg_catalog.pg_tables"));
    }

    [Fact]
    public void Validate_NonSelect_IsRejected()
    {
        var guard = CreateGuard();

        Assert.Throws<BusinessException>(() => guard.Validate("truncate table customer_application"));
    }

    [Fact]
    public void Validate_EmptySql_IsRejected()
    {
        var guard = CreateGuard();

        Assert.Throws<BusinessException>(() => guard.Validate("   "));
    }

    [Fact]
    public void Validate_TrailingSemicolon_IsStripped()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id from customer_application;");

        Assert.DoesNotContain(";", sql, StringComparison.Ordinal);
        Assert.Contains("limit 200", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_SystemTable_IsAllowed()
    {
        var guard = CreateGuard();

        var sql = guard.Validate("select id, activity_name from flow_task");

        Assert.Contains("flow_task", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void MaskApiKey_NeverReturnsPlainText()
    {
        var masked = AiConfigService.MaskApiKey("sk-1234567890abcdef");

        Assert.DoesNotContain("1234567890", masked, StringComparison.Ordinal);
        Assert.StartsWith("sk-", masked, StringComparison.Ordinal);
        Assert.EndsWith("cdef", masked, StringComparison.Ordinal);
        Assert.Equal("sk-" + new string('*', 12) + "cdef", masked);
    }

    [Fact]
    public void MaskApiKey_ShortKey_IsFullyMasked()
    {
        Assert.Equal("*****", AiConfigService.MaskApiKey("abcde"));
        Assert.Equal(string.Empty, AiConfigService.MaskApiKey(string.Empty));
    }
}
