namespace Lucky5.Api.Controllers;

using System.Security.Claims;
using System.Text;
using Lucky5.Api.Models;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;

[ApiController]
[Route("api/Admin")]
public sealed class AdminOperationsController(
    AdminOperationsService operations,
    AgentOperationsRegistry agentRegistry,
    IAdminAuditService auditService) : ControllerBase
{
    [HttpGet("roles/me")]
    public ActionResult<ApiResponse<AdminRoleInfoDto>> GetMyRole()
    {
        var (actor, role) = HttpContext.RequireAdminReadRole(allowTester: true);
        var info = new AdminRoleInfoDto(actor, role, role != "admin", AdminRolePolicy.CapabilitiesFor(role));
        return Ok(ApiResponse<AdminRoleInfoDto>.Ok(info, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("machines/overview")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminMachineOverviewDto>>>> GetMachineOverview(CancellationToken ct)
    {
        HttpContext.RequireAdminReadRole(allowTester: true);
        var rows = await operations.GetMachineOverviewsAsync(ct);
        return Ok(ApiResponse<IReadOnlyList<AdminMachineOverviewDto>>.Ok(rows, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("rounds")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminRoundSummaryDto>>>> ListRounds(
        [FromQuery] int? machineId, [FromQuery] int take, CancellationToken ct)
    {
        HttpContext.RequireAdminReadRole(allowTester: true);
        var rows = await operations.ListRecentRoundsAsync(machineId, take <= 0 ? 50 : take, ct);
        return Ok(ApiResponse<IReadOnlyList<AdminRoundSummaryDto>>.Ok(rows, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("rounds/{roundId:guid}/inspect")]
    public async Task<ActionResult<ApiResponse<AdminRoundInspectorDto>>> InspectRound(Guid roundId, CancellationToken ct)
    {
        HttpContext.RequireAdminReadRole(allowTester: true);
        var inspector = await operations.GetRoundInspectorAsync(roundId, ct);
        return Ok(ApiResponse<AdminRoundInspectorDto>.Ok(inspector, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("qa/actions")]
    public async Task<ActionResult<ApiResponse<AdminQaActionResultDto>>> RunQaAction(
        [FromBody] AdminQaActionRequest request, CancellationToken ct)
    {
        var (actor, role) = RequireAdminWriter();
        var result = await operations.RunQaActionAsync(actor, request, ct);
        var targetType = result.TargetUserId.HasValue ? "user" : "machine";
        var targetId = result.TargetUserId?.ToString("D") ?? result.MachineId?.ToString() ?? "unknown";
        await auditService.AppendAsync(new AdminAuditWriteDto(
            actor,
            role,
            $"qa.{result.Action}",
            targetType,
            targetId,
            MachineId: result.MachineId,
            Outcome: result.Outcome,
            Reason: AgentOperationsRegistry.SanitizeText(request.Reason, 240),
            Metadata: new Dictionary<string, string>
            {
                ["qa_action"] = result.Action,
                ["confirmed"] = "true",
                ["amount"] = result.Amount?.ToString("F0") ?? string.Empty
            }), ct);
        return Ok(ApiResponse<AdminQaActionResultDto>.Ok(result, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("audit/export/redacted")]
    public async Task<IActionResult> ExportRedactedAudit(CancellationToken ct)
    {
        HttpContext.RequireAdminReadRole();
        var records = await auditService.ListRecentAsync(500, ct);
        var profile = MachineProfileRegistry.Active;
        var deployedSha = AdminOperationsService.GetDeployedSha();
        var csv = new StringBuilder("sequence,created_utc,actor_user_id,actor_role,action,target_type,target_id,machine_id,outcome,reason,config_version,rng_version,paytable_version,deployed_sha\r\n");
        foreach (var row in records)
        {
            csv.AppendJoin(',',
                row.SequenceNumber.ToString(),
                row.CreatedUtc.ToString("O"),
                row.ActorUserId.ToString("D"),
                CsvCell.Quote(Redact(row.ActorRole)),
                CsvCell.Quote(Redact(row.Action)),
                CsvCell.Quote(Redact(row.TargetType)),
                CsvCell.Quote(Redact(row.TargetId)),
                row.MachineId?.ToString() ?? string.Empty,
                CsvCell.Quote(Redact(row.Outcome)),
                CsvCell.Quote(Redact(row.Reason)),
                CsvCell.Quote(profile.Version),
                CsvCell.Quote(profile.Rng.VersionId),
                CsvCell.Quote(profile.PaytableVersion),
                CsvCell.Quote(deployedSha));
            csv.Append("\r\n");
        }
        Response.Headers.CacheControl = "no-store";
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "lucky5-audit-redacted.csv");
    }

    [HttpGet("agent-tools/registry")]
    public ActionResult<ApiResponse<AgentRegistryViewDto>> GetAgentRegistry()
    {
        HttpContext.RequireAdminReadRole(allowTester: true);
        return Ok(ApiResponse<AgentRegistryViewDto>.Ok(agentRegistry.GetView(), traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("agent-tools/registry/audit")]
    public ActionResult<ApiResponse<IReadOnlyList<AgentRegistryAuditEventDto>>> GetAgentRegistryAudit()
    {
        HttpContext.RequireAdminReadRole(allowTester: true);
        return Ok(ApiResponse<IReadOnlyList<AgentRegistryAuditEventDto>>.Ok(agentRegistry.ListAudit(), traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("agent-tools/registry/register")]
    public async Task<ActionResult<ApiResponse<AgentRegistryViewDto>>> RegisterAgent(
        [FromBody] AgentRegistrationRequest request, CancellationToken ct)
    {
        var (actor, role) = RequireAdminWriter();
        var view = agentRegistry.Register(actor, request);
        await auditService.AppendAsync(new AdminAuditWriteDto(
            actor,
            role,
            "agent.registry.register",
            "agent_registry",
            AgentOperationsRegistry.SanitizeText(request.AgentId, 64),
            Outcome: "succeeded",
            Reason: $"Agent '{AgentOperationsRegistry.SanitizeText(request.Name, 80)}' registered for branch {AgentOperationsRegistry.SanitizeText(request.Branch, 120)}",
            Metadata: new Dictionary<string, string>
            {
                ["owner"] = AgentOperationsRegistry.SanitizeText(request.Owner, 80),
                ["branch"] = AgentOperationsRegistry.SanitizeText(request.Branch, 120),
                ["commit_sha"] = AgentOperationsRegistry.SanitizeText(request.CommitSha, 40),
                ["task_id"] = AgentOperationsRegistry.SanitizeText(request.TaskId, 80)
            }), ct);
        return Ok(ApiResponse<AgentRegistryViewDto>.Ok(view, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("agent-tools/registry/{agentId}/heartbeat")]
    public async Task<ActionResult<ApiResponse<AgentRegistryViewDto>>> HeartbeatAgent(
        string agentId, [FromBody] AgentHeartbeatRequest? request, CancellationToken ct)
    {
        var (actor, role) = RequireAdminWriter();
        var view = agentRegistry.Heartbeat(actor, agentId, request ?? new AgentHeartbeatRequest());
        await auditService.AppendAsync(new AdminAuditWriteDto(
            actor,
            role,
            "agent.registry.heartbeat",
            "agent_registry",
            AgentOperationsRegistry.SanitizeText(agentId, 64),
            Outcome: "succeeded",
            Reason: "Agent heartbeat and lease renewed"), ct);
        return Ok(ApiResponse<AgentRegistryViewDto>.Ok(view, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("agent-tools/registry/{agentId}/pause")]
    public async Task<ActionResult<ApiResponse<AgentRegistryViewDto>>> PauseAgent(
        string agentId, [FromBody] AgentControlRequest? request, CancellationToken ct)
        => await ControlAgent(agentId, "pause", request?.Reason, ct);

    [HttpPost("agent-tools/registry/{agentId}/resume")]
    public async Task<ActionResult<ApiResponse<AgentRegistryViewDto>>> ResumeAgent(
        string agentId, [FromBody] AgentControlRequest? request, CancellationToken ct)
        => await ControlAgent(agentId, "resume", request?.Reason, ct);

    [HttpPost("agent-tools/registry/{agentId}/stop")]
    public async Task<ActionResult<ApiResponse<AgentRegistryViewDto>>> StopAgent(
        string agentId, [FromBody] AgentControlRequest? request, CancellationToken ct)
        => await ControlAgent(agentId, "stop", request?.Reason, ct);

    private async Task<ActionResult<ApiResponse<AgentRegistryViewDto>>> ControlAgent(
        string agentId, string action, string? reason, CancellationToken ct)
    {
        var (actor, role) = RequireAdminWriter();
        var safeReason = AgentOperationsRegistry.SanitizeText(reason, 240);
        var view = action switch
        {
            "pause" => agentRegistry.Pause(actor, agentId, safeReason),
            "resume" => agentRegistry.Resume(actor, agentId, safeReason),
            "stop" => agentRegistry.Stop(actor, agentId, safeReason),
            _ => throw new ArgumentException("Unsupported agent control action.")
        };
        await auditService.AppendAsync(new AdminAuditWriteDto(
            actor,
            role,
            $"agent.registry.{action}",
            "agent_registry",
            AgentOperationsRegistry.SanitizeText(agentId, 64),
            Outcome: "succeeded",
            Reason: safeReason), ct);
        return Ok(ApiResponse<AgentRegistryViewDto>.Ok(view, traceId: HttpContext.TraceIdentifier));
    }

    private (Guid Actor, string Role) RequireAdminWriter()
    {
        var actor = HttpContext.RequireAdminRole();
        var role = AdminRolePolicy.Normalize(HttpContext.User.FindFirstValue(ClaimTypes.Role));
        return (actor, role);
    }

    private static string Redact(string? value) => AgentOperationsRegistry.SanitizeText(value, 300);
}
