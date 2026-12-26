namespace Lucky5.Infrastructure.Services;

using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Lucky5.Application.Interfaces;
using Lucky5.Infrastructure.Data.Repositories;

public sealed class DuplicateAccountException(string message) : InvalidOperationException(message);

public sealed class AuthService(InMemoryDataStore store, ITokenService tokenService, IDataStore? persistence = null) : IAuthService
{
    private readonly IDataStore accounts = persistence ?? new InMemoryDataStoreAdapter(store);

    public async Task<(AuthTokens Tokens, MemberProfileDto Profile)> LoginAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        var user = await accounts.GetUserByUsernameAsync(request.Username);
        if (user is not { IsActive: true } || !VerifyPassword(user, request.Password))
            throw new InvalidOperationException("Invalid credentials");
        if (!user.IsOtpVerified)
            throw new InvalidOperationException("OTP not verified");
        await RequireActiveAgentAsync(user);
        // VerifyPassword upgrades old hashes in place.
        await accounts.UpdateUserAsync(user);
        var profile = await accounts.GetProfileAsync(user.Id) ?? throw new KeyNotFoundException("User profile not found");
        profile.LastSeenUtc = DateTime.UtcNow;
        await accounts.UpdateProfileAsync(profile);
        return (IssueTokens(user), ToDto(profile, user.Role));
    }

    public async Task<(MemberProfileDto Profile, PendingOtpChallengeDto Challenge)> SignupAsync(SignupRequest request, CancellationToken cancellationToken)
    {
        var normalizedRequest = ValidateSignupRequest(request);
        var challenge = CreateOtpChallenge();
        var profile = await CreateProfileAsync(normalizedRequest with { AgentId = null }, "player", challenge, cancellationToken);
        return (profile, challenge);
    }

    public Task<MemberProfileDto> RegisterWithProfileAsync(SignupRequest request, string role, CancellationToken cancellationToken)
        => CreateProfileAsync(request, string.IsNullOrWhiteSpace(role) ? "player" : role.ToLowerInvariant(), null, cancellationToken);

    private Task<MemberProfileDto> CreateProfileAsync(SignupRequest request, string role, PendingOtpChallengeDto? challenge, CancellationToken ct)
        => accounts.ExecuteAtomicallyAsync(async () =>
        {
            if (await accounts.GetUserByUsernameAsync(request.Username) is not null)
                throw new DuplicateAccountException("That username is already taken. Please choose another.");
            if (!string.IsNullOrWhiteSpace(request.Email)
                && (await accounts.ListUsersAsync()).Any(user =>
                    string.Equals(user.Email, request.Email.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new DuplicateAccountException("An account with that email already exists.");
            var user = new User
            {
                Username = request.Username,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
                PhoneNumber = request.PhoneNumber,
                Email = request.Email ?? string.Empty,
                FullName = request.FullName ?? request.Username,
                DateOfBirth = request.DateOfBirth,
                IsOtpVerified = challenge is null,
                PendingOtp = challenge?.OtpCode,
                PendingOtpExpiresUtc = challenge?.ExpiresAtUtc,
                Role = role,
                AgentId = request.AgentId
            };
            var profile = new MemberProfile
            {
                UserId = user.Id, Username = user.Username, DisplayName = user.Username,
                FullName = user.FullName, Email = user.Email, PhoneNumber = user.PhoneNumber,
                DateOfBirth = user.DateOfBirth, AgentId = user.AgentId, GeneratedID = user.GeneratedID,
                LastSeenUtc = DateTime.UtcNow
            };
            await accounts.CreateUserAsync(user);
            await accounts.CreateProfileAsync(profile);
            return ToDto(profile, role);
        }, ct);

    private static SignupRequest ValidateSignupRequest(SignupRequest request)
    {
        var username = (request.Username ?? string.Empty).Trim();
        if (username.Length == 0)
            throw new ArgumentException("Username is required.");
        if (username.Length is < 3 or > 32 || !Regex.IsMatch(username, @"^[A-Za-z0-9_.-]+$"))
            throw new ArgumentException("Username must be 3-32 characters and use only letters, numbers, dots, underscores or hyphens.");
        if (string.IsNullOrEmpty(request.Password))
            throw new ArgumentException("Password is required.");
        if (request.Password.Length is < 8 or > 128
            || !Regex.IsMatch(request.Password, "[A-Za-z]")
            || !Regex.IsMatch(request.Password, "[0-9]"))
            throw new ArgumentException("Password must be 8-128 characters and include at least one letter and one number.");
        if (string.IsNullOrWhiteSpace(request.PhoneNumber))
            throw new ArgumentException("Phone number is required.");
        var email = (request.Email ?? string.Empty).Trim();
        if (email.Length > 0 && !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
            throw new ArgumentException("Enter a valid email address.");
        return request with { Username = username, Email = email, PhoneNumber = request.PhoneNumber.Trim() };
    }

    public async Task<bool> VerifyOtpAsync(VerifyOtpRequest request, CancellationToken cancellationToken)
    {
        var user = await accounts.GetUserByUsernameAsync(request.Username);
        if (user?.PendingOtpExpiresUtc is null || user.PendingOtp != request.OtpCode) return false;
        var verified = user.PendingOtpExpiresUtc > DateTime.UtcNow;
        if (verified) user.IsOtpVerified = true;
        user.PendingOtp = null;
        user.PendingOtpExpiresUtc = null;
        await accounts.UpdateUserAsync(user);
        return verified;
    }

    public async Task<PendingOtpChallengeDto?> ResendOtpAsync(ResendOtpRequest request, CancellationToken cancellationToken)
    {
        var user = await accounts.GetUserByUsernameAsync(request.Username);
        if (user is null) return null;
        var challenge = CreateOtpChallenge();
        user.PendingOtp = challenge.OtpCode;
        user.PendingOtpExpiresUtc = challenge.ExpiresAtUtc;
        await accounts.UpdateUserAsync(user);
        return challenge;
    }

    public async Task<MemberProfileDto> GetUserByIdAsync(Guid userId, CancellationToken cancellationToken)
    {
        var profile = await accounts.GetProfileAsync(userId) ?? throw new KeyNotFoundException("User not found");
        var user = await accounts.GetUserByIdAsync(userId);
        return ToDto(profile, user?.Role ?? "player");
    }

    public async Task<IReadOnlyList<WalletLedgerEntryDto>> GetMemberHistoryAsync(Guid userId, CancellationToken cancellationToken)
        => (await accounts.GetWalletLedgerEntriesAsync(userId))
            .Select(row => new WalletLedgerEntryDto(row.Id, row.Amount, row.BalanceAfter, row.Type, row.Reference, row.CreatedUtc))
            .ToArray();

    public Task<WalletLedgerEntryDto> TransferBalanceAsync(Guid userId, UserTransactionRequest request, CancellationToken cancellationToken)
        => OperatorFundingRequired();
    public Task<WalletLedgerEntryDto> MoveWinToBalanceAsync(Guid userId, UserTransactionRequest request, CancellationToken cancellationToken)
        => OperatorFundingRequired();
    public Task<WalletLedgerEntryDto> UpdateCreditAsync(Guid userId, TransferRequest request, CancellationToken cancellationToken)
        => OperatorFundingRequired();
    public Task<WalletLedgerEntryDto> DepositAsync(Guid userId, UserTransactionRequest request, CancellationToken cancellationToken)
        => OperatorFundingRequired();
    public Task<WalletLedgerEntryDto> WithdrawAsync(Guid userId, UserTransactionRequest request, CancellationToken cancellationToken)
        => OperatorFundingRequired();
    public Task<WalletLedgerEntryDto> RechargeBonusAsync(Guid userId, decimal rechargeAmount, CancellationToken cancellationToken)
        => OperatorFundingRequired();

    private static Task<WalletLedgerEntryDto> OperatorFundingRequired()
        => throw new InvalidOperationException("Use a cabinet settlement or an authorized operator credit transaction");

    public Task LogoutAsync(string accessToken, CancellationToken cancellationToken)
    {
        return tokenService.Revoke(accessToken, cancellationToken);
    }

    public async Task<AuthTokens> RefreshTokenAsync(TokenRefreshRequest request, CancellationToken cancellationToken)
    {
        var result = await tokenService.ValidateTokenAsync(request.RefreshToken, cancellationToken);
        if (!result.IsValid)
        {
            throw new InvalidOperationException("Invalid or expired refresh token");
        }

        var user = await accounts.GetUserByIdAsync(result.UserId)
            ?? throw new InvalidOperationException("User not found");
        if (!user.IsActive) throw new InvalidOperationException("Account is inactive");
        await RequireActiveAgentAsync(user);
        await tokenService.Revoke(request.RefreshToken, cancellationToken);
        return IssueTokens(user);
    }

    private async Task RequireActiveAgentAsync(User user)
    {
        if (user.Role.Equals("agent", StringComparison.OrdinalIgnoreCase)
            && await accounts.GetAgentByUserIdAsync(user.Id) is not { IsActive: true })
            throw new InvalidOperationException("Agent account is inactive");
    }

    private AuthTokens IssueTokens(User user)
        => new(tokenService.IssueToken(user.Id, TimeSpan.FromHours(8), user.Role),
            tokenService.IssueToken(user.Id, TimeSpan.FromDays(30), user.Role), DateTime.UtcNow.AddHours(8));

    private static PendingOtpChallengeDto CreateOtpChallenge()
        => new(GenerateOtpCode(), DateTime.UtcNow.AddMinutes(10));

    private static string GenerateOtpCode()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static bool VerifyPassword(User user, string password)
    {
        if (string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            return false;
        }

        if (LooksLikeBcryptHash(user.PasswordHash))
        {
            return BCrypt.Net.BCrypt.Verify(password, user.PasswordHash);
        }

        if (!string.Equals(user.PasswordHash, password, StringComparison.Ordinal))
        {
            return false;
        }

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(password);
        return true;
    }

    private static bool LooksLikeBcryptHash(string value)
        => value.StartsWith("$2a$", StringComparison.Ordinal)
            || value.StartsWith("$2b$", StringComparison.Ordinal)
            || value.StartsWith("$2y$", StringComparison.Ordinal);

    private static MemberProfileDto ToDto(MemberProfile profile, string role)
    {
        return new MemberProfileDto(
            profile.UserId, profile.Username, profile.DisplayName, profile.FullName,
            profile.Email, profile.PhoneNumber, profile.DateOfBirth,
            profile.WalletBalance, profile.Credit, profile.TotalWins,
            profile.AgentId, profile.MinimumOut,
            profile.BonusDate, profile.BonusRechargeCount,
            profile.LastSeenUtc, role);
    }
}
