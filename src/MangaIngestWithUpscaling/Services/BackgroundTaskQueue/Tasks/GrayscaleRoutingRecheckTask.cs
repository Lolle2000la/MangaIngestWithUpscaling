using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Library-scoped task that rechecks the upscaled chapters of one library for pages whose
/// grayscale/colour routing the detector got wrong, and schedules selective repairs for them.
/// </summary>
public class GrayscaleRoutingRecheckTask : BaseTask
{
    public GrayscaleRoutingRecheckTask() { }

    public GrayscaleRoutingRecheckTask(Library library)
    {
        LibraryId = library.Id;
        LibraryName = library.Name;
    }

    public int LibraryId { get; set; }

    public string LibraryName { get; set; } = string.Empty;

    // The recheck is read-only and idempotent: per-chapter failures leave the chapter unstamped
    // for the next periodic run, and a single retry covers transient library/DB failures without
    // risking duplicate work.
    public override int RetryFor { get; set; } = 1;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var recheckService = services.GetRequiredService<IGrayscaleRoutingRecheckService>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var localizer = services.GetRequiredService<
            IStringLocalizer<GrayscaleRoutingRecheckTask>
        >();

        // The service fresh-loads the chapter graph it needs, so only the library row itself is
        // loaded here (untracked: nothing in this task mutates it).
        Library? library = await dbContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == LibraryId, cancellationToken);

        if (library is null)
        {
            throw new InvalidOperationException(localizer["Error_LibraryNotFound", LibraryId]);
        }

        var reporter = new Progress<GrayscaleRoutingRecheckProgress>(p =>
        {
            Progress.Total = p.Total;
            Progress.Current = p.Current;
        });

        // Errors from the service are deliberately not caught here: the task retry budget and the
        // queue own task-level failure handling.
        await recheckService.RecheckLibraryAsync(library, reporter, cancellationToken);
    }
}
