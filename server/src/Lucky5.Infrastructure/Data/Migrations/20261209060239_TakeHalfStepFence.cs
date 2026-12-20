using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lucky5.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class TakeHalfStepFence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LastTakeHalfStep",
                table: "GameRounds",
                type: "integer",
                nullable: true);

            // The old application updates the board JSON but cannot see the new
            // column. Fence step advancement in the same transaction for either writer.
            migrationBuilder.Sql("""
                CREATE FUNCTION lucky5_fence_legacy_take_half() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    current_step integer := COALESCE((NEW."DoubleUpSession"->>'currentRoundIndex')::integer, 0);
                BEGIN
                    IF NEW."IsPayoutSettled" OR COALESCE((NEW."DoubleUpSession"->>'isTerminal')::boolean, false) THEN
                        RETURN NEW;
                    END IF;

                    IF NEW."LastTakeHalfStep" IS NULL THEN
                        IF NEW."TakeHalfUsed" THEN
                            NEW."LastTakeHalfStep" := current_step;
                        ELSIF current_step > 0 THEN
                            NEW."LastTakeHalfStep" := -1;
                        END IF;
                    END IF;

                    IF NEW."LastTakeHalfStep" IS NOT NULL THEN
                        NEW."TakeHalfUsed" := true;
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER fence_legacy_take_half
                    BEFORE INSERT OR UPDATE OF "DoubleUpSession", "TakeHalfUsed", "LastTakeHalfStep"
                    ON "GameRounds" FOR EACH ROW EXECUTE FUNCTION lucky5_fence_legacy_take_half();

                UPDATE "GameRounds" SET "TakeHalfUsed" = "TakeHalfUsed"
                WHERE NOT "IsPayoutSettled"
                  AND ("TakeHalfUsed" OR COALESCE(("DoubleUpSession"->>'currentRoundIndex')::integer, 0) > 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER fence_legacy_take_half ON "GameRounds";
                DROP FUNCTION lucky5_fence_legacy_take_half();
                """);

            migrationBuilder.DropColumn(
                name: "LastTakeHalfStep",
                table: "GameRounds");
        }
    }
}
