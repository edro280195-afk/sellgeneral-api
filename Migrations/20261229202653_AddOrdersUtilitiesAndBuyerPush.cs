using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace EntregasApi.Migrations
{
    /// <inheritdoc />
    public partial class AddOrdersUtilitiesAndBuyerPush : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AccountId",
                table: "PushSubscriptions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "cash_price",
                table: "products",
                type: "numeric(12,2)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DeliveredWithoutPayment",
                table: "Orders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeliveredWithoutPaymentAt",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsOpenDate",
                table: "Orders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "PackagesConfirmed",
                table: "Orders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "PackagesReminderSentAt",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UnpaidDeliveryReason",
                table: "Orders",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FacebookProfileUrl",
                table: "Clients",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DailyExchangeRate",
                table: "AppSettings",
                type: "numeric",
                nullable: false,
                defaultValue: 18m);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExchangeRateUpdatedAt",
                table: "AppSettings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrderPaymentReports",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BusinessId = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    OrderId = table.Column<int>(type: "integer", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(10,2)", nullable: false),
                    Method = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Reference = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ProofImageUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReviewedBy = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    RejectionReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConfirmedPaymentId = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderPaymentReports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrderPaymentReports_Businesses_BusinessId",
                        column: x => x.BusinessId,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OrderPaymentReports_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OrderReminders",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BusinessId = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    OrderId = table.Column<int>(type: "integer", nullable: false),
                    TargetAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LeadMinutes = table.Column<int>(type: "integer", nullable: false),
                    RemindAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderReminders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrderReminders_Businesses_BusinessId",
                        column: x => x.BusinessId,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OrderReminders_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PushSub_Role_AccountId",
                table: "PushSubscriptions",
                columns: new[] { "Role", "AccountId" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderPaymentReports_BusinessId",
                table: "OrderPaymentReports",
                column: "BusinessId");

            migrationBuilder.CreateIndex(
                name: "IX_OrderPaymentReports_BusinessId_Status_CreatedAt",
                table: "OrderPaymentReports",
                columns: new[] { "BusinessId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderPaymentReports_OrderId",
                table: "OrderPaymentReports",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_OrderReminders_BusinessId",
                table: "OrderReminders",
                column: "BusinessId");

            migrationBuilder.CreateIndex(
                name: "IX_OrderReminders_OrderId",
                table: "OrderReminders",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrderReminders_SentAt_RemindAt",
                table: "OrderReminders",
                columns: new[] { "SentAt", "RemindAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrderPaymentReports");

            migrationBuilder.DropTable(
                name: "OrderReminders");

            migrationBuilder.DropIndex(
                name: "IX_PushSub_Role_AccountId",
                table: "PushSubscriptions");

            migrationBuilder.DropColumn(
                name: "AccountId",
                table: "PushSubscriptions");

            migrationBuilder.DropColumn(
                name: "cash_price",
                table: "products");

            migrationBuilder.DropColumn(
                name: "DeliveredWithoutPayment",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "DeliveredWithoutPaymentAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "IsOpenDate",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackagesConfirmed",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackagesReminderSentAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "UnpaidDeliveryReason",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "FacebookProfileUrl",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "DailyExchangeRate",
                table: "AppSettings");

            migrationBuilder.DropColumn(
                name: "ExchangeRateUpdatedAt",
                table: "AppSettings");
        }
    }
}
