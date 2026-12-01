using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamExpense.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SimplifyPaymentWebhookEvent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PaymentWebhookEvents_Companies_CompanyId",
                table: "PaymentWebhookEvents");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentWebhookEvents_Expenses_ExpenseId",
                table: "PaymentWebhookEvents");

            migrationBuilder.DropIndex(
                name: "IX_PaymentWebhookEvents_CompanyId",
                table: "PaymentWebhookEvents");

            migrationBuilder.DropIndex(
                name: "IX_PaymentWebhookEvents_ExpenseId",
                table: "PaymentWebhookEvents");

            migrationBuilder.DropColumn(
                name: "CompanyId",
                table: "PaymentWebhookEvents");

            migrationBuilder.DropColumn(
                name: "ExpenseId",
                table: "PaymentWebhookEvents");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CompanyId",
                table: "PaymentWebhookEvents",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "ExpenseId",
                table: "PaymentWebhookEvents",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateIndex(
                name: "IX_PaymentWebhookEvents_CompanyId",
                table: "PaymentWebhookEvents",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentWebhookEvents_ExpenseId",
                table: "PaymentWebhookEvents",
                column: "ExpenseId");

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentWebhookEvents_Companies_CompanyId",
                table: "PaymentWebhookEvents",
                column: "CompanyId",
                principalTable: "Companies",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentWebhookEvents_Expenses_ExpenseId",
                table: "PaymentWebhookEvents",
                column: "ExpenseId",
                principalTable: "Expenses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
