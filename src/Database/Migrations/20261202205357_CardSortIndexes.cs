using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sanakan.Database.Migrations
{
    /// <inheritdoc />
    public partial class CardSortIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Cards_BorderOverflow",
                table: "Cards",
                column: "BorderOverflow");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_Cursed",
                table: "Cards",
                column: "Cursed");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_ExpCnt",
                table: "Cards",
                column: "ExpCnt");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_IsTradable",
                table: "Cards",
                column: "IsTradable");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_MarketValue",
                table: "Cards",
                column: "MarketValue");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_Name_Character",
                table: "Cards",
                columns: new[] { "Name", "Character" });

            migrationBuilder.CreateIndex(
                name: "IX_Cards_RestartCnt",
                table: "Cards",
                column: "RestartCnt");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_Title_Character",
                table: "Cards",
                columns: new[] { "Title", "Character" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Cards_BorderOverflow",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_Cursed",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_ExpCnt",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_IsTradable",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_MarketValue",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_Name_Character",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_RestartCnt",
                table: "Cards");

            migrationBuilder.DropIndex(
                name: "IX_Cards_Title_Character",
                table: "Cards");
        }
    }
}
