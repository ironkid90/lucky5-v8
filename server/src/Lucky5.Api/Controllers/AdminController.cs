namespace Lucky5.Api.Controllers;

using Lucky5.Api.Models;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Microsoft.AspNetCore.Mvc;

[ApiController]
[Route("api/[controller]")]
public sealed class AdminController(
    IAdminService adminService,
    IAdminAuditService auditService,
    ICabinetDeviceAuthService cabinetDeviceAuthService,
    Lucky5.Application.Interfaces.IDataStore store,
    Lucky5.Infrastructure.Services.OperatorCreditService operatorCredits) : ControllerBase
{
    [HttpGet("dashboard")]
    public async Task<ActionResult<ApiResponse<AdminDashboardDto>>> GetDashboard(CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var dashboard = await adminService.GetDashboardAsync(cancellationToken);
        return Ok(ApiResponse<AdminDashboardDto>.Ok(dashboard, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("audit")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminAuditEntryDto>>>> ListAudit(
        [FromQuery] AdminAuditQuery filter, [FromQuery] int take, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var records = await auditService.ListRecentAsync(take <= 0 ? 100 : take, cancellationToken, filter);
        return Ok(ApiResponse<IReadOnlyList<AdminAuditEntryDto>>.Ok(records, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("audit.csv")]
    public async Task<IActionResult> ExportAudit([FromQuery] AdminAuditQuery filter, CancellationToken ct)
    {
        HttpContext.RequireAdminRole();
        var records = await auditService.ListRecentAsync(500, ct, filter);
        if (records.Count == 500)
            Response.Headers["X-Next-Audit-Before-Sequence"] = records[^1].SequenceNumber.ToString();
        var csv = new System.Text.StringBuilder("sequence,created_utc,actor,role,action,target_type,target,machine,outcome,reason\r\n");
        foreach (var row in records)
        {
            csv.AppendJoin(',', row.SequenceNumber.ToString(), row.CreatedUtc.ToString("O"), row.ActorUserId.ToString("D"),
                CsvCell.Quote(row.ActorRole), CsvCell.Quote(row.Action), CsvCell.Quote(row.TargetType), CsvCell.Quote(row.TargetId),
                row.MachineId?.ToString() ?? "", CsvCell.Quote(row.Outcome), CsvCell.Quote(row.Reason));
            csv.Append("\r\n");
        }
        return File(System.Text.Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "lucky5-audit.csv");
    }

    [HttpGet("users")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminUserDto>>>> ListUsers(CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var users = await adminService.ListUsersAsync(cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<AdminUserDto>>.Ok(users, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("users/search")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminUserDto>>>> SearchUsers([FromQuery] string q, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        if (string.IsNullOrWhiteSpace(q)) return BadRequest(ApiResponse<IReadOnlyList<AdminUserDto>>.Fail("Query parameter 'q' is required", traceId: HttpContext.TraceIdentifier));
        var users = await adminService.SearchUsersAsync(q, cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<AdminUserDto>>.Ok(users, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("users/{userId:guid}")]
    public async Task<ActionResult<ApiResponse<AdminUserDto>>> GetUser(Guid userId, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var user = await adminService.GetUserAsync(userId, cancellationToken);
        return Ok(ApiResponse<AdminUserDto>.Ok(user, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("users/{userId:guid}/detail")]
    public async Task<ActionResult<ApiResponse<AdminUserDetailDto>>> GetUserDetail(Guid userId, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var user = await adminService.GetUserDetailAsync(userId, cancellationToken);
        return Ok(ApiResponse<AdminUserDetailDto>.Ok(user, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("users/create")]
    public async Task<ActionResult<ApiResponse<AdminUserDto>>> CreateUser([FromBody] AdminCreateUserRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(ApiResponse<AdminUserDto>.Fail("Username and Password are required", traceId: HttpContext.TraceIdentifier));

        var user = await store.ExecuteAtomicallyAsync(async () =>
        {
            var changed = await adminService.CreateUserAsync(adminId, request, cancellationToken);
            await auditService.AppendAsync(new AdminAuditWriteDto(
                adminId,
                "admin",
                "user.create",
                "user",
                changed.UserId.ToString("N"),
                Outcome: "succeeded",
                Reason: $"Created user {changed.Username} with role {changed.Role}",
                Metadata: new Dictionary<string, string> { { "username", changed.Username }, { "role", changed.Role } }), cancellationToken);
            if (changed.AgentId is int agentId)
                await auditService.AppendAsync(new AdminAuditWriteDto(adminId, "admin", "user.assign_agent", "user",
                    changed.UserId.ToString("D"), Metadata: new Dictionary<string, string>
                    {
                        ["previousAgentId"] = "",
                        ["agentId"] = agentId.ToString()
                    }), cancellationToken);
            return changed;
        }, cancellationToken);

        return Ok(ApiResponse<AdminUserDto>.Ok(user, traceId: HttpContext.TraceIdentifier));
    }

    public sealed record SetRoleRequest(string Role);

    [HttpPost("users/{userId:guid}/role")]
    public async Task<ActionResult<ApiResponse<AdminUserDto>>> SetUserRole(Guid userId, [FromBody] SetRoleRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        if (string.IsNullOrWhiteSpace(request.Role))
            return BadRequest(ApiResponse<AdminUserDto>.Fail("Role is required", traceId: HttpContext.TraceIdentifier));

        var user = await store.ExecuteAtomicallyAsync(async () =>
        {
            var changed = await adminService.SetUserRoleAsync(adminId, userId, request.Role, cancellationToken);
            await auditService.AppendAsync(new AdminAuditWriteDto(
                adminId,
                "admin",
                "user.set_role",
                "user",
                userId.ToString("N"),
                Outcome: "succeeded",
                Reason: $"Set user role to {request.Role}",
                Metadata: new Dictionary<string, string> { { "role", request.Role } }), cancellationToken);
            return changed;
        }, cancellationToken);

        return Ok(ApiResponse<AdminUserDto>.Ok(user, traceId: HttpContext.TraceIdentifier));
    }

    public sealed record BulkAssignAgentRequest(IReadOnlyList<Guid> UserIds, int? AgentId);
    public sealed record ForceEndSessionRequest(int MachineId);

    [HttpPost("users/assign-agent")]
    public async Task<ActionResult<ApiResponse<int>>> BulkAssignAgent([FromBody] BulkAssignAgentRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        if (request.UserIds == null || request.UserIds.Count == 0)
            return BadRequest(ApiResponse<int>.Fail("UserIds array cannot be empty", traceId: HttpContext.TraceIdentifier));

        var targets = request.UserIds.Distinct().ToArray();
        var count = await store.ExecuteAtomicallyAsync(async () =>
        {
            var previous = new Dictionary<Guid, int?>();
            foreach (var target in targets)
                previous[target] = (await store.GetUserByIdAsync(target))?.AgentId;
            await adminService.BulkAssignAgentAsync(adminId, new Application.Requests.BulkAssignAgentRequest(targets, request.AgentId), cancellationToken);
            foreach (var target in targets)
                await auditService.AppendAsync(new AdminAuditWriteDto(adminId, "admin", "user.assign_agent", "user", target.ToString("D"),
                    Metadata: new Dictionary<string, string>
                    {
                        ["previousAgentId"] = previous[target]?.ToString() ?? "",
                        ["agentId"] = request.AgentId?.ToString() ?? ""
                    }), cancellationToken);
            return targets.Length;
        }, cancellationToken);

        return Ok(ApiResponse<int>.Ok(count, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("agents/summary")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AgentSummaryDto>>>> GetAgentsSummary(CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var summaries = await adminService.GetAgentsSummaryAsync(cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<AgentSummaryDto>>.Ok(summaries, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("users/credit")]
    public async Task<ActionResult<ApiResponse<WalletLedgerEntryDto>>> Credit([FromBody] AdminCreditRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var receipt = await operatorCredits.AdjustWalletAsync(adminId, request.TargetUserId,
            request.RequestId ?? Guid.NewGuid(), request.Amount, request.Reason, cancellationToken);
        var dto = new WalletLedgerEntryDto(receipt.RequestId, receipt.WalletDelta, receipt.WalletBalance!.Value,
            "OperatorAdjustment", receipt.RequestId.ToString("N"), receipt.CreatedUtc);
        return Ok(ApiResponse<WalletLedgerEntryDto>.Ok(dto, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPut("users/{userId:guid}")]
    public async Task<ActionResult<ApiResponse<AdminUserDto>>> UpdateUser(Guid userId,
        [FromBody] AdminUpdateUserRequest request, CancellationToken ct)
    {
        var actor = HttpContext.RequireAdminRole();
        var changed = await store.ExecuteAtomicallyAsync(async () =>
        {
            var user = await adminService.UpdateUserAsync(actor, request with { UserId = userId }, ct);
            await auditService.AppendAsync(new AdminAuditWriteDto(actor, "admin", "user.update", "user", userId.ToString("D")), ct);
            return user;
        }, ct);
        return Ok(ApiResponse<AdminUserDto>.Ok(changed, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("users/{userId:guid}/status")]
    public async Task<ActionResult<ApiResponse<AdminUserDto>>> SetAccountStatus(Guid userId,
        [FromBody] ChangeAccountStatusRequest request, CancellationToken ct)
    {
        var actor = HttpContext.RequireAdminRole();
        if (actor == userId || string.IsNullOrWhiteSpace(request.Reason))
            throw new InvalidOperationException("Choose another account and provide a reason");
        var updated = await store.ExecuteAtomicallyAsync(async () =>
        {
            var account = await store.GetUserByIdAsync(userId) ?? throw new KeyNotFoundException("User not found");
            account.IsActive = request.IsActive;
            await store.UpdateUserAsync(account);
            var agent = await store.GetAgentByUserIdAsync(userId);
            if (agent is not null)
            {
                agent.IsActive = request.IsActive;
                await store.UpdateAgentAsync(agent);
            }
            await auditService.AppendAsync(new AdminAuditWriteDto(actor, "admin",
                request.IsActive ? "user.activate" : "user.suspend", "user", userId.ToString("D"), Reason: request.Reason), ct);
            return await adminService.GetUserAsync(userId, ct);
        }, ct);
        return Ok(ApiResponse<AdminUserDto>.Ok(updated, traceId: HttpContext.TraceIdentifier));
    }

    public sealed record ChangeAccountStatusRequest(bool IsActive, string Reason);

    [HttpGet("rounds/{roundId:guid}/replay")]
    public async Task<ActionResult<ApiResponse<object>>> ReplayCompletedRound(Guid roundId, CancellationToken ct)
    {
        var actor = HttpContext.RequireAdminRole();
        var round = await store.GetRoundAsync(roundId) ?? throw new KeyNotFoundException("Round not found");
        if (!round.IsCompleted || round.OutstandingAward > 0 || round.CleanRoomState is not { } state)
            throw new InvalidOperationException("Only completed, settled hands can be replayed");
        var initial = Lucky5.Domain.Game.CleanRoom.FiveCardDrawState.Create(state.SeedToken, state.Deck,
            Lucky5.Domain.Game.CleanRoom.FiveCardDrawEngine.ParseCards(round.InitialCards.Select(card => card.Code)));
        var held = Lucky5.Domain.Game.CleanRoom.FiveCardDrawEngine.Reduce(initial,
            new Lucky5.Domain.Game.CleanRoom.RoundAction(Lucky5.Domain.Game.CleanRoom.RoundActionKind.SetHoldMask, HoldMask: state.Held));
        var replayed = Lucky5.Domain.Game.CleanRoom.FiveCardDrawEngine.Reduce(held,
            new Lucky5.Domain.Game.CleanRoom.RoundAction(Lucky5.Domain.Game.CleanRoom.RoundActionKind.Draw));
        await auditService.AppendAsync(new AdminAuditWriteDto(actor, "admin", "round.replay", "round", roundId.ToString("D")), ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            round.RoundId, round.MachineId, round.RulesVersion, round.BetAmount,
            round.OriginalWinAmount, round.SettledAmount, round.JackpotWinAmount, round.InitialCards, round.FinalCards,
            Matches = replayed.Hand.Select(card => card.ToLegacyPokerCard().Code).SequenceEqual(round.FinalCards.Select(card => card.Code))
        }, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("cabinet-devices")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<CabinetDeviceDto>>>> ListCabinetDevices(CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var devices = await cabinetDeviceAuthService.ListDevicesAsync(cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<CabinetDeviceDto>>.Ok(devices, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("cabinet-devices/{deviceId:guid}")]
    public async Task<ActionResult<ApiResponse<CabinetDeviceDto>>> GetCabinetDevice(Guid deviceId, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var device = await cabinetDeviceAuthService.GetDeviceAsync(deviceId, cancellationToken);
        return Ok(ApiResponse<CabinetDeviceDto>.Ok(device, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("cabinet-devices")]
    public async Task<ActionResult<ApiResponse<CabinetDeviceProvisioningDto>>> ProvisionCabinetDevice([FromBody] ProvisionCabinetDeviceRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var result = await cabinetDeviceAuthService.ProvisionDeviceAsync(adminId, request, cancellationToken);
        return Ok(ApiResponse<CabinetDeviceProvisioningDto>.Ok(result, "Cabinet device provisioned; store the one-time secret securely", HttpContext.TraceIdentifier));
    }

    [HttpPost("cabinet-devices/{deviceId:guid}/revoke")]
    public async Task<ActionResult<ApiResponse<CabinetDeviceDto>>> RevokeCabinetDevice(Guid deviceId, [FromBody] RevokeCabinetDeviceRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var device = await cabinetDeviceAuthService.RevokeDeviceAsync(adminId, deviceId, request, cancellationToken);
        return Ok(ApiResponse<CabinetDeviceDto>.Ok(device, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("machines")]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<AdminMachineDto>>>> ListMachines(CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var machines = await adminService.ListMachinesAsync(cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<AdminMachineDto>>.Ok(machines, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("machines/{machineId:int}")]
    public async Task<ActionResult<ApiResponse<AdminMachineDto>>> GetMachine(int machineId, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var machine = await adminService.GetMachineAsync(machineId, cancellationToken);
        return Ok(ApiResponse<AdminMachineDto>.Ok(machine, traceId: HttpContext.TraceIdentifier));
    }

    [HttpGet("machines/{machineId:int}/detail")]
    public async Task<ActionResult<ApiResponse<AdminMachineDetailDto>>> GetMachineDetail(int machineId, CancellationToken cancellationToken)
    {
        HttpContext.RequireAdminRole();
        var machine = await adminService.GetMachineDetailAsync(machineId, cancellationToken);
        return Ok(ApiResponse<AdminMachineDetailDto>.Ok(machine, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("machines/{machineId:int}/reset")]
    public async Task<ActionResult<ApiResponse<AdminMachineDto>>> ResetMachine(int machineId, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var machine = await adminService.ResetMachineAsync(adminId, machineId, cancellationToken);
        await auditService.AppendAsync(new AdminAuditWriteDto(
            adminId,
            "admin",
            "machine.reset",
            "machine",
            machineId.ToString(),
            MachineId: machineId), cancellationToken);
        return Ok(ApiResponse<AdminMachineDto>.Ok(machine, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("machines/{machineId:int}/force-reset")]
    public async Task<ActionResult<ApiResponse<AdminMachineDto>>> ForceResetMachine(int machineId, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var machine = await adminService.ForceResetMachineAsync(adminId, machineId, cancellationToken);
        await auditService.AppendAsync(new AdminAuditWriteDto(
            adminId,
            "admin",
            "machine.force_reset",
            "machine",
            machineId.ToString(),
            MachineId: machineId), cancellationToken);
        return Ok(ApiResponse<AdminMachineDto>.Ok(machine, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("users/{userId:guid}/force-end-session")]
    public async Task<ActionResult<ApiResponse<AdminUserDto>>> ForceEndSession(Guid userId, [FromBody] ForceEndSessionRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var user = await adminService.ForceEndSessionAsync(adminId, userId, request.MachineId, cancellationToken);
        await auditService.AppendAsync(new AdminAuditWriteDto(
            adminId,
            "admin",
            "user.force_end_session",
            "user",
            userId.ToString("N"),
            MachineId: request.MachineId), cancellationToken);
        return Ok(ApiResponse<AdminUserDto>.Ok(user, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("machines/{machineId:int}/door-state")]
    public async Task<ActionResult<ApiResponse<DoorState>>> SetDoorState(int machineId, [FromBody] SetDoorStateRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var doorState = await adminService.SetDoorStateAsync(machineId, request.DoorState, cancellationToken);
        await auditService.AppendAsync(new AdminAuditWriteDto(
            adminId,
            "admin",
            "machine.door_state.set",
            "machine",
            machineId.ToString(),
            MachineId: machineId,
            Metadata: new Dictionary<string, string> { ["door_state"] = doorState.ToString() }), cancellationToken);
        return Ok(ApiResponse<DoorState>.Ok(doorState, traceId: HttpContext.TraceIdentifier));
    }

    [HttpPost("users/recharge-bonus")]
    public async Task<ActionResult<ApiResponse<WalletLedgerEntryDto>>> RechargeBonus([FromBody] RechargeBonusRequest request, CancellationToken cancellationToken)
    {
        var adminId = HttpContext.RequireAdminRole();
        var receipt = await operatorCredits.RechargeAsync(adminId, request.UserId, request.RequestId,
            request.RechargeAmount, request.Reason, cancellationToken);
        var row = new WalletLedgerEntryDto(receipt.RequestId, receipt.WalletDelta, receipt.WalletBalance!.Value,
            "OperatorRecharge", receipt.RequestId.ToString("N"), receipt.CreatedUtc);
        return Ok(ApiResponse<WalletLedgerEntryDto>.Ok(row, traceId: HttpContext.TraceIdentifier));
    }
}
