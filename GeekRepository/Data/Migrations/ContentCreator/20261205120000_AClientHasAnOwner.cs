using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GeekRepository.Data.Migrations.ContentCreator
{
    /// <summary>
    /// A client has an owner, and a person sees only the clients they own (Jeff, 2026-12-05).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>gcc_clients.owner_user_id</c>: the person who made the client, from their token. Every client that exists now gets
    /// null, and null is the operator's: only the operator (<c>REPURPOSING_RAG_OWNER_USER_ID</c>, which GeekAPI sends with each
    /// question) sees those. Nothing is backfilled, because nothing records who made them.
    /// </para>
    /// <para>
    /// The one unique name becomes two rules: unique among the ownerless clients, which is the rule every existing row already
    /// keeps, so the new index cannot fail on them; and unique per owner among owned clients, which no row is yet.
    /// </para>
    /// </remarks>
    public partial class AClientHasAnOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "owner_user_id",
                schema: "content_creator",
                table: "gcc_clients",
                type: "uuid",
                nullable: true);

            migrationBuilder.DropIndex(
                name: "ix_gcc_clients_name_unique",
                schema: "content_creator",
                table: "gcc_clients");

            migrationBuilder.CreateIndex(
                name: "ix_gcc_clients_operator_name_unique",
                schema: "content_creator",
                table: "gcc_clients",
                column: "Name",
                unique: true,
                filter: "owner_user_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_gcc_clients_owner_name_unique",
                schema: "content_creator",
                table: "gcc_clients",
                columns: new[] { "owner_user_id", "Name" },
                unique: true,
                filter: "owner_user_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_gcc_clients_owner_name_unique",
                schema: "content_creator",
                table: "gcc_clients");

            migrationBuilder.DropIndex(
                name: "ix_gcc_clients_operator_name_unique",
                schema: "content_creator",
                table: "gcc_clients");

            migrationBuilder.DropColumn(
                name: "owner_user_id",
                schema: "content_creator",
                table: "gcc_clients");

            migrationBuilder.CreateIndex(
                name: "ix_gcc_clients_name_unique",
                schema: "content_creator",
                table: "gcc_clients",
                column: "Name",
                unique: true);
        }
    }
}
