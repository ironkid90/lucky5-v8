namespace Lucky5.Application.Contracts;

using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;

public interface IAdminAuditService
{
    Task<AdminAuditEntryDto> AppendAsync(AdminAuditWriteDto write, CancellationToken cancellationToken);
    Task<IReadOnlyList<AdminAuditEntryDto>> ListRecentAsync(int take, CancellationToken cancellationToken, AdminAuditQuery? filter = null);
}

public sealed record AdminAuditWriteDto(
    Guid ActorUserId,
    string ActorRole,
    string Action,
    string TargetType,
    string TargetId,
    int? MachineId = null,
    Guid? CabinetDeviceId = null,
    string Outcome = "succeeded",
    string Reason = "",
    IReadOnlyDictionary<string, string>? Metadata = null);