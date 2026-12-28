using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddUpscaleModelFileModelIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Model",
                table: "UpscaleModelFiles",
                type: "INTEGER",
                nullable: true
            );

            // Data backfill before the unique Model index is created:
            // 1. known shipped rows get their explicit Model enum value (custom rows stay NULL);
            // 2. every row is renumbered to the identity invariant — known rows to (int)Model
            //    (1..64), custom rows to reserved ids >= 1_000_000 — with referring
            //    ChapterPageUpscales.ModelFileId values following the new ids;
            // 3. the identity sequence is moved into the reserved custom range so future
            //    store-generated ids cannot collide with the deterministic known ids.
            migrationBuilder.Sql(
                """
                UPDATE "UpscaleModelFiles"
                SET "Model" = CASE "FileName"
                                WHEN '2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx' THEN 1
                                WHEN '2x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx' THEN 2
                                WHEN '2x_MangaJaNai_1400p_V1_ESRGAN_70k.onnx' THEN 3
                                WHEN '2x_MangaJaNai_1500p_V1_ESRGAN_90k.onnx' THEN 4
                                WHEN '2x_MangaJaNai_1600p_V1_ESRGAN_90k.onnx' THEN 5
                                WHEN '2x_MangaJaNai_1920p_V1_ESRGAN_70k.onnx' THEN 6
                                WHEN '2x_MangaJaNai_2048p_V1_ESRGAN_95k.onnx' THEN 7
                                WHEN '4x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx' THEN 8
                                WHEN '4x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx' THEN 9
                                WHEN '4x_MangaJaNai_1400p_V1_ESRGAN_105k.onnx' THEN 10
                                WHEN '4x_MangaJaNai_1500p_V1_ESRGAN_105k.onnx' THEN 11
                                WHEN '4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx' THEN 12
                                WHEN '4x_MangaJaNai_1920p_V1_ESRGAN_105k.onnx' THEN 13
                                WHEN '4x_MangaJaNai_2048p_V1_ESRGAN_70k.onnx' THEN 14
                                WHEN '2x_IllustrationJaNai_V1_ESRGAN_120k.onnx' THEN 15
                                WHEN '4x_IllustrationJaNai_V1_DAT2_190k.onnx' THEN 16
                                WHEN '4x_IllustrationJaNai_V1_ESRGAN_135k.onnx' THEN 17
                                WHEN '2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k.onnx' THEN 18
                                WHEN '4x_IllustrationJaNai_V2standard_DAT2_27k.onnx' THEN 19
                                WHEN '4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx' THEN 20
                                WHEN '4x_IllustrationJaNai_V2standard_FDAT_XL_18k.onnx' THEN 21
                                WHEN '2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp16.onnx' THEN 22
                                WHEN '2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16.onnx' THEN 23
                                WHEN '4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx' THEN 24
                                WHEN '4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp16.onnx' THEN 25
                                WHEN '4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_bf16.onnx' THEN 26
                                WHEN '2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp16.onnx' THEN 27
                                WHEN '2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp16.onnx' THEN 28
                                WHEN '4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx' THEN 29
                                WHEN '4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx' THEN 30
                                WHEN '4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx' THEN 31
                                WHEN '4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx' THEN 32
                                WHEN '2x_MangaJaNai_1200p_V1_ESRGAN_70k_fp32.onnx' THEN 33
                                WHEN '2x_MangaJaNai_1300p_V1_ESRGAN_75k_fp32.onnx' THEN 34
                                WHEN '2x_MangaJaNai_1400p_V1_ESRGAN_70k_fp32.onnx' THEN 35
                                WHEN '2x_MangaJaNai_1500p_V1_ESRGAN_90k_fp32.onnx' THEN 36
                                WHEN '2x_MangaJaNai_1600p_V1_ESRGAN_90k_fp32.onnx' THEN 37
                                WHEN '2x_MangaJaNai_1920p_V1_ESRGAN_70k_fp32.onnx' THEN 38
                                WHEN '2x_MangaJaNai_2048p_V1_ESRGAN_95k_fp32.onnx' THEN 39
                                WHEN '4x_MangaJaNai_1200p_V1_ESRGAN_70k_fp32.onnx' THEN 40
                                WHEN '4x_MangaJaNai_1300p_V1_ESRGAN_75k_fp32.onnx' THEN 41
                                WHEN '4x_MangaJaNai_1400p_V1_ESRGAN_105k_fp32.onnx' THEN 42
                                WHEN '4x_MangaJaNai_1500p_V1_ESRGAN_105k_fp32.onnx' THEN 43
                                WHEN '4x_MangaJaNai_1600p_V1_ESRGAN_70k_fp32.onnx' THEN 44
                                WHEN '4x_MangaJaNai_1920p_V1_ESRGAN_105k_fp32.onnx' THEN 45
                                WHEN '4x_MangaJaNai_2048p_V1_ESRGAN_70k_fp32.onnx' THEN 46
                                WHEN '2x_IllustrationJaNai_V1_ESRGAN_120k_fp32.onnx' THEN 47
                                WHEN '4x_IllustrationJaNai_V1_DAT2_190k_fp32.onnx' THEN 48
                                WHEN '4x_IllustrationJaNai_V1_ESRGAN_135k_fp32.onnx' THEN 49
                                WHEN '2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k_fp32.onnx' THEN 50
                                WHEN '4x_IllustrationJaNai_V2standard_DAT2_27k_fp32.onnx' THEN 51
                                WHEN '4x_IllustrationJaNai_V2standard_FDAT_M_52k_fp32.onnx' THEN 52
                                WHEN '4x_IllustrationJaNai_V2standard_FDAT_XL_18k_fp32.onnx' THEN 53
                                WHEN '2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp32.onnx' THEN 54
                                WHEN '2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp32.onnx' THEN 55
                                WHEN '4x_IllustrationJaNai_V3denoise_DAT2_27k_fp32.onnx' THEN 56
                                WHEN '4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp32.onnx' THEN 57
                                WHEN '4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_fp32.onnx' THEN 58
                                WHEN '2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp32.onnx' THEN 59
                                WHEN '2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp32.onnx' THEN 60
                                WHEN '4x_IllustrationJaNai_V3detail_DAT2_28k_fp32.onnx' THEN 61
                                WHEN '4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx' THEN 62
                                WHEN '4x_IllustrationJaNai_V3detail_FDAT_XL_27k_fp32.onnx' THEN 63
                                WHEN '4x_IllustrationJaNai_V3detail_HAT_L_28k_fp32.onnx' THEN 64
                    ELSE NULL
                END
                WHERE "FileName" IN (
                                '2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx',
                                '2x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx',
                                '2x_MangaJaNai_1400p_V1_ESRGAN_70k.onnx',
                                '2x_MangaJaNai_1500p_V1_ESRGAN_90k.onnx',
                                '2x_MangaJaNai_1600p_V1_ESRGAN_90k.onnx',
                                '2x_MangaJaNai_1920p_V1_ESRGAN_70k.onnx',
                                '2x_MangaJaNai_2048p_V1_ESRGAN_95k.onnx',
                                '4x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx',
                                '4x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx',
                                '4x_MangaJaNai_1400p_V1_ESRGAN_105k.onnx',
                                '4x_MangaJaNai_1500p_V1_ESRGAN_105k.onnx',
                                '4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx',
                                '4x_MangaJaNai_1920p_V1_ESRGAN_105k.onnx',
                                '4x_MangaJaNai_2048p_V1_ESRGAN_70k.onnx',
                                '2x_IllustrationJaNai_V1_ESRGAN_120k.onnx',
                                '4x_IllustrationJaNai_V1_DAT2_190k.onnx',
                                '4x_IllustrationJaNai_V1_ESRGAN_135k.onnx',
                                '2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k.onnx',
                                '4x_IllustrationJaNai_V2standard_DAT2_27k.onnx',
                                '4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx',
                                '4x_IllustrationJaNai_V2standard_FDAT_XL_18k.onnx',
                                '2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp16.onnx',
                                '2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16.onnx',
                                '4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx',
                                '4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp16.onnx',
                                '4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_bf16.onnx',
                                '2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp16.onnx',
                                '2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp16.onnx',
                                '4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx',
                                '4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx',
                                '4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx',
                                '4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx',
                                '2x_MangaJaNai_1200p_V1_ESRGAN_70k_fp32.onnx',
                                '2x_MangaJaNai_1300p_V1_ESRGAN_75k_fp32.onnx',
                                '2x_MangaJaNai_1400p_V1_ESRGAN_70k_fp32.onnx',
                                '2x_MangaJaNai_1500p_V1_ESRGAN_90k_fp32.onnx',
                                '2x_MangaJaNai_1600p_V1_ESRGAN_90k_fp32.onnx',
                                '2x_MangaJaNai_1920p_V1_ESRGAN_70k_fp32.onnx',
                                '2x_MangaJaNai_2048p_V1_ESRGAN_95k_fp32.onnx',
                                '4x_MangaJaNai_1200p_V1_ESRGAN_70k_fp32.onnx',
                                '4x_MangaJaNai_1300p_V1_ESRGAN_75k_fp32.onnx',
                                '4x_MangaJaNai_1400p_V1_ESRGAN_105k_fp32.onnx',
                                '4x_MangaJaNai_1500p_V1_ESRGAN_105k_fp32.onnx',
                                '4x_MangaJaNai_1600p_V1_ESRGAN_70k_fp32.onnx',
                                '4x_MangaJaNai_1920p_V1_ESRGAN_105k_fp32.onnx',
                                '4x_MangaJaNai_2048p_V1_ESRGAN_70k_fp32.onnx',
                                '2x_IllustrationJaNai_V1_ESRGAN_120k_fp32.onnx',
                                '4x_IllustrationJaNai_V1_DAT2_190k_fp32.onnx',
                                '4x_IllustrationJaNai_V1_ESRGAN_135k_fp32.onnx',
                                '2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k_fp32.onnx',
                                '4x_IllustrationJaNai_V2standard_DAT2_27k_fp32.onnx',
                                '4x_IllustrationJaNai_V2standard_FDAT_M_52k_fp32.onnx',
                                '4x_IllustrationJaNai_V2standard_FDAT_XL_18k_fp32.onnx',
                                '2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp32.onnx',
                                '2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp32.onnx',
                                '4x_IllustrationJaNai_V3denoise_DAT2_27k_fp32.onnx',
                                '4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp32.onnx',
                                '4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_fp32.onnx',
                                '2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp32.onnx',
                                '2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp32.onnx',
                                '4x_IllustrationJaNai_V3detail_DAT2_28k_fp32.onnx',
                                '4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx',
                                '4x_IllustrationJaNai_V3detail_FDAT_XL_27k_fp32.onnx',
                                '4x_IllustrationJaNai_V3detail_HAT_L_28k_fp32.onnx'
                );
                """
            );

            migrationBuilder.Sql(
                """
                CREATE TABLE "_UpscaleModelFileRenumberMap" (
                    "OldId" INTEGER NOT NULL PRIMARY KEY,
                    "NewId" INTEGER NOT NULL
                );
                INSERT INTO "_UpscaleModelFileRenumberMap" ("OldId", "NewId")
                SELECT "Id",
                       CASE
                           WHEN "Model" IS NOT NULL THEN "Model"
                           ELSE (
                               SELECT COALESCE(MAX("Other"."Id"), 999999)
                               FROM "UpscaleModelFiles" AS "Other"
                               WHERE "Other"."Id" >= 1000000
                           ) + ROW_NUMBER() OVER (
                               PARTITION BY CASE WHEN "Model" IS NULL THEN 1 ELSE 0 END
                               ORDER BY "Id"
                           )
                       END
                FROM "UpscaleModelFiles";
                CREATE TABLE "_UpscaleModelFilePageBackup" (
                    "ChapterId" INTEGER NOT NULL,
                    "PageIndex" INTEGER NOT NULL,
                    "OldModelFileId" INTEGER NOT NULL,
                    PRIMARY KEY ("ChapterId", "PageIndex")
                );
                INSERT INTO "_UpscaleModelFilePageBackup" ("ChapterId", "PageIndex", "OldModelFileId")
                SELECT "ChapterId", "PageIndex", "ModelFileId"
                FROM "ChapterPageUpscales"
                WHERE "ModelFileId" IS NOT NULL;
                UPDATE "ChapterPageUpscales" SET "ModelFileId" = NULL WHERE "ModelFileId" IS NOT NULL;
                UPDATE "UpscaleModelFiles" SET "Id" = -"Id";
                UPDATE "UpscaleModelFiles"
                SET "Id" = (
                    SELECT "m"."NewId"
                    FROM "_UpscaleModelFileRenumberMap" AS "m"
                    WHERE "m"."OldId" = -"UpscaleModelFiles"."Id"
                )
                WHERE EXISTS (
                    SELECT 1
                    FROM "_UpscaleModelFileRenumberMap" AS "m"
                    WHERE "m"."OldId" = -"UpscaleModelFiles"."Id"
                );
                UPDATE "ChapterPageUpscales"
                SET "ModelFileId" = (
                    SELECT "m"."NewId"
                    FROM "_UpscaleModelFilePageBackup" AS "b"
                    JOIN "_UpscaleModelFileRenumberMap" AS "m" ON "m"."OldId" = "b"."OldModelFileId"
                    WHERE "b"."ChapterId" = "ChapterPageUpscales"."ChapterId"
                      AND "b"."PageIndex" = "ChapterPageUpscales"."PageIndex"
                )
                WHERE EXISTS (
                    SELECT 1
                    FROM "_UpscaleModelFilePageBackup" AS "b"
                    WHERE "b"."ChapterId" = "ChapterPageUpscales"."ChapterId"
                      AND "b"."PageIndex" = "ChapterPageUpscales"."PageIndex"
                );
                DROP TABLE "_UpscaleModelFilePageBackup";
                DROP TABLE "_UpscaleModelFileRenumberMap";
                """
            );

            migrationBuilder.Sql(
                """
                DELETE FROM sqlite_sequence WHERE name = 'UpscaleModelFiles';
                INSERT INTO sqlite_sequence (name, seq)
                SELECT 'UpscaleModelFiles', CASE WHEN m > 999999 THEN m ELSE 999999 END
                FROM (SELECT COALESCE(MAX("Id"), 0) AS m FROM "UpscaleModelFiles");
                """
            );

            migrationBuilder.CreateIndex(
                name: "IX_UpscaleModelFiles_Model",
                table: "UpscaleModelFiles",
                column: "Model",
                unique: true,
                filter: "\"Model\" IS NOT NULL"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UpscaleModelFiles_Model",
                table: "UpscaleModelFiles"
            );

            migrationBuilder.DropColumn(name: "Model", table: "UpscaleModelFiles");
        }
    }
}
