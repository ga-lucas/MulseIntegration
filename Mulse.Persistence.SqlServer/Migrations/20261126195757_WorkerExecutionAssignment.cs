using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mulse.Persistence.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class WorkerExecutionAssignment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "WorkerAssignment",
                table: "Executions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WorkerIncarnation",
                table: "Executions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Executions_WorkerAssignment",
                table: "Executions",
                sql: "(\"WorkerIncarnation\" IS NULL AND \"WorkerAssignment\" IS NULL) OR (\"WorkerIncarnation\" IS NOT NULL AND \"WorkerAssignment\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Executions_WorkerAssignment",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "WorkerAssignment",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "WorkerIncarnation",
                table: "Executions");
        }
    }
}
