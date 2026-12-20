using System.Globalization;
using System.Text;
using Lucky5.Api.Models;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Interfaces;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Lucky5.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;

namespace Lucky5.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AgentController(IAgentService agents, IAuthService auth, IDataStore store,
    OperatorCreditService credits, IAdminAuditService audit) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AgentDto>>>> GetAgents(CancellationToken ct)
    {
        var (actor, role) = HttpContext.RequireAgentOrAdminRole();
        var list = await agents.GetAgentsAsync(ct);
        if (!role.Equals("admin", StringComparison.OrdinalIgnoreCase))
        {
            var agent = await store.GetAgentByUserIdAsync(actor);
            list = agent is { IsActive: true } ? list.Where(row => row.Id == agent.Id).ToArray() : [];
        }
        return Result(list);
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<AgentDto>>> CreateAgent([FromBody] CreateAgentRequest request, CancellationToken ct)
    {
        var admin = HttpContext.RequireAdminRole();
        var agent = await store.ExecuteAtomicallyAsync(async () =>
        {
            var created = await agents.CreateAgentAsync(request, ct);
            await audit.AppendAsync(new AdminAuditWriteDto(admin, "admin", "agent.create", "agent", created.Id.ToString()), ct);
            return created;
        }, ct);
        Response.Headers.CacheControl = "no-store";
        return Result(agent);
    }

    [HttpPost("{agentId:int}/load-credit")]
    public async Task<ActionResult<ApiResponse<OperatorCreditReceipt>>> LoadCredit(
        int agentId, [FromBody] CreditRequest request, CancellationToken ct)
        => Result(await credits.FundPoolAsync(HttpContext.RequireAdminRole(), agentId, request.RequestId, request.Amount, request.Reason, ct));

    [HttpPost("{agentId:int}/users/{userId:guid}/transfer")]
    public async Task<ActionResult<ApiResponse<OperatorCreditReceipt>>> Transfer(
        int agentId, Guid userId, [FromBody] CreditRequest request, CancellationToken ct)
        => Result(await credits.TransferAsync(HttpContext.RequireAgentOrAdminRole().UserId, agentId, userId,
            request.RequestId, request.Amount, request.Reason, ct));

    [HttpGet("{agentId:int}/credits")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<OperatorCreditReceipt>>>> ListCredits(int agentId,
        [FromQuery] OperatorCreditQuery filter, [FromQuery] int take = 50)
        => Result(await credits.ListAsync(HttpContext.RequireAgentOrAdminRole().UserId, agentId, take, filter));

    [HttpGet("{agentId:int}/credits.csv")]
    public async Task<IActionResult> ExportCredits(int agentId, [FromQuery] OperatorCreditQuery filter)
    {
        var rows = await credits.ListAsync(HttpContext.RequireAgentOrAdminRole().UserId, agentId, 200, filter);
        var csv = new StringBuilder("timestamp,actor,receipt,player,pool_delta,wallet_delta,operator_delta,pool_balance,wallet_balance,reason\r\n");
        foreach (var receipt in rows)
        {
            var invariant = CultureInfo.InvariantCulture;
            csv.AppendJoin(',', receipt.CreatedUtc.ToString("O", invariant), receipt.ActorId.ToString("D"),
                receipt.RequestId.ToString("D"), receipt.PlayerId?.ToString("D") ?? "",
                receipt.PoolDelta.ToString(invariant), receipt.WalletDelta.ToString(invariant),
                receipt.OperatorFundingDelta.ToString(invariant), receipt.PoolBalance.ToString(invariant),
                receipt.WalletBalance?.ToString(invariant) ?? "", CsvCell.Quote(receipt.Reason));
            csv.Append("\r\n");
        }
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "lucky5-credit-statement.csv");
    }

    [HttpGet("{agentId:int}/credits/reconciliation")]
    public async Task<ActionResult<ApiResponse<OperatorPoolReconciliation>>> Reconcile(int agentId,
        [FromQuery] DateTimeOffset from, [FromQuery] DateTimeOffset until, CancellationToken ct)
        => Result(await credits.ReconcileAsync(HttpContext.RequireAgentOrAdminRole().UserId, agentId, from, until, ct));

    [HttpPost("{agentId:int}/credits/reverse")]
    public async Task<ActionResult<ApiResponse<OperatorCreditReceipt>>> Reverse(
        int agentId, [FromBody] CreditReversalRequest request, CancellationToken ct)
        => Result(await credits.ReverseAsync(HttpContext.RequireAdminRole(), agentId, request.OriginalActorId,
            request.OriginalRequestId, request.RequestId, request.Reason, ct));

    [HttpPost("{agentId:int}/assign-user/{assignUserId:guid}")]
    public async Task<ActionResult<ApiResponse<object>>> AssignUser(int agentId, Guid assignUserId, CancellationToken ct)
    {
        var admin = HttpContext.RequireAdminRole();
        await store.ExecuteAtomicallyAsync(async () =>
        {
            var previous = (await store.GetUserByIdAsync(assignUserId))?.AgentId;
            await agents.AssignUserToAgentAsync(assignUserId, agentId, ct);
            await audit.AppendAsync(new AdminAuditWriteDto(admin, "admin", "user.assign_agent", "user", assignUserId.ToString("D"),
                Metadata: new Dictionary<string, string>
                {
                    ["previousAgentId"] = previous?.ToString() ?? "",
                    ["agentId"] = agentId.ToString()
                }), ct);
            return true;
        }, ct);
        return Result<object>(new { assigned = true });
    }

    [HttpGet("{agentId:int}/users")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminUserDto>>>> GetUsersByAgent(int agentId, CancellationToken ct)
    {
        var (actor, _) = HttpContext.RequireAgentOrAdminRole();
        await credits.RequireOperatorAsync(actor, agentId, adminOnly: false);
        return Result(await agents.GetUsersByAgentAsync(agentId, ct));
    }

    [HttpPost("create-user")]
    public async Task<ActionResult<ApiResponse<object>>> CreateUserUnderAgent([FromBody] SignupRequest request, CancellationToken ct)
    {
        var (actor, role) = HttpContext.RequireAgentOrAdminRole();
        var agentId = role.Equals("admin", StringComparison.OrdinalIgnoreCase)
            ? request.AgentId
            : (await store.GetAgentByUserIdAsync(actor))?.Id;
        var profile = await store.ExecuteAtomicallyAsync(async () =>
        {
            if (agentId is not int target || await store.GetAgentByIdAsync(target) is not { IsActive: true })
                throw new UnauthorizedAccessException("An active agent is required");
            await credits.RequireOperatorAsync(actor, target, adminOnly: false);
            var created = await auth.RegisterWithProfileAsync(request with { AgentId = target }, "player", ct);
            await audit.AppendAsync(new AdminAuditWriteDto(actor, role, "user.assign_agent", "user",
                created.UserId.ToString("D"), Metadata: new Dictionary<string, string>
                {
                    ["previousAgentId"] = "",
                    ["agentId"] = target.ToString()
                }), ct);
            return created;
        }, ct);
        return Result<object>(new { profile });
    }

    private ActionResult<ApiResponse<T>> Result<T>(T data)
        => Ok(ApiResponse<T>.Ok(data, traceId: HttpContext.TraceIdentifier));

    public sealed record CreditRequest(Guid RequestId, decimal Amount, string Reason);
    public sealed record CreditReversalRequest(Guid RequestId, Guid OriginalActorId, Guid OriginalRequestId, string Reason);
}
