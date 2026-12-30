using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntregasApi.Migrations
{
    /// <inheritdoc />
    public partial class IsolateTenantChatAndAuditRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BusinessId",
                table: "ClientMergeAudits",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AlterColumn<int>(
                name: "BusinessId",
                table: "ClientClaimAudits",
                type: "integer",
                nullable: false,
                defaultValue: 1,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<int>(
                name: "BusinessId",
                table: "ChatMessages",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            // Los chats históricos viven bajo su ruta o entrega. Recuperamos el
            // tenant desde ese padre antes de activar el filtro global.
            migrationBuilder.Sql(@"
                UPDATE ""ChatMessages"" AS message
                SET ""BusinessId"" = route.""BusinessId""
                FROM ""DeliveryRoutes"" AS route
                WHERE message.""DeliveryRouteId"" = route.""Id"";

                UPDATE ""ChatMessages"" AS message
                SET ""BusinessId"" = delivery.""BusinessId""
                FROM ""Deliveries"" AS delivery
                WHERE message.""DeliveryId"" = delivery.""Id""
                  AND NOT EXISTS (
                      SELECT 1 FROM ""DeliveryRoutes"" AS route
                      WHERE route.""Id"" = message.""DeliveryRouteId""
                  );

                UPDATE ""ClientMergeAudits"" AS audit
                SET ""BusinessId"" = client.""BusinessId""
                FROM ""Clients"" AS client
                WHERE audit.""TargetClientId"" = client.""Id"";

                UPDATE ""ClientMergeAudits"" AS audit
                SET ""BusinessId"" = client.""BusinessId""
                FROM ""Clients"" AS client
                WHERE audit.""SourceClientId"" = client.""Id""
                  AND NOT EXISTS (
                      SELECT 1 FROM ""Clients"" AS target
                      WHERE target.""Id"" = audit.""TargetClientId""
                  );

                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT 1
                        FROM ""ChatMessages"" AS message
                        WHERE NOT EXISTS (
                            SELECT 1 FROM ""DeliveryRoutes"" AS route
                            WHERE route.""Id"" = message.""DeliveryRouteId""
                        )
                          AND NOT EXISTS (
                            SELECT 1 FROM ""Deliveries"" AS delivery
                            WHERE delivery.""Id"" = message.""DeliveryId""
                        )
                    ) THEN
                        RAISE EXCEPTION 'No se pudo determinar el negocio de uno o más mensajes de chat históricos.';
                    END IF;

                    IF EXISTS (
                        SELECT 1
                        FROM ""ChatMessages"" AS message
                        JOIN ""DeliveryRoutes"" AS route
                          ON route.""Id"" = message.""DeliveryRouteId""
                        JOIN ""Deliveries"" AS delivery
                          ON delivery.""Id"" = message.""DeliveryId""
                        WHERE route.""BusinessId"" <> delivery.""BusinessId""
                    ) THEN
                        RAISE EXCEPTION 'Un mensaje de chat relaciona una ruta y entrega de negocios distintos.';
                    END IF;

                    IF EXISTS (
                        SELECT 1
                        FROM ""ClientMergeAudits"" AS audit
                        JOIN ""Clients"" AS source ON source.""Id"" = audit.""SourceClientId""
                        JOIN ""Clients"" AS target ON target.""Id"" = audit.""TargetClientId""
                        WHERE source.""BusinessId"" <> target.""BusinessId""
                    ) OR EXISTS (
                        SELECT 1
                        FROM ""ClientMergeAudits"" AS audit
                        WHERE NOT EXISTS (
                            SELECT 1 FROM ""Clients"" AS source
                            WHERE source.""Id"" = audit.""SourceClientId""
                        )
                          AND NOT EXISTS (
                            SELECT 1 FROM ""Clients"" AS target
                            WHERE target.""Id"" = audit.""TargetClientId""
                        )
                    ) THEN
                        RAISE EXCEPTION 'No se pudo determinar un negocio único para una auditoría de fusión de clientas.';
                    END IF;
                END;
                $$;
            ");

            // El valor 1 solo sirve durante el backfill. No debe quedar como
            // valor predeterminado para registros nuevos de otros negocios.
            migrationBuilder.AlterColumn<int>(
                name: "BusinessId",
                table: "ClientMergeAudits",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 1);

            migrationBuilder.AlterColumn<int>(
                name: "BusinessId",
                table: "ChatMessages",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "IX_ClientMergeAudits_BusinessId",
                table: "ClientMergeAudits",
                column: "BusinessId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientClaimAudits_BusinessId",
                table: "ClientClaimAudits",
                column: "BusinessId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_BusinessId",
                table: "ChatMessages",
                column: "BusinessId");

            migrationBuilder.AddForeignKey(
                name: "FK_ChatMessages_Businesses_BusinessId",
                table: "ChatMessages",
                column: "BusinessId",
                principalTable: "Businesses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClientClaimAudits_Businesses_BusinessId",
                table: "ClientClaimAudits",
                column: "BusinessId",
                principalTable: "Businesses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClientMergeAudits_Businesses_BusinessId",
                table: "ClientMergeAudits",
                column: "BusinessId",
                principalTable: "Businesses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_Businesses_BusinessId",
                table: "ChatMessages");

            migrationBuilder.DropForeignKey(
                name: "FK_ClientClaimAudits_Businesses_BusinessId",
                table: "ClientClaimAudits");

            migrationBuilder.DropForeignKey(
                name: "FK_ClientMergeAudits_Businesses_BusinessId",
                table: "ClientMergeAudits");

            migrationBuilder.DropIndex(
                name: "IX_ClientMergeAudits_BusinessId",
                table: "ClientMergeAudits");

            migrationBuilder.DropIndex(
                name: "IX_ClientClaimAudits_BusinessId",
                table: "ClientClaimAudits");

            migrationBuilder.DropIndex(
                name: "IX_ChatMessages_BusinessId",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "BusinessId",
                table: "ClientMergeAudits");

            migrationBuilder.DropColumn(
                name: "BusinessId",
                table: "ChatMessages");

            migrationBuilder.AlterColumn<int>(
                name: "BusinessId",
                table: "ClientClaimAudits",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 1);
        }
    }
}
