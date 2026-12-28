using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class RestoreSqliteTaskPayloadIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // EF Core's SQLite migration generator defers the PersistedTasks table rebuild caused
            // by adding FK_PersistedTasks_TaskJobs_JobId until the end of UnifiedTaskScheduler,
            // which drops raw functional indexes. Recreate them here after the rebuild completes.
            if (migrationBuilder.ActiveProvider.Contains("Sqlite"))
            {
                migrationBuilder.Sql(
                    "CREATE INDEX IF NOT EXISTS IX_PersistedTasks_Type ON PersistedTasks (Data->>'$.$type')"
                );
                migrationBuilder.Sql(
                    "CREATE INDEX IF NOT EXISTS IX_PersistedTasks_ChapterId ON PersistedTasks (Data->>'$.ChapterId')"
                );
                migrationBuilder.Sql(
                    "CREATE INDEX IF NOT EXISTS IX_PersistedTasks_Type_ChapterId ON PersistedTasks (Data->>'$.$type', Data->>'$.ChapterId')"
                );
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider.Contains("Sqlite"))
            {
                migrationBuilder.Sql("DROP INDEX IF EXISTS IX_PersistedTasks_Type_ChapterId");
                migrationBuilder.Sql("DROP INDEX IF EXISTS IX_PersistedTasks_ChapterId");
                migrationBuilder.Sql("DROP INDEX IF EXISTS IX_PersistedTasks_Type");
            }
        }
    }
}
