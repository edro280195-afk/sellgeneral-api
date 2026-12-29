using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntregasApi.Migrations
{
    /// <inheritdoc />
    public partial class AddTandaParityMixedItemsCurrencyAndPaymentProofs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "currency",
                table: "tandas",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "MXN");

            migrationBuilder.AddColumn<decimal>(
                name: "exchange_rate",
                table: "tandas",
                type: "numeric(12,4)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "item_cost",
                table: "tandas",
                type: "numeric(12,2)",
                nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "weekly_amount",
                table: "tanda_participants",
                type: "numeric(12,2)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "currency",
                table: "tanda_participants",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "exchange_rate",
                table: "tanda_participants",
                type: "numeric(12,4)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "item_cost",
                table: "tanda_participants",
                type: "numeric(12,2)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "public_access_token",
                table: "tanda_participants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.Sql(
                "UPDATE tanda_participants SET public_access_token = md5(random()::text || clock_timestamp()::text || id::text) || md5(id::text || clock_timestamp()::text) WHERE public_access_token IS NULL OR public_access_token = '';");

            migrationBuilder.AlterColumn<string>(
                name: "public_access_token",
                table: "tanda_participants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64,
                oldNullable: true);

            migrationBuilder.AddColumn<int>(
                name: "delivery_id",
                table: "payments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "delivery_route_id",
                table: "payments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "deposit_date",
                table: "payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ocr_amount",
                table: "payments",
                type: "numeric(12,2)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ocr_confidence",
                table: "payments",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ocr_text",
                table: "payments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "payment_method",
                table: "payments",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proof_url",
                table: "payments",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "registered_by",
                table: "payments",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "tanda_participant_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    business_id = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    participant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: true),
                    product_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    unit_price = table.Column<decimal>(type: "numeric(12,2)", nullable: false),
                    weekly_amount = table.Column<decimal>(type: "numeric(12,2)", nullable: true),
                    variant = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tanda_participant_items", x => x.id);
                    table.ForeignKey(
                        name: "FK_tanda_participant_items_Businesses_business_id",
                        column: x => x.business_id,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tanda_participant_items_products_product_id",
                        column: x => x.product_id,
                        principalTable: "products",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_tanda_participant_items_tanda_participants_participant_id",
                        column: x => x.participant_id,
                        principalTable: "tanda_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "tanda_payment_proofs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    business_id = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    participant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tanda_id = table.Column<Guid>(type: "uuid", nullable: false),
                    week_number = table.Column<int>(type: "integer", nullable: false),
                    amount_claimed = table.Column<decimal>(type: "numeric(12,2)", nullable: false),
                    deposit_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ocr_amount = table.Column<decimal>(type: "numeric(12,2)", nullable: true),
                    ocr_text = table.Column<string>(type: "text", nullable: true),
                    ocr_confidence = table.Column<decimal>(type: "numeric", nullable: true),
                    file_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    file_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    submitted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    reviewed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reviewed_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    rejection_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    registered_payment_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tanda_payment_proofs", x => x.id);
                    table.ForeignKey(
                        name: "FK_tanda_payment_proofs_Businesses_business_id",
                        column: x => x.business_id,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tanda_payment_proofs_payments_registered_payment_id",
                        column: x => x.registered_payment_id,
                        principalTable: "payments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_tanda_payment_proofs_tanda_participants_participant_id",
                        column: x => x.participant_id,
                        principalTable: "tanda_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_tanda_payment_proofs_tandas_tanda_id",
                        column: x => x.tanda_id,
                        principalTable: "tandas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TandaParticipant_PublicAccessToken",
                table: "tanda_participants",
                column: "public_access_token",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_payments_delivery_route_id",
                table: "payments",
                column: "delivery_route_id");

            migrationBuilder.CreateIndex(
                name: "IX_tanda_participant_items_business_id",
                table: "tanda_participant_items",
                column: "business_id");

            migrationBuilder.CreateIndex(
                name: "IX_tanda_participant_items_participant_id",
                table: "tanda_participant_items",
                column: "participant_id");

            migrationBuilder.CreateIndex(
                name: "IX_tanda_participant_items_product_id",
                table: "tanda_participant_items",
                column: "product_id");

            migrationBuilder.CreateIndex(
                name: "IX_tanda_payment_proofs_business_id",
                table: "tanda_payment_proofs",
                column: "business_id");

            migrationBuilder.CreateIndex(
                name: "IX_tanda_payment_proofs_registered_payment_id",
                table: "tanda_payment_proofs",
                column: "registered_payment_id");

            migrationBuilder.CreateIndex(
                name: "IX_tanda_payment_proofs_tanda_id",
                table: "tanda_payment_proofs",
                column: "tanda_id");

            migrationBuilder.CreateIndex(
                name: "IX_TandaPaymentProof_Participant_Week",
                table: "tanda_payment_proofs",
                columns: new[] { "participant_id", "week_number" });

            migrationBuilder.CreateIndex(
                name: "IX_TandaPaymentProof_Status",
                table: "tanda_payment_proofs",
                column: "status");

            migrationBuilder.AddForeignKey(
                name: "FK_payments_DeliveryRoutes_delivery_route_id",
                table: "payments",
                column: "delivery_route_id",
                principalTable: "DeliveryRoutes",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_payments_DeliveryRoutes_delivery_route_id",
                table: "payments");

            migrationBuilder.DropTable(
                name: "tanda_participant_items");

            migrationBuilder.DropTable(
                name: "tanda_payment_proofs");

            migrationBuilder.DropIndex(
                name: "IX_TandaParticipant_PublicAccessToken",
                table: "tanda_participants");

            migrationBuilder.DropIndex(
                name: "IX_payments_delivery_route_id",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "currency",
                table: "tandas");

            migrationBuilder.DropColumn(
                name: "exchange_rate",
                table: "tandas");

            migrationBuilder.DropColumn(
                name: "item_cost",
                table: "tandas");

            migrationBuilder.DropColumn(
                name: "currency",
                table: "tanda_participants");

            migrationBuilder.DropColumn(
                name: "exchange_rate",
                table: "tanda_participants");

            migrationBuilder.DropColumn(
                name: "item_cost",
                table: "tanda_participants");

            migrationBuilder.DropColumn(
                name: "public_access_token",
                table: "tanda_participants");

            migrationBuilder.DropColumn(
                name: "delivery_id",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "delivery_route_id",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "deposit_date",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "ocr_amount",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "ocr_confidence",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "ocr_text",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "payment_method",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "proof_url",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "registered_by",
                table: "payments");

            migrationBuilder.AlterColumn<decimal>(
                name: "weekly_amount",
                table: "tanda_participants",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldNullable: true);
        }
    }
}
