using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lucky5.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PinnedRoundRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "CloseThresholdOverride",
                table: "Machines",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CloseThresholdAtDeal",
                table: "GameRounds",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RulesVersion",
                table: "GameRounds",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VariantAtDeal",
                table: "GameRounds",
                type: "integer",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "Machines",
                keyColumn: "Id",
                keyValue: 1,
                column: "CloseThresholdOverride",
                value: null);

            migrationBuilder.UpdateData(
                table: "Machines",
                keyColumn: "Id",
                keyValue: 2,
                column: "CloseThresholdOverride",
                value: null);

            migrationBuilder.UpdateData(
                table: "Machines",
                keyColumn: "Id",
                keyValue: 3,
                column: "CloseThresholdOverride",
                value: null);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CloseThresholdOverride",
                table: "Machines");

            migrationBuilder.DropColumn(
                name: "CloseThresholdAtDeal",
                table: "GameRounds");

            migrationBuilder.DropColumn(
                name: "RulesVersion",
                table: "GameRounds");

            migrationBuilder.DropColumn(
                name: "VariantAtDeal",
                table: "GameRounds");
        }
    }
}
