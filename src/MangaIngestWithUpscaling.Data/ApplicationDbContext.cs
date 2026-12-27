using System.Text.Json;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.Abstractions;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : IdentityDbContext<ApplicationUser>(options),
        IDataProtectionKeyContext
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        AllowTrailingCommas = true,
    };

    public DbSet<Library> Libraries { get; set; }
    public DbSet<LibraryIngestPath> LibraryIngestPaths { get; set; }
    public DbSet<LibraryFilterRule> LibraryFilterRules { get; set; }
    public DbSet<LibraryRenameRule> LibraryRenameRules { get; set; }
    public DbSet<Manga> MangaSeries { get; set; }
    public DbSet<MangaAlternativeTitle> MangaAlternativeTitles { get; set; }
    public DbSet<Chapter> Chapters { get; set; }
    public DbSet<UpscalerProfile> UpscalerProfiles { get; set; }
    public DbSet<PersistedTask> PersistedTasks { get; set; }
    public DbSet<ApiKey> ApiKeys { get; set; }
    public DbSet<MergedChapterInfo> MergedChapterInfos { get; set; }
    public DbSet<FilteredImage> FilteredImages { get; set; }
    public DbSet<StripSplitFinding> StripSplitFindings { get; set; }
    public DbSet<ChapterSplitProcessingState> ChapterSplitProcessingStates { get; set; }
    public DbSet<UpscaleModelFile> UpscaleModelFiles { get; set; }
    public DbSet<ChapterPageUpscale> ChapterPageUpscales { get; set; }
    public DbSet<ChapterUpscaleSyncState> ChapterUpscaleSyncStates { get; set; }
    public DbSet<ChapterLegacyColorRepairState> ChapterLegacyColorRepairStates { get; set; }
    public DbSet<ChapterLegacyColorRepairPage> ChapterLegacyColorRepairPages { get; set; }

    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; } = null!;

    /// <summary>
    /// When set, <see cref="SaveChanges"/> and <see cref="SaveChangesAsync"/> do not overwrite
    /// <c>CreatedAt</c>/<c>ModifiedAt</c>. Used by the data migration tool so imported rows keep
    /// their original timestamps.
    /// </summary>
    public bool SkipTimestampUpdates { get; set; }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (!SkipTimestampUpdates)
        {
            UpdateTimestamps();
        }

        return await base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        if (!SkipTimestampUpdates)
        {
            UpdateTimestamps();
        }

        return base.SaveChanges();
    }

    private void UpdateTimestamps()
    {
        var now = DateTime.UtcNow;
        var entries = ChangeTracker
            .Entries()
            .Where(e => e.State == EntityState.Added || e.State == EntityState.Modified);

        foreach (var entry in entries)
        {
            // Entities opt into automatic timestamps by implementing the interfaces.
            if (entry.State == EntityState.Added && entry.Entity is IHasCreatedAt created)
            {
                created.CreatedAt = now;
            }

            if (entry.Entity is IHasModifiedAt modified)
            {
                modified.ModifiedAt = now;
            }
        }

        UpdateLibraryTimestampForChangedConfiguration(now);
    }

    /// <summary>
    /// Adding, removing or editing a library's configuration (ingest paths, filter rules, rename
    /// rules) changes the library, so bump its <see cref="Library.ModifiedAt"/>. This stays separate
    /// from <see cref="UpdateTimestamps"/> because it must also react to deleted entries, whereas
    /// entity timestamps are only updated for added or modified ones.
    /// </summary>
    private void UpdateLibraryTimestampForChangedConfiguration(DateTime now)
    {
        // Index the persisted libraries for O(1) owner lookups. Unsaved libraries (Id == 0) are not
        // indexed because they would collide on that key and are matched via the navigation instead.
        Dictionary<int, Library> trackedLibrariesById = ChangeTracker
            .Entries<Library>()
            .Select(e => e.Entity)
            .Where(l => l.Id != 0)
            .ToDictionary(l => l.Id);

        foreach (var entry in ChangeTracker.Entries())
        {
            bool configurationChanged =
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted;
            if (!configurationChanged || entry.Entity is not ILibraryConfiguration configuration)
            {
                continue;
            }

            Library? owner = configuration.Library;
            if (
                owner is null
                && trackedLibrariesById.TryGetValue(
                    configuration.LibraryId,
                    out Library? trackedLibrary
                )
            )
            {
                owner = trackedLibrary;
            }

            if (owner != null)
            {
                owner.ModifiedAt = now;
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Manga>(entity =>
        {
            entity.HasIndex(e => new { e.PrimaryTitle }).IsUnique();
            entity.HasIndex(e => e.LibraryId);
            entity.HasIndex(e => e.UpscalerProfilePreferenceId);
        });

        builder.Entity<MangaAlternativeTitle>(entity =>
        {
            entity.HasKey(e => new { e.MangaId, e.Title });

            entity
                .HasOne(e => e.Manga)
                .WithMany(e => e.OtherTitles)
                .HasForeignKey(e => e.MangaId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.Title }).IsUnique();
        });

        builder.Entity<Chapter>(entity =>
        {
            entity.HasIndex(e => new { e.RelativePath, e.MangaId }).IsUnique();
            entity.HasIndex(e => e.IsUpscaled);
            entity.HasIndex(e => e.MangaId);
            entity.HasIndex(e => e.UpscalerProfileId);
        });

        builder.Entity<PersistedTask>(entity =>
        {
            entity
                .Property(e => e.Data)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, TaskJsonOptionsProvider.Options),
                    v => JsonSerializer.Deserialize<BaseTask>(v, TaskJsonOptionsProvider.Options)!
                )
                .HasColumnType("jsonb");

            entity.Property(e => e.Status).HasConversion<string>();

            // Order is always assigned by the application (see TaskQueue); it is not
            // store-generated. Keeping it provider-agnostic avoids the SQL Server-only
            // sequence API that used to be required here.
            entity.Property(e => e.Order).ValueGeneratedNever();

            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.CreatedAt);
            entity.HasIndex(e => e.ProcessedAt);
            entity.HasIndex(e => e.Order);
            entity.HasIndex(e => new { e.Status, e.CreatedAt });
            entity.HasIndex(t => new
            {
                t.Status,
                t.Order,
                t.Id,
            });
        });

        builder.Entity<LibraryIngestPath>(entity =>
        {
            entity
                .HasOne(e => e.Library)
                .WithMany(e => e.IngestPaths)
                .HasForeignKey(e => e.LibraryId)
                .OnDelete(DeleteBehavior.Cascade);

            // Also covers lookups by LibraryId alone.
            entity.HasIndex(e => new { e.LibraryId, e.Path }).IsUnique();
        });

        builder.Entity<LibraryFilterRule>(entity =>
        {
            entity.Property(e => e.PatternType).HasConversion<string>();
            entity.Property(e => e.TargetField).HasConversion<string>();
            entity.Property(e => e.Action).HasConversion<string>();
            entity.HasIndex(e => e.LibraryId);
        });
        builder.Entity<LibraryRenameRule>(entity =>
        {
            entity.Property(e => e.PatternType).HasConversion<string>();
            entity.Property(e => e.TargetField).HasConversion<string>();
            entity.HasIndex(e => e.LibraryId);
        });

        builder.Entity<UpscalerProfile>(entity =>
        {
            entity.Property(e => e.UpscalerMethod).HasConversion<string>();
            entity.Property(e => e.ScalingFactor).HasConversion<string>();
            entity.Property(e => e.CompressionFormat).HasConversion<string>();
            entity.HasQueryFilter(e => !e.Deleted);
            entity.HasIndex(e => e.Deleted);
            entity.HasIndex(e => new { e.Id, e.Deleted });
        });

        builder.Entity<MergedChapterInfo>(entity =>
        {
            var comparer = new ValueComparer<List<OriginalChapterPart>>(
                (a, b) =>
                    (a == null && b == null) || (a != null && b != null && a.SequenceEqual(b)),
                a => a == null ? 0 : a.Aggregate(0, (h, v) => HashCode.Combine(h, v.GetHashCode())),
                a => a == null ? new List<OriginalChapterPart>() : a.ToList()
            );

            builder
                .Entity<MergedChapterInfo>()
                .Property(m => m.OriginalParts)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, JsonOptions),
                    v => JsonSerializer.Deserialize<List<OriginalChapterPart>>(v, JsonOptions)!
                )
                .HasColumnType("jsonb")
                .Metadata.SetValueComparer(comparer);

            entity
                .HasOne(e => e.Chapter)
                .WithOne()
                .HasForeignKey<MergedChapterInfo>(e => e.ChapterId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.ChapterId).IsUnique();
            entity.HasIndex(e => e.MergedChapterNumber);
        });

        builder.Entity<FilteredImage>(entity =>
        {
            entity
                .HasOne(e => e.Library)
                .WithMany(e => e.FilteredImages)
                .HasForeignKey(e => e.LibraryId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.LibraryId);
            entity.HasIndex(e => e.ContentHash);
            entity.HasIndex(e => e.PerceptualHash);
            entity.HasIndex(e => e.DateAdded);
            entity.HasIndex(e => e.OccurrenceCount);
            entity.HasIndex(e => new { e.LibraryId, e.OriginalFileName });
        });

        builder.Entity<ApiKey>(entity =>
        {
            entity.HasIndex(e => e.Key).IsUnique();
        });

        builder.Entity<UpscaleModelFile>(entity =>
        {
            entity.Property(e => e.FileName).HasMaxLength(255);
            entity.HasIndex(e => e.FileName).IsUnique();
        });

        builder.Entity<ChapterPageUpscale>(entity =>
        {
            // Composite key: one row per page position within a chapter. ChapterId leads the key,
            // so it needs no separate FK index.
            entity.HasKey(e => new { e.ChapterId, e.PageIndex });

            entity
                .HasOne(e => e.Chapter)
                .WithMany()
                .HasForeignKey(e => e.ChapterId)
                .OnDelete(DeleteBehavior.Cascade);

            // The model-file lookup is shared and outlives chapters: a referenced file must not be
            // deletable while a page still points at it.
            entity
                .HasOne(e => e.ModelFile)
                .WithMany()
                .HasForeignKey(e => e.ModelFileId)
                .OnDelete(DeleteBehavior.Restrict);

            // Tolerant enum storage: in-memory null, Unknown (0) or an undefined number is stored
            // as DB NULL (never 0), and DB NULL/0/an undefined number reads back as null without
            // throwing. DB NULL is the canonical "unknown" for these per-page columns.
            entity
                .Property(e => e.Model)
                .HasConversion(
                    v =>
                        v.HasValue && v.Value != UpscaleModel.Unknown && Enum.IsDefined(v.Value)
                            ? (int?)v.Value
                            : null,
                    v =>
                        v.HasValue && v.Value != 0 && Enum.IsDefined((UpscaleModel)v.Value)
                            ? (UpscaleModel?)v.Value
                            : null
                );
            entity
                .Property(e => e.ExecutionSide)
                .HasConversion(
                    v =>
                        v.HasValue
                        && v.Value != UpscaleExecutionSide.Unknown
                        && Enum.IsDefined(v.Value)
                            ? (int?)v.Value
                            : null,
                    v =>
                        v.HasValue && v.Value != 0 && Enum.IsDefined((UpscaleExecutionSide)v.Value)
                            ? (UpscaleExecutionSide?)v.Value
                            : null
                );
            entity
                .Property(e => e.ScaleFactor)
                .HasConversion(
                    v =>
                        v.HasValue && v.Value != ScaleFactor.Unknown && Enum.IsDefined(v.Value)
                            ? (int?)v.Value
                            : null,
                    v =>
                        v.HasValue && v.Value != 0 && Enum.IsDefined((ScaleFactor)v.Value)
                            ? (ScaleFactor?)v.Value
                            : null
                );
            // CompressionFormat is the one per-page enum without an Unknown member: Avif (0) is a
            // defined value and MUST round-trip as 0, never as NULL. So unlike the converters
            // above, 0 is not filtered on write, and a stored 0 reads back as Avif; only NULL and
            // an undefined number (0..3 are all defined) read as null.
            entity
                .Property(e => e.CompressionFormat)
                .HasConversion(
                    v => v.HasValue && Enum.IsDefined(v.Value) ? (int?)v.Value : null,
                    v =>
                        v.HasValue && Enum.IsDefined((CompressionFormat)v.Value)
                            ? (CompressionFormat?)v.Value
                            : null
                );
        });

        builder.Entity<ChapterUpscaleSyncState>(entity =>
        {
            // One sync-state row per chapter; the chapter id is both the key and the foreign key.
            entity.HasKey(e => e.ChapterId);

            entity
                .HasOne(e => e.Chapter)
                .WithOne()
                .HasForeignKey<ChapterUpscaleSyncState>(e => e.ChapterId)
                .OnDelete(DeleteBehavior.Cascade);

            // Unlike the per-page enums, Unknown (0) is a meaningful stored status here, so it is
            // persisted as 0 (never NULL). Reads tolerate an undefined stored number as Unknown.
            entity
                .Property(e => e.Status)
                .HasConversion(
                    v => (int)v,
                    v =>
                        Enum.IsDefined((ChapterUpscaleSyncStatus)v)
                            ? (ChapterUpscaleSyncStatus)v
                            : ChapterUpscaleSyncStatus.Unknown
                );
        });

        builder.Entity<ChapterLegacyColorRepairState>(entity =>
        {
            // One repair-state row per chapter; the chapter id is both the key and the foreign key.
            entity.HasKey(e => e.ChapterId);

            entity
                .HasOne(e => e.Chapter)
                .WithOne()
                .HasForeignKey<ChapterLegacyColorRepairState>(e => e.ChapterId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(e => e.ArchiveFingerprint).HasMaxLength(128);
            entity.Property(e => e.ClaimToken).HasMaxLength(64);
            entity.Property(e => e.LastFailureMessage).HasMaxLength(1000);
            entity.Property(e => e.ResultSummary).HasMaxLength(1000);

            // Same tolerant non-null int status storage as ChapterUpscaleSyncStates.Status:
            // Unknown (0) is a meaningful stored value, and an undefined stored number reads back
            // as Unknown.
            entity
                .Property(e => e.Status)
                .HasConversion(
                    v => (int)v,
                    v =>
                        Enum.IsDefined((ChapterLegacyColorRepairStatus)v)
                            ? (ChapterLegacyColorRepairStatus)v
                            : ChapterLegacyColorRepairStatus.Unknown
                );
        });

        builder.Entity<ChapterLegacyColorRepairPage>(entity =>
        {
            // Composite key: one row per page position within a chapter. ChapterId leads the key,
            // so it needs no separate FK index.
            entity.HasKey(e => new { e.ChapterId, e.PageIndex });

            entity
                .HasOne(e => e.Chapter)
                .WithMany()
                .HasForeignKey(e => e.ChapterId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(e => e.FailureMessage).HasMaxLength(1000);

            // Tolerant enum storage, identical to ChapterPageUpscale: in-memory null, Unknown (0)
            // or an undefined number is stored as DB NULL (never 0), and DB NULL/0/an undefined
            // number reads back as null without throwing. DB NULL is the canonical "unknown" for
            // these per-page columns.
            entity
                .Property(e => e.ScaleFactor)
                .HasConversion(
                    v =>
                        v.HasValue && v.Value != ScaleFactor.Unknown && Enum.IsDefined(v.Value)
                            ? (int?)v.Value
                            : null,
                    v =>
                        v.HasValue && v.Value != 0 && Enum.IsDefined((ScaleFactor)v.Value)
                            ? (ScaleFactor?)v.Value
                            : null
                );
            // CompressionFormat has no Unknown member: Avif (0) is a defined value and MUST
            // round-trip as 0, never as NULL. So unlike the converter above, 0 is not filtered on
            // write, and a stored 0 reads back as Avif; only NULL and an undefined number read as
            // null.
            entity
                .Property(e => e.CompressionFormat)
                .HasConversion(
                    v => v.HasValue && Enum.IsDefined(v.Value) ? (int?)v.Value : null,
                    v =>
                        v.HasValue && Enum.IsDefined((CompressionFormat)v.Value)
                            ? (CompressionFormat?)v.Value
                            : null
                );

            // Outcome and QualityProvenance are stored as non-null ints (Unknown is a meaningful
            // stored value), with the same tolerant read as ChapterLegacyColorRepairState.Status.
            entity
                .Property(e => e.Outcome)
                .HasConversion(
                    v => (int)v,
                    v =>
                        Enum.IsDefined((LegacyColorRepairPageOutcome)v)
                            ? (LegacyColorRepairPageOutcome)v
                            : LegacyColorRepairPageOutcome.Unknown
                );
            entity
                .Property(e => e.QualityProvenance)
                .HasConversion(
                    v => (int)v,
                    v =>
                        Enum.IsDefined((LegacyColorRepairQualityProvenance)v)
                            ? (LegacyColorRepairQualityProvenance)v
                            : LegacyColorRepairQualityProvenance.Unknown
                );
        });
    }
}
