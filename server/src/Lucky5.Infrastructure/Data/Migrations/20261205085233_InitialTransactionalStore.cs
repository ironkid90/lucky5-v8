using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Lucky5.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialTransactionalStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Agents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    PhoneNumber = table.Column<string>(type: "text", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreditPool = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Agents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AppSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "text", nullable: false),
                    Value = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppSettings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "CabinetCommandRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommandId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CommandType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    MachineId = table.Column<int>(type: "integer", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExpectedStateVersion = table.Column<long>(type: "bigint", nullable: false),
                    Accepted = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    StateVersion = table.Column<long>(type: "bigint", nullable: false),
                    SequenceNumber = table.Column<long>(type: "bigint", nullable: false),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CabinetCommandRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CabinetEventRecords",
                columns: table => new
                {
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    MachineId = table.Column<int>(type: "integer", nullable: false),
                    EventType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    StateVersion = table.Column<long>(type: "bigint", nullable: false),
                    SequenceNumber = table.Column<long>(type: "bigint", nullable: false),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CabinetEventRecords", x => x.EventId);
                });

            migrationBuilder.CreateTable(
                name: "CabinetStateCursors",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    MachineId = table.Column<int>(type: "integer", nullable: false),
                    StateVersion = table.Column<long>(type: "bigint", nullable: false),
                    SequenceNumber = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CabinetStateCursors", x => new { x.UserId, x.MachineId });
                });

            migrationBuilder.CreateTable(
                name: "ContactReports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContactTypeId = table.Column<int>(type: "integer", nullable: false),
                    Subject = table.Column<string>(type: "text", nullable: false),
                    Message = table.Column<string>(type: "text", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContactReports", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ContactTypes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContactTypes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GameRounds",
                columns: table => new
                {
                    RoundId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    MachineId = table.Column<int>(type: "integer", nullable: false),
                    BetAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    InitialCards = table.Column<string>(type: "jsonb", nullable: false),
                    FinalCards = table.Column<string>(type: "jsonb", nullable: false),
                    HandRank = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    WinAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    OriginalWinAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    JackpotWinAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    SettledAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    IsPayoutSettled = table.Column<bool>(type: "boolean", nullable: false),
                    IsCompleted = table.Column<bool>(type: "boolean", nullable: false),
                    EnteredDoubleUp = table.Column<bool>(type: "boolean", nullable: false),
                    TakeHalfUsed = table.Column<bool>(type: "boolean", nullable: false),
                    DoubleUpCard = table.Column<string>(type: "jsonb", nullable: true),
                    DistributionMode = table.Column<int>(type: "integer", nullable: false),
                    RoundEntropySeed = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    DrawAttempts = table.Column<int>(type: "integer", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CleanRoomState = table.Column<string>(type: "jsonb", nullable: true),
                    DoubleUpSession = table.Column<string>(type: "jsonb", nullable: true),
                    PolicyMode = table.Column<int>(type: "integer", nullable: false),
                    ActiveFourOfAKindSlotAtDeal = table.Column<int>(type: "integer", nullable: false),
                    DoubleUpOffered = table.Column<bool>(type: "boolean", nullable: false),
                    AceMultiplier = table.Column<int>(type: "integer", nullable: false),
                    AceMultiplierFired = table.Column<bool>(type: "boolean", nullable: false),
                    IsKent = table.Column<bool>(type: "boolean", nullable: false),
                    KentStreak = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameRounds", x => x.RoundId);
                });

            migrationBuilder.CreateTable(
                name: "MachineLedgers",
                columns: table => new
                {
                    MachineId = table.Column<int>(type: "integer", nullable: false),
                    MachineSerial = table.Column<string>(type: "text", nullable: false),
                    MachineSerie = table.Column<string>(type: "text", nullable: false),
                    MachineKent = table.Column<string>(type: "text", nullable: false),
                    TargetRtp = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    CapitalIn = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CapitalOut = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    RoundCount = table.Column<int>(type: "integer", nullable: false),
                    ColdStreak = table.Column<int>(type: "integer", nullable: false),
                    HotStreak = table.Column<int>(type: "integer", nullable: false),
                    LastDistributionMode = table.Column<int>(type: "integer", nullable: false),
                    LastRoundUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    JackpotFullHouse = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    JackpotFullHouseRank = table.Column<int>(type: "integer", nullable: false),
                    JackpotFourOfAKindA = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    JackpotFourOfAKindB = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ActiveFourOfAKindSlot = table.Column<int>(type: "integer", nullable: false),
                    JackpotStraightFlush = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    JackpotKent = table.Column<decimal>(type: "numeric", nullable: false),
                    KentStreak = table.Column<int>(type: "integer", nullable: false),
                    BaseCapitalOut = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    JackpotCapitalOut = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    DoubleUpCapitalOut = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    LastPayoutScale = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    ConsecutiveLosses = table.Column<int>(type: "integer", nullable: false),
                    RoundsSinceMediumWin = table.Column<int>(type: "integer", nullable: false),
                    CooldownRoundsRemaining = table.Column<int>(type: "integer", nullable: false),
                    NetSinceLastClose = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    LastCloseRoundNumber = table.Column<int>(type: "integer", nullable: false),
                    LastWinChannel = table.Column<int>(type: "integer", nullable: false),
                    RoundsSinceLucky5Hit = table.Column<int>(type: "integer", nullable: false),
                    DoorState = table.Column<int>(type: "integer", nullable: false),
                    MachineAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    CurrentUserAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    OpenAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    CounterStatus = table.Column<bool>(type: "boolean", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    Ready = table.Column<bool>(type: "boolean", nullable: false),
                    OpenedDoubleUpPercentage = table.Column<decimal>(type: "numeric", nullable: false),
                    ClosedDoubleUpPercentage = table.Column<decimal>(type: "numeric", nullable: false),
                    AutoOpenClosePercentage = table.Column<bool>(type: "boolean", nullable: false),
                    CarreIndex = table.Column<int>(type: "integer", nullable: false),
                    CurrentMemberId = table.Column<int>(type: "integer", nullable: true),
                    Profit = table.Column<decimal>(type: "numeric", nullable: false),
                    WinBonusDefaultPokerRulesId = table.Column<int>(type: "integer", nullable: false),
                    WinBonusAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    MaxStraightFlush = table.Column<decimal>(type: "numeric", nullable: false),
                    MaxCarre1 = table.Column<decimal>(type: "numeric", nullable: false),
                    MaxCarre2 = table.Column<decimal>(type: "numeric", nullable: false),
                    MaxFullHouse = table.Column<decimal>(type: "numeric", nullable: false),
                    MaxKent = table.Column<decimal>(type: "numeric", nullable: false),
                    MinStraightFlush = table.Column<decimal>(type: "numeric", nullable: false),
                    MinCarre1 = table.Column<decimal>(type: "numeric", nullable: false),
                    MinCarre2 = table.Column<decimal>(type: "numeric", nullable: false),
                    MinFullHouse = table.Column<decimal>(type: "numeric", nullable: false),
                    MinKent = table.Column<decimal>(type: "numeric", nullable: false),
                    CurrentStraightFlush = table.Column<decimal>(type: "numeric", nullable: false),
                    CurrentCarre1 = table.Column<decimal>(type: "numeric", nullable: false),
                    CurrentCarre2 = table.Column<decimal>(type: "numeric", nullable: false),
                    CurrentFullHouse = table.Column<decimal>(type: "numeric", nullable: false),
                    CurrentKent = table.Column<decimal>(type: "numeric", nullable: false),
                    KentRounds = table.Column<int>(type: "integer", nullable: false),
                    DoubleUpLimit = table.Column<decimal>(type: "numeric", nullable: false),
                    FullHouseCardId = table.Column<int>(type: "integer", nullable: false),
                    FirstRechargeCredit = table.Column<decimal>(type: "numeric", nullable: false),
                    FirstRechargeBonus = table.Column<decimal>(type: "numeric", nullable: false),
                    SecondRechargeCredit = table.Column<decimal>(type: "numeric", nullable: false),
                    SecondRechargeBonus = table.Column<decimal>(type: "numeric", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MachineLedgers", x => x.MachineId);
                });

            migrationBuilder.CreateTable(
                name: "Machines",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    GameId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    MachineSerial = table.Column<string>(type: "text", nullable: false),
                    MachineSerie = table.Column<string>(type: "text", nullable: false),
                    VariantState = table.Column<string>(type: "text", nullable: false),
                    IsOpen = table.Column<bool>(type: "boolean", nullable: false),
                    MinBet = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    MaxBet = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    FirstRechargeCredit = table.Column<decimal>(type: "numeric", nullable: false),
                    SecondRechargeCredit = table.Column<decimal>(type: "numeric", nullable: false),
                    FirstRechargeBonus = table.Column<decimal>(type: "numeric", nullable: false),
                    SecondRechargeBonus = table.Column<decimal>(type: "numeric", nullable: false),
                    BetIncrement = table.Column<decimal>(type: "numeric", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Machines", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MachineSessions",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    MachineId = table.Column<int>(type: "integer", nullable: false),
                    MachineCredits = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ReservedStake = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReservationExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReservationStatus = table.Column<string>(type: "text", nullable: true),
                    ReservationDealResults = table.Column<string>(type: "jsonb", nullable: false),
                    ReservationRequests = table.Column<string>(type: "jsonb", nullable: false),
                    TotalCashIn = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    IsMachineClosed = table.Column<bool>(type: "boolean", nullable: false),
                    CounterplayScore = table.Column<int>(type: "integer", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastUpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MachineSessions", x => x.SessionId);
                });

            migrationBuilder.CreateTable(
                name: "Offers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    BonusAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Offers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OperatorCreditReceipt",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<int>(type: "integer", nullable: false),
                    PlayerId = table.Column<Guid>(type: "uuid", nullable: true),
                    PoolDelta = table.Column<decimal>(type: "numeric", nullable: false),
                    WalletDelta = table.Column<decimal>(type: "numeric", nullable: false),
                    PoolBalance = table.Column<decimal>(type: "numeric", nullable: false),
                    WalletBalance = table.Column<decimal>(type: "numeric", nullable: true),
                    Reason = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    ReversesActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReversesRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorCreditReceipt", x => new { x.ActorId, x.RequestId });
                });

            migrationBuilder.CreateTable(
                name: "TermsDocuments",
                columns: table => new
                {
                    Version = table.Column<string>(type: "text", nullable: false),
                    BodyMarkdown = table.Column<string>(type: "text", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TermsDocuments", x => x.Version);
                });

            migrationBuilder.CreateTable(
                name: "TokenRevocationEntry",
                columns: table => new
                {
                    TokenHash = table.Column<string>(type: "text", nullable: false),
                    RevokedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TokenRevocationEntry", x => x.TokenHash);
                });

            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Username = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    PasswordHash = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    PhoneNumber = table.Column<string>(type: "text", nullable: false),
                    Email = table.Column<string>(type: "text", nullable: false),
                    FullName = table.Column<string>(type: "text", nullable: false),
                    DateOfBirth = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IsOtpVerified = table.Column<bool>(type: "boolean", nullable: false),
                    PendingOtp = table.Column<string>(type: "text", nullable: true),
                    PendingOtpExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Role = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    AgentId = table.Column<int>(type: "integer", nullable: true),
                    GeneratedID = table.Column<string>(type: "text", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WalletLedgers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    BalanceAfter = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Type = table.Column<string>(type: "text", nullable: false),
                    Reference = table.Column<string>(type: "text", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TransactionType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ReferenceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WalletLedgers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Profiles",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Username = table.Column<string>(type: "text", nullable: false),
                    DisplayName = table.Column<string>(type: "text", nullable: false),
                    FullName = table.Column<string>(type: "text", nullable: false),
                    Email = table.Column<string>(type: "text", nullable: false),
                    PhoneNumber = table.Column<string>(type: "text", nullable: false),
                    DateOfBirth = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WalletBalance = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Credit = table.Column<decimal>(type: "numeric", nullable: false),
                    TotalWins = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<int>(type: "integer", nullable: true),
                    GeneratedID = table.Column<string>(type: "text", nullable: false),
                    MinimumOut = table.Column<decimal>(type: "numeric", nullable: false),
                    BonusDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BonusRechargeCount = table.Column<int>(type: "integer", nullable: false),
                    SessionNetLoss = table.Column<decimal>(type: "numeric", nullable: false),
                    LastSeenUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Profiles", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_Profiles_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "AppSettings",
                columns: new[] { "Key", "Value" },
                values: new object[,]
                {
                    { "game.houseRulesetVersion", "v2" },
                    { "signalr.heartbeatSeconds", "20" },
                    { "wallet.currency", "USD" }
                });

            migrationBuilder.InsertData(
                table: "ContactTypes",
                columns: new[] { "Id", "Name" },
                values: new object[,]
                {
                    { 1, "Technical" },
                    { 2, "Billing" },
                    { 3, "General" }
                });

            migrationBuilder.InsertData(
                table: "Machines",
                columns: new[] { "Id", "BetIncrement", "FirstRechargeBonus", "FirstRechargeCredit", "GameId", "IsOpen", "MachineSerial", "MachineSerie", "MaxBet", "MinBet", "Name", "SecondRechargeBonus", "SecondRechargeCredit", "VariantState" },
                values: new object[,]
                {
                    { 1, 100m, 20000m, 200000m, 1, true, "", "", 5000m, 2500m, "Hamra 2.5K", 75000m, 500000m, "{}" },
                    { 2, 100m, 20000m, 200000m, 1, true, "", "", 10000m, 5000m, "Beirut 5K", 75000m, 500000m, "{}" },
                    { 3, 100m, 20000m, 200000m, 1, true, "", "", 20000m, 10000m, "VIP 10K", 75000m, 500000m, "{}" }
                });

            migrationBuilder.InsertData(
                table: "Offers",
                columns: new[] { "Id", "BonusAmount", "Description", "Title" },
                values: new object[,]
                {
                    { 1, 10m, "First deposit bonus", "Welcome Bonus" },
                    { 2, 5m, "5% cashback on losses", "Weekend Cashback" }
                });

            migrationBuilder.InsertData(
                table: "TermsDocuments",
                columns: new[] { "Version", "BodyMarkdown", "UpdatedUtc" },
                values: new object[] { "1.0.0", "# Terms\n\nUse this clean-room build for testing and internal validation only.", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) });

            migrationBuilder.CreateIndex(
                name: "IX_Agents_Code",
                table: "Agents",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CabinetCommandRecords_UserId_CommandId",
                table: "CabinetCommandRecords",
                columns: new[] { "UserId", "CommandId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CabinetCommandRecords_UserId_IdempotencyKey",
                table: "CabinetCommandRecords",
                columns: new[] { "UserId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CabinetEventRecords_UserId_MachineId_SequenceNumber",
                table: "CabinetEventRecords",
                columns: new[] { "UserId", "MachineId", "SequenceNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GameRounds_CreatedUtc",
                table: "GameRounds",
                column: "CreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_GameRounds_MachineId_UserId",
                table: "GameRounds",
                columns: new[] { "MachineId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_MachineSessions_MachineId_UserId",
                table: "MachineSessions",
                columns: new[] { "MachineId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperatorCreditReceipt_AgentId_CreatedUtc",
                table: "OperatorCreditReceipt",
                columns: new[] { "AgentId", "CreatedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_OperatorCreditReceipt_ReversesActorId_ReversesRequestId",
                table: "OperatorCreditReceipt",
                columns: new[] { "ReversesActorId", "ReversesRequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Username",
                table: "Users",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WalletLedgers_UserId",
                table: "WalletLedgers",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Agents");

            migrationBuilder.DropTable(
                name: "AppSettings");

            migrationBuilder.DropTable(
                name: "CabinetCommandRecords");

            migrationBuilder.DropTable(
                name: "CabinetEventRecords");

            migrationBuilder.DropTable(
                name: "CabinetStateCursors");

            migrationBuilder.DropTable(
                name: "ContactReports");

            migrationBuilder.DropTable(
                name: "ContactTypes");

            migrationBuilder.DropTable(
                name: "GameRounds");

            migrationBuilder.DropTable(
                name: "MachineLedgers");

            migrationBuilder.DropTable(
                name: "Machines");

            migrationBuilder.DropTable(
                name: "MachineSessions");

            migrationBuilder.DropTable(
                name: "Offers");

            migrationBuilder.DropTable(
                name: "OperatorCreditReceipt");

            migrationBuilder.DropTable(
                name: "Profiles");

            migrationBuilder.DropTable(
                name: "TermsDocuments");

            migrationBuilder.DropTable(
                name: "TokenRevocationEntry");

            migrationBuilder.DropTable(
                name: "WalletLedgers");

            migrationBuilder.DropTable(
                name: "Users");
        }
    }
}
