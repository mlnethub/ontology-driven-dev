using TechBase.Api.Security;
using TechBase.Core.Flow;
using TechBase.Core.Ontology;
using TechBase.Core.Services;
using TechBase.Shared;

namespace TechBase.Api.Endpoints;

public static class FlowEndpoints
{
    public sealed record TransferInput(long AssigneeId);

    public static void MapFlowEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/flow/definitions", async (HttpContext context, int? page, int? size, string? keyword, CancellationToken ct)
            => ApiResults.Ok(await FlowService.ListDefinitionsAsync(context.GetData(), page ?? 1, size ?? 10, keyword, ct).ConfigureAwait(false)));

        api.MapGet("/flow/definitions/{id:long}", async (long id, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await FlowService.GetDefinitionAsync(context.GetData(), id, ct).ConfigureAwait(false)));

        api.MapGet("/flow/definitions/{id:long}/graph", async (long id, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await FlowService.GetGraphAsync(context.GetData(), id, ct).ConfigureAwait(false)));

        api.MapPost("/flow/definitions", async (FlowDefinitionInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await FlowService.CreateDefinitionAsync(context.GetData(), input, context.GetUser()!, ct).ConfigureAwait(false),
            })).RequirePermission("flow:definition:add");

        api.MapPut("/flow/definitions/{id:long}", async (long id, FlowDefinitionInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(new Dictionary<string, object?>
            {
                ["id"] = await FlowService.UpdateDefinitionAsync(context.GetData(), id, input, ct).ConfigureAwait(false),
            })).RequirePermission("flow:definition:edit");

        api.MapPost("/flow/definitions/{id:long}/publish", async (long id, HttpContext context, CancellationToken ct) =>
        {
            await FlowService.PublishDefinitionAsync(context.GetData(), id, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("flow:definition:publish");

        api.MapGet("/flow/instances", async (HttpContext context, int? page, int? size, string? status, string? keyword, CancellationToken ct)
            => ApiResults.Ok(await FlowService.ListInstancesAsync(context.GetData(), page ?? 1, size ?? 10, status, keyword, ct).ConfigureAwait(false)));

        api.MapGet("/flow/instances/{id:long}", async (long id, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await FlowService.GetInstanceAsync(context.GetData(), id, ct).ConfigureAwait(false)));

        api.MapPut("/flow/instances/{id:long}/terminate", async (long id, HttpContext context, OntologyRegistry ontology, CancellationToken ct) =>
        {
            var user = context.GetUser()!;
            var engine = new FlowEngine(context.GetData(), ontology);
            await engine.TerminateAsync(id, user.UserId, user.RealName ?? user.Username, "管理员强制终止", ct)
                .ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("flow:instance:terminate");

        api.MapGet("/flow/tasks", async (HttpContext context, int? page, int? size, string? status, CancellationToken ct)
            => ApiResults.Ok(await FlowService.ListTasksAsync(context.GetData(), page ?? 1, size ?? 10, status, ct).ConfigureAwait(false)));

        api.MapPut("/flow/tasks/{id:long}/transfer", async (long id, TransferInput input, HttpContext context, OntologyRegistry ontology, CancellationToken ct) =>
        {
            await new FlowEngine(context.GetData(), ontology).TransferAsync(id, input.AssigneeId, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("flow:task:transfer");

        api.MapPut("/flow/tasks/{id:long}/urge", async (long id, HttpContext context, OntologyRegistry ontology, CancellationToken ct) =>
        {
            var user = context.GetUser()!;
            await new FlowEngine(context.GetData(), ontology).UrgeAsync(id, user.UserId, user.RealName ?? user.Username, ct)
                .ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("flow:task:urge");
    }
}

public static class WorkbenchEndpoints
{
    public sealed record ApprovalInput(string? Comment, string? TargetActivityId);

    public static void MapWorkbenchEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/workbench/todo", async (HttpContext context, int? page, int? size, CancellationToken ct)
            => ApiResults.Ok(await WorkbenchService.TodoAsync(context.GetData(), context.GetUser()!, page ?? 1, size ?? 10, ct).ConfigureAwait(false)));

        api.MapGet("/workbench/done", async (HttpContext context, int? page, int? size, CancellationToken ct)
            => ApiResults.Ok(await WorkbenchService.DoneAsync(context.GetData(), context.GetUser()!, page ?? 1, size ?? 10, ct).ConfigureAwait(false)));

        api.MapGet("/workbench/requested", async (HttpContext context, int? page, int? size, CancellationToken ct)
            => ApiResults.Ok(await WorkbenchService.RequestedAsync(context.GetData(), context.GetUser()!, page ?? 1, size ?? 10, ct).ConfigureAwait(false)));

        api.MapPost("/workbench/todo/{id:long}/approve", async (long id, ApprovalInput? input, HttpContext context, OntologyRegistry ontology, CancellationToken ct) =>
        {
            await WorkbenchService.ApproveAsync(
                context.GetData(), id, input?.Comment, context.GetUser()!, new FlowEngine(context.GetData(), ontology), ct)
                .ConfigureAwait(false);
            return ApiResults.Ok();
        });

        api.MapPost("/workbench/todo/{id:long}/reject", async (long id, ApprovalInput? input, HttpContext context, OntologyRegistry ontology, CancellationToken ct) =>
        {
            await WorkbenchService.RejectAsync(
                context.GetData(), id, input?.Comment, context.GetUser()!, new FlowEngine(context.GetData(), ontology), ct)
                .ConfigureAwait(false);
            return ApiResults.Ok();
        });

        api.MapPost("/workbench/todo/{id:long}/return", async (long id, ApprovalInput? input, HttpContext context, OntologyRegistry ontology, CancellationToken ct) =>
        {
            await WorkbenchService.ReturnAsync(
                context.GetData(),
                id,
                input?.Comment,
                input?.TargetActivityId,
                context.GetUser()!,
                new FlowEngine(context.GetData(), ontology),
                ct).ConfigureAwait(false);
            return ApiResults.Ok();
        });
    }
}

public static class CustomerEndpoints
{
    public static void MapCustomerEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/customer", async (
            HttpContext context,
            int? page,
            int? size,
            string? customer_no,
            string? customer_name,
            string? status,
            CancellationToken ct) => ApiResults.Ok(await CustomerService.ListAsync(
                context.GetData(), page ?? 1, size ?? 10, customer_no, customer_name, status, ct).ConfigureAwait(false)));

        api.MapGet("/customer/{id:long}", async (long id, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await CustomerService.GetAsync(context.GetData(), id, ct).ConfigureAwait(false)));

        api.MapPost("/customer/draft", async (CustomerInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await CustomerService.CreateDraftAsync(context.GetData(), input, context.GetUser()!, ct).ConfigureAwait(false)));

        api.MapPut("/customer/{id:long}/draft", async (long id, CustomerInput input, HttpContext context, CancellationToken ct)
            => ApiResults.Ok(await CustomerService.UpdateDraftAsync(context.GetData(), id, input, context.GetUser()!, ct).ConfigureAwait(false)));

        api.MapPost("/customer/{id:long}/submit", async (long id, HttpContext context, OntologyRegistry ontology, CancellationToken ct)
            => ApiResults.Ok(await CustomerService.SubmitAsync(
                context.GetData(), id, context.GetUser()!, new FlowEngine(context.GetData(), ontology), ct).ConfigureAwait(false)));

        api.MapPost("/customer/{id:long}/withdraw", async (long id, HttpContext context, OntologyRegistry ontology, CancellationToken ct)
            => ApiResults.Ok(await CustomerService.WithdrawAsync(
                context.GetData(), id, context.GetUser()!, new FlowEngine(context.GetData(), ontology), ct).ConfigureAwait(false)));
    }
}

public static class MetaEndpoints
{
    public static void MapMetaEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/meta/dictionaries", (OntologyRegistry ontology) => ApiResults.Ok(MetaService.Dictionaries(ontology)));

        api.MapGet("/meta/customer-status", () => ApiResults.Ok(MetaService.CustomerStatus()));

        api.MapGet("/meta/rules", (OntologyRegistry ontology) => ApiResults.Ok(MetaService.Rules(ontology)));
    }
}
