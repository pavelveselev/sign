using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Invest.Sign.Router.PosDb.Migrations
{
    /// <inheritdoc />
    public partial class AddStageResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "stage_results",
                table: "sign_document",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "stage_results",
                table: "sign_document");
        }
    }
}
