using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class UnifiedTaskScheduler : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Legacy task rows lack TaskJob, Locality, SlotPolicy, SpoolRole, and normalized lock
            // metadata; clear them cleanly on upgrade instead of leaving unparseable enum values.
            migrationBuilder.Sql("""DELETE FROM "PersistedTasks";""");

            migrationBuilder.AddColumn<string>(
                name: "AssignedWorkerId",
                table: "PersistedTasks",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "Attempt",
                table: "PersistedTasks",
                type: "integer",
                nullable: false,
                defaultValue: 0
            );

            migrationBuilder.AddColumn<string>(
                name: "DedupKey",
                table: "PersistedTasks",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "ErrorSummary",
                table: "PersistedTasks",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "GroupKey",
                table: "PersistedTasks",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<bool>(
                name: "IsCancellable",
                table: "PersistedTasks",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<int>(
                name: "JobId",
                table: "PersistedTasks",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<DateTime>(
                name: "LastHeartbeatUtc",
                table: "PersistedTasks",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<DateTime>(
                name: "LeaseExpiresAtUtc",
                table: "PersistedTasks",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "Locality",
                table: "PersistedTasks",
                type: "text",
                nullable: false,
                defaultValue: ""
            );

            migrationBuilder.AddColumn<DateTime>(
                name: "NotBeforeUtc",
                table: "PersistedTasks",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "PreferredEngineIdentity",
                table: "PersistedTasks",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "Priority",
                table: "PersistedTasks",
                type: "integer",
                nullable: false,
                defaultValue: 0
            );

            migrationBuilder.AddColumn<string>(
                name: "RequiredCapabilities",
                table: "PersistedTasks",
                type: "text",
                nullable: false,
                defaultValue: ""
            );

            migrationBuilder.AddColumn<string>(
                name: "SlotPolicy",
                table: "PersistedTasks",
                type: "text",
                nullable: false,
                defaultValue: ""
            );

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "PersistedTasks",
                type: "integer",
                nullable: false,
                defaultValue: 0
            );

            migrationBuilder.AddColumn<string>(
                name: "SpoolRole",
                table: "PersistedTasks",
                type: "text",
                nullable: false,
                defaultValue: ""
            );

            migrationBuilder.AddColumn<DateTime>(
                name: "StartedAt",
                table: "PersistedTasks",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "TaskType",
                table: "PersistedTasks",
                type: "text",
                nullable: false,
                defaultValue: ""
            );

            migrationBuilder.CreateTable(
                name: "PersistedTaskDependencies",
                columns: table => new
                {
                    TaskId = table.Column<int>(type: "integer", nullable: false),
                    DependsOnTaskId = table.Column<int>(type: "integer", nullable: false),
                    Condition = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersistedTaskDependencies", x => new
                    {
                        x.TaskId,
                        x.DependsOnTaskId,
                    });
                    table.ForeignKey(
                        name: "FK_PersistedTaskDependencies_PersistedTasks_DependsOnTaskId",
                        column: x => x.DependsOnTaskId,
                        principalTable: "PersistedTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_PersistedTaskDependencies_PersistedTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "PersistedTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "PersistedTaskLocks",
                columns: table => new
                {
                    TaskId = table.Column<int>(type: "integer", nullable: false),
                    ScopeKind = table.Column<string>(type: "text", nullable: false),
                    ScopeId = table.Column<int>(type: "integer", nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersistedTaskLocks", x => new
                    {
                        x.TaskId,
                        x.ScopeKind,
                        x.ScopeId,
                        x.Mode,
                    });
                    table.ForeignKey(
                        name: "FK_PersistedTaskLocks_PersistedTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "PersistedTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "TaskJobs",
                columns: table => new
                {
                    Id = table
                        .Column<int>(type: "integer", nullable: false)
                        .Annotation(
                            "Npgsql:ValueGenerationStrategy",
                            NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                        ),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Origin = table.Column<string>(type: "text", nullable: false),
                    StagingKey = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    FinishedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    ErrorSummary = table.Column<string>(type: "text", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskJobs", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTasks_DedupKey_Status",
                table: "PersistedTasks",
                columns: new[] { "DedupKey", "Status" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTasks_JobId",
                table: "PersistedTasks",
                column: "JobId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTasks_Status_Priority_SortOrder_Id",
                table: "PersistedTasks",
                columns: new[] { "Status", "Priority", "SortOrder", "Id" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTasks_Status_ProcessedAt_Id",
                table: "PersistedTasks",
                columns: new[] { "Status", "ProcessedAt", "Id" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTasks_TaskType",
                table: "PersistedTasks",
                column: "TaskType"
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTaskDependencies_DependsOnTaskId",
                table: "PersistedTaskDependencies",
                column: "DependsOnTaskId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_PersistedTaskLocks_ScopeKind_ScopeId",
                table: "PersistedTaskLocks",
                columns: new[] { "ScopeKind", "ScopeId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_TaskJobs_CreatedAt",
                table: "TaskJobs",
                column: "CreatedAt"
            );

            migrationBuilder.CreateIndex(
                name: "IX_TaskJobs_FinishedAt",
                table: "TaskJobs",
                column: "FinishedAt"
            );

            migrationBuilder.CreateIndex(
                name: "IX_TaskJobs_StagingKey",
                table: "TaskJobs",
                column: "StagingKey"
            );

            migrationBuilder.CreateIndex(
                name: "IX_TaskJobs_Status",
                table: "TaskJobs",
                column: "Status"
            );

            migrationBuilder.CreateIndex(
                name: "IX_TaskJobs_Status_FinishedAt_Id",
                table: "TaskJobs",
                columns: new[] { "Status", "FinishedAt", "Id" }
            );

            migrationBuilder.AddForeignKey(
                name: "FK_PersistedTasks_TaskJobs_JobId",
                table: "PersistedTasks",
                column: "JobId",
                principalTable: "TaskJobs",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PersistedTasks_TaskJobs_JobId",
                table: "PersistedTasks"
            );

            migrationBuilder.DropTable(name: "PersistedTaskDependencies");

            migrationBuilder.DropTable(name: "PersistedTaskLocks");

            migrationBuilder.DropTable(name: "TaskJobs");

            migrationBuilder.DropIndex(
                name: "IX_PersistedTasks_DedupKey_Status",
                table: "PersistedTasks"
            );

            migrationBuilder.DropIndex(name: "IX_PersistedTasks_JobId", table: "PersistedTasks");

            migrationBuilder.DropIndex(
                name: "IX_PersistedTasks_Status_Priority_SortOrder_Id",
                table: "PersistedTasks"
            );

            migrationBuilder.DropIndex(
                name: "IX_PersistedTasks_Status_ProcessedAt_Id",
                table: "PersistedTasks"
            );

            migrationBuilder.DropIndex(name: "IX_PersistedTasks_TaskType", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "AssignedWorkerId", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "Attempt", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "DedupKey", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "ErrorSummary", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "GroupKey", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "IsCancellable", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "JobId", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "LastHeartbeatUtc", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "LeaseExpiresAtUtc", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "Locality", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "NotBeforeUtc", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "PreferredEngineIdentity", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "Priority", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "RequiredCapabilities", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "SlotPolicy", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "SortOrder", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "SpoolRole", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "StartedAt", table: "PersistedTasks");

            migrationBuilder.DropColumn(name: "TaskType", table: "PersistedTasks");
        }
    }
}
