namespace Lucky5.Application.Dtos;

using Lucky5.Domain.Entities;

public sealed record AdminRoleInfoDto(
    Guid UserId,
    string Role,
    bool ReadOnly,
    IReadOnlyList<string> Capabilities);

public sealed record AdminMachineOverviewDto(
    int MachineId,
    string Name,
    bool IsOpen,
    string ConfigVersion,
    string ConfigSha256,
    string DeployedSha,
    Guid? CurrentRoundId,
    string CurrentRoundState,
    int ActiveConnections,
    int ActiveRounds,
    decimal PendingLiabilities,
    int RoundCount,
    string DoorState,
    DateTime? LastRoundUtc);

public sealed record AdminRoundSummaryDto(
    Guid RoundId,
    int MachineId,
    string MachineName,
    Guid UserId,
    string Username,
    decimal BetAmount,
    string HandRank,
    decimal WinAmount,
    decimal SettledAmount,
    decimal OutstandingAward,
    bool IsCompleted,
    bool IsPayoutSettled,
    bool EnteredDoubleUp,
    DateTime CreatedUtc);

public sealed record AdminRoundPostingDto(
    DateTime CreatedUtc,
    string Type,
    decimal Amount,
    decimal BalanceAfter,
    string Reference);

public sealed record AdminRoundCommandDto(
    Guid CommandId,
    string IdempotencyKey,
    string CommandType,
    Guid? SessionId,
    long ExpectedStateVersion,
    long StateVersion,
    long SequenceNumber,
    bool Accepted,
    string Status,
    string ErrorCode,
    DateTime CreatedUtc,
    DateTime CompletedUtc,
    bool IsRetry);

public sealed record AdminRoundEventDto(
    Guid EventId,
    string EventType,
    long StateVersion,
    long SequenceNumber,
    DateTime CreatedUtc,
    DateTime? PublishedUtc);

public sealed record AdminRoundDoubleUpChainDto(
    bool EnteredDoubleUp,
    bool IsTerminal,
    string? TerminalOutcome,
    int CurrentRoundIndex,
    int SwitchCountInRound,
    int LuckyHitCount,
    bool IsNoLoseActive,
    decimal CurrentAmount,
    decimal BoardBetAmount,
    int CashoutCredits,
    int TakeHalfCount,
    IReadOnlyList<AdminRoundPostingDto> TakeHalfPostings);

public sealed record AdminRoundInspectorDto(
    Guid RoundId,
    int MachineId,
    string MachineName,
    Guid UserId,
    string Username,
    string? RulesVersion,
    string ConfigVersion,
    string DeployedSha,
    decimal BetAmount,
    string HandRank,
    decimal WinAmount,
    decimal OriginalWinAmount,
    decimal JackpotWinAmount,
    decimal SettledAmount,
    decimal OutstandingAward,
    bool IsCompleted,
    bool IsPayoutSettled,
    bool EnteredDoubleUp,
    bool TakeHalfUsed,
    int? LastTakeHalfStep,
    int DrawAttempts,
    DateTime CreatedUtc,
    IReadOnlyList<PokerCard> InitialCards,
    IReadOnlyList<PokerCard> FinalCards,
    decimal TotalDebits,
    decimal TotalAwards,
    IReadOnlyList<AdminRoundPostingDto> Postings,
    IReadOnlyList<AdminRoundCommandDto> Commands,
    IReadOnlyList<AdminRoundEventDto> Events,
    int RetryCount,
    int ReconnectCount,
    AdminRoundDoubleUpChainDto DoubleUpChain,
    bool? ReplayMatchesRecordedFacts,
    string? ReplayError,
    string ReplayNote);

public sealed record AdminQaActionRequest(
    string Action,
    int? MachineId,
    Guid? TargetUserId,
    decimal? Amount,
    string Reason,
    bool Confirmed);

public sealed record AdminQaActionResultDto(
    string Action,
    string Outcome,
    string Message,
    int? MachineId,
    Guid? TargetUserId,
    decimal? Amount,
    decimal? WalletBalance,
    AdminMachineOverviewDto? Machine,
    DateTime ExecutedUtc);

public sealed record AdminRoundReplayDto(
    Guid RoundId,
    int MachineId,
    string? RulesVersion,
    decimal BetAmount,
    decimal OriginalWinAmount,
    decimal SettledAmount,
    decimal JackpotWinAmount,
    IReadOnlyList<PokerCard> InitialCards,
    IReadOnlyList<PokerCard> FinalCards,
    bool Matches,
    bool ReplayedFromRecordedFacts,
    string ReplayNote);

public sealed record AgentRegistrationRequest(
    string AgentId,
    string Name,
    string Owner,
    string[]? Capabilities,
    string Branch,
    string CommitSha,
    string TaskId,
    string TaskTitle,
    string? EvidencePath = null,
    string? BlockerState = null,
    int? LeaseSeconds = null);

public sealed record AgentHeartbeatRequest(
    string? Branch = null,
    string? CommitSha = null,
    string? EvidencePath = null,
    string? BlockerState = null,
    int? LeaseSeconds = null);

public sealed record AgentControlRequest(string Reason);

public sealed record AgentRegistryEntryDto(
    string AgentId,
    string Name,
    string Owner,
    IReadOnlyList<string> Capabilities,
    string Branch,
    string CommitSha,
    string TaskId,
    string TaskTitle,
    string Status,
    DateTime RegisteredUtc,
    DateTime HeartbeatUtc,
    DateTime LeaseExpiresUtc,
    bool LeaseExpired,
    bool Paused,
    bool Stopped,
    string? EvidencePath,
    string? BlockerState,
    bool DuplicateWorkDetected,
    IReadOnlyList<string> DuplicateWith,
    string? DuplicateReason);

public sealed record AgentRegistryAuditEventDto(
    Guid Id,
    DateTime AtUtc,
    Guid ActorUserId,
    string Action,
    string AgentId,
    string Owner,
    string Branch,
    string CommitSha,
    string Outcome,
    string Reason);

public sealed record AgentRegistryViewDto(
    IReadOnlyList<AgentRegistryEntryDto> Agents,
    IReadOnlyList<AgentRegistryAuditEventDto> AuditTrail,
    int ActiveLeases,
    int DuplicateWorkCount,
    DateTime ServerTimeUtc);
