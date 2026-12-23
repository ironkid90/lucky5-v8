namespace Lucky5.Infrastructure.Services;

using System.Text.RegularExpressions;
using Lucky5.Application.Dtos;

public sealed class AgentOperationsRegistry
{
    private const int DefaultLeaseSeconds = 300;
    private readonly object _sync = new();
    private readonly Dictionary<string, AgentRecord> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AgentRegistryAuditEventDto> _auditTrail = [];

    private sealed class AgentRecord
    {
        public string AgentId = string.Empty;
        public string Name = string.Empty;
        public string Owner = string.Empty;
        public List<string> Capabilities = [];
        public string Branch = string.Empty;
        public string CommitSha = string.Empty;
        public string TaskId = string.Empty;
        public string TaskTitle = string.Empty;
        public string? EvidencePath;
        public string? BlockerState;
        public bool Paused;
        public bool Stopped;
        public DateTime RegisteredUtc;
        public DateTime HeartbeatUtc;
        public DateTime LeaseExpiresUtc;
    }

    public AgentRegistryViewDto Register(Guid actorUserId, AgentRegistrationRequest request)
    {
        var agentId = RequirePattern(request.AgentId, @"^[a-zA-Z0-9][a-zA-Z0-9._\-]{1,63}$", "agentId");
        var name = SanitizeText(request.Name, 80);
        var owner = SanitizeText(request.Owner, 80);
        var branch = RequirePattern(request.Branch, @"^[a-zA-Z0-9._/\-]{1,120}$", "branch");
        var commitSha = RequirePattern(request.CommitSha, @"^(?:[0-9a-fA-F]{7,40}|working-tree)$", "commitSha");
        var taskId = SanitizeText(request.TaskId, 80);
        var taskTitle = SanitizeText(request.TaskTitle, 160);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(taskTitle))
            throw new ArgumentException("Name, Owner, TaskId, and TaskTitle are required.");
        var capabilities = SanitizeCapabilities(request.Capabilities);
        var leaseSeconds = Math.Clamp(request.LeaseSeconds ?? DefaultLeaseSeconds, 30, 3600);
        var now = DateTime.UtcNow;

        lock (_sync)
        {
            if (_agents.TryGetValue(agentId, out var existing) && existing.Stopped)
                throw new InvalidOperationException($"Agent '{agentId}' is stopped; register a new agent id instead.");

            // Enforce one active owner per branch or task id.
            foreach (var other in _agents.Values)
            {
                if (string.Equals(other.AgentId, agentId, StringComparison.OrdinalIgnoreCase)) continue;
                if (other.Stopped || other.LeaseExpiresUtc <= now) continue;
                if (string.Equals(other.TaskId, taskId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Task '{taskId}' already has an active owner '{other.Owner}' ({other.AgentId}).");
                if (string.Equals(other.Branch, branch, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Branch '{branch}' already has an active owner '{other.Owner}' ({other.AgentId}).");
            }

            var record = existing ?? new AgentRecord { AgentId = agentId, RegisteredUtc = now };
            record.Name = name;
            record.Owner = owner;
            record.Capabilities = capabilities;
            record.Branch = branch;
            record.CommitSha = commitSha;
            record.TaskId = taskId;
            record.TaskTitle = taskTitle;
            record.EvidencePath = SanitizeText(request.EvidencePath, 200);
            record.BlockerState = SanitizeText(request.BlockerState, 240);
            record.Paused = existing?.Paused ?? false;
            record.Stopped = false;
            record.HeartbeatUtc = now;
            record.LeaseExpiresUtc = now.AddSeconds(leaseSeconds);
            _agents[agentId] = record;
            AppendAudit(actorUserId, existing is null ? "register" : "re-register", record, "succeeded",
                string.IsNullOrWhiteSpace(request.BlockerState) ? "Lease acquired" : SanitizeText(request.BlockerState, 240));
            return BuildView(now);
        }
    }

    public AgentRegistryViewDto Heartbeat(Guid actorUserId, string agentId, AgentHeartbeatRequest request)
    {
        var now = DateTime.UtcNow;
        var leaseSeconds = Math.Clamp(request.LeaseSeconds ?? DefaultLeaseSeconds, 30, 3600);
        lock (_sync)
        {
            var record = RequireAgent(agentId);
            if (record.Stopped)
                throw new InvalidOperationException($"Agent '{agentId}' is stopped and cannot send heartbeats.");
            if (request.Branch is not null)
                record.Branch = RequirePattern(request.Branch, @"^[a-zA-Z0-9._/\-]{1,120}$", "branch");
            if (request.CommitSha is not null)
                record.CommitSha = RequirePattern(request.CommitSha, @"^(?:[0-9a-fA-F]{7,40}|working-tree)$", "commitSha");
            if (request.EvidencePath is not null) record.EvidencePath = SanitizeText(request.EvidencePath, 200);
            if (request.BlockerState is not null) record.BlockerState = SanitizeText(request.BlockerState, 240);
            record.HeartbeatUtc = now;
            record.LeaseExpiresUtc = now.AddSeconds(leaseSeconds);
            AppendAudit(actorUserId, "heartbeat", record, "succeeded", "Heartbeat and lease renewed");
            return BuildView(now);
        }
    }

    public AgentRegistryViewDto Pause(Guid actorUserId, string agentId, string reason)
    {
        var safeReason = RequireReason(reason);
        var now = DateTime.UtcNow;
        lock (_sync)
        {
            var record = RequireAgent(agentId);
            if (record.Stopped) throw new InvalidOperationException($"Agent '{agentId}' is stopped.");
            record.Paused = true;
            AppendAudit(actorUserId, "pause", record, "succeeded", safeReason);
            return BuildView(now);
        }
    }

    public AgentRegistryViewDto Resume(Guid actorUserId, string agentId, string reason)
    {
        var safeReason = RequireReason(reason);
        var now = DateTime.UtcNow;
        lock (_sync)
        {
            var record = RequireAgent(agentId);
            if (record.Stopped) throw new InvalidOperationException($"Agent '{agentId}' is stopped.");
            record.Paused = false;
            record.HeartbeatUtc = now;
            record.LeaseExpiresUtc = now.AddSeconds(DefaultLeaseSeconds);
            AppendAudit(actorUserId, "resume", record, "succeeded", safeReason);
            return BuildView(now);
        }
    }

    public AgentRegistryViewDto Stop(Guid actorUserId, string agentId, string reason)
    {
        var safeReason = RequireReason(reason);
        var now = DateTime.UtcNow;
        lock (_sync)
        {
            var record = RequireAgent(agentId);
            record.Stopped = true;
            record.Paused = false;
            record.LeaseExpiresUtc = now;
            AppendAudit(actorUserId, "stop", record, "succeeded", safeReason);
            return BuildView(now);
        }
    }

    public AgentRegistryViewDto GetView()
    {
        lock (_sync) return BuildView(DateTime.UtcNow);
    }

    public IReadOnlyList<AgentRegistryAuditEventDto> ListAudit()
    {
        lock (_sync) return _auditTrail.ToArray();
    }

    public static string SanitizeText(string? value, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = value.Trim();
        text = Regex.Replace(text, @"(?i)(bearer\s+)[A-Za-z0-9._\-]+", "$1<redacted>");
        text = Regex.Replace(text, @"(?i)(token|password|secret|credential|apikey|api_key|authorization)\s*[:=]\s*[^\s,;]+", "$1=<redacted>");
        text = Regex.Replace(text, @"(?i)\b[A-Z]:\\Users\\[^\\\s]+", "<redacted-user-path>");
        text = Regex.Replace(text, @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", "<redacted-email>");
        return text.Length > maxLength ? text[..maxLength] : text;
    }

    private AgentRegistryViewDto BuildView(DateTime now)
    {
        var active = _agents.Values.Where(a => !a.Stopped && !a.Paused && a.LeaseExpiresUtc > now).ToArray();
        var entries = new List<AgentRegistryEntryDto>(_agents.Count);
        foreach (var record in _agents.Values.OrderByDescending(a => a.HeartbeatUtc))
        {
            var leaseExpired = !record.Stopped && record.LeaseExpiresUtc <= now;
            var status = record.Stopped ? "stopped"
                : leaseExpired ? "lease_expired"
                : record.Paused ? "paused"
                : "running";
            var duplicates = new List<string>();
            var reasons = new List<string>();
            if (!record.Stopped)
            {
                foreach (var other in _agents.Values)
                {
                    if (string.Equals(other.AgentId, record.AgentId, StringComparison.OrdinalIgnoreCase) || other.Stopped || other.LeaseExpiresUtc <= now) continue;
                    var sameTask = string.Equals(other.TaskId, record.TaskId, StringComparison.OrdinalIgnoreCase);
                    var sameBranch = string.Equals(other.Branch, record.Branch, StringComparison.OrdinalIgnoreCase);
                    var sameCommit = !string.Equals(record.CommitSha, "working-tree", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(other.CommitSha, record.CommitSha, StringComparison.OrdinalIgnoreCase);
                    if (sameTask || sameBranch || sameCommit)
                    {
                        duplicates.Add(other.AgentId);
                        if (sameTask) reasons.Add("same task");
                        if (sameBranch) reasons.Add("same branch");
                        if (sameCommit) reasons.Add("same commit");
                    }
                }
            }
            entries.Add(new AgentRegistryEntryDto(
                record.AgentId,
                record.Name,
                record.Owner,
                record.Capabilities.ToArray(),
                record.Branch,
                record.CommitSha,
                record.TaskId,
                record.TaskTitle,
                status,
                record.RegisteredUtc,
                record.HeartbeatUtc,
                record.LeaseExpiresUtc,
                leaseExpired,
                record.Paused,
                record.Stopped,
                record.EvidencePath,
                record.BlockerState,
                duplicates.Count > 0,
                duplicates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                reasons.Count > 0 ? string.Join(", ", reasons.Distinct()) : null));
        }

        return new AgentRegistryViewDto(
            entries,
            _auditTrail.TakeLast(500).Reverse().ToArray(),
            active.Length,
            entries.Count(e => e.DuplicateWorkDetected),
            now);
    }

    private AgentRecord RequireAgent(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId) || !_agents.TryGetValue(agentId.Trim(), out var record))
            throw new KeyNotFoundException($"Agent '{agentId}' is not registered.");
        return record;
    }

    private void AppendAudit(Guid actorUserId, string action, AgentRecord record, string outcome, string reason)
    {
        _auditTrail.Add(new AgentRegistryAuditEventDto(
            Guid.NewGuid(),
            DateTime.UtcNow,
            actorUserId,
            action,
            record.AgentId,
            record.Owner,
            record.Branch,
            record.CommitSha,
            outcome,
            SanitizeText(reason, 240)));
    }

    private static string RequireReason(string? reason)
    {
        var safe = SanitizeText(reason, 240);
        if (string.IsNullOrWhiteSpace(safe)) throw new ArgumentException("Audit reason is required.");
        return safe;
    }

    private static string RequirePattern(string? value, string pattern, string field)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (!Regex.IsMatch(trimmed, pattern)) throw new ArgumentException($"Invalid {field}.");
        return trimmed;
    }

    private static List<string> SanitizeCapabilities(string[]? capabilities)
    {
        if (capabilities is null) return [];
        return capabilities
            .Select(c => SanitizeText(c, 40).ToLowerInvariant())
            .Where(c => Regex.IsMatch(c, @"^[a-z0-9:_\-]{1,40}$"))
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();
    }
}
