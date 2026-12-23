using System;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.UI.Helpers;

internal sealed class TestContextFactory(Func<ApplicationDbContext> createContext)
    : IDbContextFactory<ApplicationDbContext>
{
    public ApplicationDbContext CreateDbContext() => createContext();

    public Task<ApplicationDbContext> CreateDbContextAsync(
        CancellationToken cancellationToken = default
    ) => Task.FromResult(createContext());
}
