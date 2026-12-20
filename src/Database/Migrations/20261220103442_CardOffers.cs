using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sanakan.Database.Migrations
{
    /// <inheritdoc />
    public partial class CardOffers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<ulong>(
                name: "OfferId",
                table: "CardExchanges",
                type: "bigint unsigned",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CardOffers",
                columns: table => new
                {
                    Id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    User1Id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    User2Id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    AwaitingUserId = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    User1Tag = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    User2Tag = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardOffers", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "CardOfferCards",
                columns: table => new
                {
                    OfferId = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    CardId = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    FromUserId = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardOfferCards", x => new { x.OfferId, x.CardId });
                    table.ForeignKey(
                        name: "FK_CardOfferCards_CardOffers_OfferId",
                        column: x => x.OfferId,
                        principalTable: "CardOffers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_CardOffers_User1Id_Status",
                table: "CardOffers",
                columns: new[] { "User1Id", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_CardOffers_User2Id_Status",
                table: "CardOffers",
                columns: new[] { "User2Id", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CardOfferCards");

            migrationBuilder.DropTable(
                name: "CardOffers");

            migrationBuilder.DropColumn(
                name: "OfferId",
                table: "CardExchanges");
        }
    }
}
