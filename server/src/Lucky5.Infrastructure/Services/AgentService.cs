namespace Lucky5.Infrastructure.Services;

using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Interfaces;
using Lucky5.Domain.Entities;

public sealed class AgentService(IDataStore store) : IAgentService
{
    public async Task<IReadOnlyList<AgentDto>> GetAgentsAsync(CancellationToken cancellationToken)
        => (await store.GetAgentsAsync()).OrderBy(agent => agent.Id).Select(ToDto).ToArray();

    public Task<AgentDto> CreateAgentAsync(CreateAgentRequest request, CancellationToken cancellationToken)
    {
        Validator.ValidateObject(request, new ValidationContext(request), validateAllProperties: true);
        return store.ExecuteAtomicallyAsync(async () =>
        {
            var username = request.Code.ToLowerInvariant();
            if (await store.GetAgentByCodeAsync(username) is not null || await store.GetUserByUsernameAsync(username) is not null)
                throw new InvalidOperationException("Agent code is already used");
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
            var login = new User
            {
                Username = username, PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                Role = "agent", IsOtpVerified = true, PhoneNumber = request.PhoneNumber,
                Email = $"{username}@agent.lucky5.local", FullName = request.Name
            };
            await store.CreateUserAsync(login);
            var agent = new Agent
            {
                UserId = login.Id, Code = username, Name = request.Name,
                PhoneNumber = request.PhoneNumber, IsActive = true
            };
            await store.CreateAgentAsync(agent);
            login.AgentId = agent.Id;
            await store.UpdateUserAsync(login);
            await store.CreateProfileAsync(new MemberProfile
            {
                UserId = login.Id, Username = username, DisplayName = username, FullName = login.FullName,
                Email = login.Email, PhoneNumber = login.PhoneNumber, AgentId = agent.Id, GeneratedID = login.GeneratedID
            });
            return ToDto(agent) with { InitialPassword = password };
        }, cancellationToken);
    }

    public Task AssignUserToAgentAsync(Guid userId, int agentId, CancellationToken cancellationToken)
        => store.ExecuteAtomicallyAsync(async () =>
        {
            var user = await store.GetUserByIdAsync(userId) ?? throw new KeyNotFoundException("Player not found");
            if (!user.Role.Equals("player", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only players can be assigned");
            var profile = await store.GetProfileAsync(userId) ?? throw new KeyNotFoundException("Player profile not found");
            if (await store.GetAgentByIdAsync(agentId) is not { IsActive: true })
                throw new InvalidOperationException("Agent is missing or inactive");
            user.AgentId = profile.AgentId = agentId;
            await store.UpdateUserAsync(user);
            await store.UpdateProfileAsync(profile);
            return true;
        }, cancellationToken);

    public async Task<IReadOnlyList<AdminUserDto>> GetUsersByAgentAsync(int agentId, CancellationToken cancellationToken)
    {
        var agent = await store.GetAgentByIdAsync(agentId) ?? throw new KeyNotFoundException("Agent not found");
        var result = new List<AdminUserDto>();
        foreach (var profile in await store.GetProfilesByAgentAsync(agentId))
        {
            var user = await store.GetUserByIdAsync(profile.UserId);
            if (user?.Role.Equals("player", StringComparison.OrdinalIgnoreCase) != true) continue;
            result.Add(new AdminUserDto(user.Id, user.Username, profile.DisplayName, user.PhoneNumber, profile.WalletBalance,
                user.Role, user.CreatedUtc, profile.LastSeenUtc, user.Email, user.FullName, agentId, agent.Name));
        }
        return result;
    }

    private static AgentDto ToDto(Agent agent)
        => new(agent.Id, agent.Name, agent.Code, agent.PhoneNumber, agent.IsActive, agent.CreditPool, agent.CreatedUtc);
}
