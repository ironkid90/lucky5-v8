namespace Lucky5.Api.Models;

using System.Security.Claims;
using Lucky5.Application.Contracts;

public static class HttpContextExtensions
{
    public static Guid RequireUserId(this HttpContext context)
    {
        var claim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (claim is null || !Guid.TryParse(claim, out var userId))
        {
            throw new UnauthorizedAccessException("Missing authentication context");
        }

        return userId;
    }

    public static Guid RequireAdminRole(this HttpContext context)
    {
        var userId = context.RequireUserId();
        var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
        if (!string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Admin role required");
        }

        return userId;
    }

    public static (Guid UserId, string Role) RequireAdminReadRole(this HttpContext context, bool allowTester = false)
    {
        var userId = context.RequireUserId();
        var role = NormalizeRole(context.User.FindFirst(ClaimTypes.Role)?.Value);
        if (!AdminRolePolicy.CanRead(role, allowTester))
        {
            throw new UnauthorizedAccessException(allowTester
                ? "Admin, Auditor, or Tester role required"
                : "Admin or Auditor role required");
        }

        return (userId, role);
    }

    internal static string NormalizeRole(string? role)
        => string.IsNullOrWhiteSpace(role) ? "player" : role.Trim().ToLowerInvariant();

    public static (Guid UserId, string Role) RequireAgentOrAdminRole(this HttpContext context)
    {
        var userId = context.RequireUserId();
        var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
        if (!string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase) && 
            !string.Equals(role, "agent", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Agent or Admin role required");
        }

        return (userId, role ?? "player");
    }

    public static CabinetDeviceAuthContext RequireCabinetDevice(this HttpContext context)
    {
        if (context.Items.TryGetValue("cabinet_device", out var value) && value is CabinetDeviceAuthContext device)
        {
            return device;
        }

        throw new UnauthorizedAccessException("Cabinet device authentication required");
    }
}

public static class AdminRolePolicy
{
    public static readonly string[] AllRoles = ["player", "agent", "tester", "auditor", "admin"];

    public static string Normalize(string? role)
        => string.IsNullOrWhiteSpace(role) ? "player" : role.Trim().ToLowerInvariant();

    public static bool CanRead(string? role, bool allowTester = false)
    {
        var normalized = Normalize(role);
        return normalized == "admin" || normalized == "auditor" || (allowTester && normalized == "tester");
    }

    public static bool CanWrite(string? role) => Normalize(role) == "admin";

    public static IReadOnlyList<string> CapabilitiesFor(string? role)
    {
        var normalized = Normalize(role);
        return normalized switch
        {
            "admin" => [
                "dashboard:read", "users:read", "users:write", "agents:read", "agents:write",
                "machines:read", "machines:write", "rounds:read", "rounds:replay", "audit:read",
                "audit:export", "qa:actions", "agent-tools:read", "agent-tools:control", "roles:manage"
            ],
            "auditor" => [
                "dashboard:read", "users:read", "agents:read", "machines:read",
                "rounds:read", "rounds:replay", "audit:read", "audit:export", "agent-tools:read"
            ],
            "tester" => [
                "dashboard:read", "machines:read", "rounds:read", "rounds:replay",
                "agents:read", "agent-tools:read"
            ],
            _ => []
        };
    }
}
