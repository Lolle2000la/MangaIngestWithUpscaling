using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
///     Creates short-lived <see cref="ApplicationDbContext" /> instances for services that take an
///     <see cref="IDbContextFactory{TContext}" />, against the same test database options and with
///     the same configured interceptors as directly created test contexts.
/// </summary>
public sealed class TestDbContextFactory(TestDatabase database, params IInterceptor[] interceptors)
    : IDbContextFactory<ApplicationDbContext>
{
    private int _createdCount;

    /// <summary>Number of contexts created by this factory so far.</summary>
    public int CreatedCount => Volatile.Read(ref _createdCount);

    public ApplicationDbContext CreateDbContext()
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        database.Configure(builder);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        Interlocked.Increment(ref _createdCount);
        return new ApplicationDbContext(builder.Options);
    }

    public Task<ApplicationDbContext> CreateDbContextAsync(
        CancellationToken cancellationToken = default
    ) => Task.FromResult(CreateDbContext());
}
