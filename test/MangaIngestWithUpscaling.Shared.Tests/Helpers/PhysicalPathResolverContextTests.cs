using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

/// <summary>
///     Pins that <see cref="PathResolutionContext" />-scoped resolutions produce exactly the same
///     results as the stateless resolver across symlink shapes, randomized path spellings and gate
///     keys — while probing the filesystem only O(distinct directories + entries) times instead of
///     O(entries × depth).
/// </summary>
public class PhysicalPathResolverContextTests
{
    [Fact]
    public void TryResolvePhysicalPath_WithContext_MatchesStatelessResolverAcrossSymlinkShapes()
    {
        string temp = Directory.CreateTempSubdirectory("resolver-context-parity-").FullName;
        try
        {
            string realDir = Path.Combine(temp, "real");
            Directory.CreateDirectory(realDir);
            string realFile = Path.Combine(realDir, "target.cbz");
            File.WriteAllBytes(realFile, [1, 2, 3]);

            string dirLink = Path.Combine(temp, "dirlink");
            string chainLink = Path.Combine(temp, "chainlink");
            string relativeDirLink = Path.Combine(temp, "reldirlink");
            string fileLink = Path.Combine(temp, "filelink.cbz");
            string relativeFileLink = Path.Combine(temp, "relativefilelink.cbz");
            string brokenLink = Path.Combine(temp, "brokenlink.cbz");
            string loopA = Path.Combine(temp, "loopa");
            string loopB = Path.Combine(temp, "loopb");
            string fileAsDir = Path.Combine(temp, "fileasdir.cbz");
            File.WriteAllBytes(fileAsDir, [4, 5, 6]);
            try
            {
                Directory.CreateSymbolicLink(dirLink, realDir);
                Directory.CreateSymbolicLink(chainLink, dirLink);
                Directory.CreateSymbolicLink(relativeDirLink, "real");
                File.CreateSymbolicLink(fileLink, realFile);
                File.CreateSymbolicLink(relativeFileLink, Path.Combine("real", "target.cbz"));
                File.CreateSymbolicLink(brokenLink, Path.Combine(temp, "missing-target.cbz"));
                Directory.CreateSymbolicLink(loopA, loopB);
                Directory.CreateSymbolicLink(loopB, loopA);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            var shaped = new List<string>
            {
                // Plain existing and non-existing tails.
                realFile,
                Path.Combine(realDir, "missing.cbz"),
                Path.Combine(temp, "missing-dir", "nested", "missing.cbz"),
                temp,
                // Directory symlinks: direct, chained and relative-target.
                Path.Combine(dirLink, "target.cbz"),
                Path.Combine(dirLink, "missing.cbz"),
                Path.Combine(chainLink, "target.cbz"),
                Path.Combine(relativeDirLink, "target.cbz"),
                dirLink,
                chainLink,
                relativeDirLink,
                // File symlinks as the final component: absolute and relative targets.
                fileLink,
                relativeFileLink,
                // Fail-closed shapes: broken link, loop, and a regular file used as a directory.
                brokenLink,
                loopA,
                Path.Combine(loopA, "inner.cbz"),
                loopB,
                Path.Combine(fileAsDir, "inner.cbz"),
                // Lexical normalizations of an existing file.
                Path.Combine(realDir, ".", "sub..", "..", "target.cbz"),
                realFile + Path.DirectorySeparatorChar,
                // Case variants of existing names.
                Path.Combine(realDir, "TARGET.cbz"),
                Path.Combine(temp.ToUpperInvariant(), "REAL", "target.cbz"),
                // A relative input spelling, normalized against the current directory by both
                // overloads.
                Path.GetRelativePath(Environment.CurrentDirectory, realFile),
            };

            var context = new PathResolutionContext();
            foreach (string path in shaped.Concat(shaped))
            {
                AssertParity(path, context);
            }

            // Null/whitespace inputs fail closed identically with and without a context.
            foreach (string? invalid in new string?[] { null, string.Empty, "   " })
            {
                Assert.False(
                    PhysicalPathResolver.TryResolvePhysicalPath(invalid, context, out string _)
                );
                Assert.False(
                    PhysicalPathResolver.TryResolvePhysicalPath(invalid, out string directInvalid)
                );
                Assert.Equal(string.Empty, directInvalid);
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void TryResolvePhysicalPath_WithContext_MatchesStatelessResolverForRandomizedSpellings()
    {
        string temp = Directory.CreateTempSubdirectory("resolver-context-random-").FullName;
        try
        {
            string realDir = Path.Combine(temp, "real");
            Directory.CreateDirectory(realDir);
            string realFile = Path.Combine(realDir, "target.cbz");
            File.WriteAllBytes(realFile, [7, 8, 9]);
            string dirLink = Path.Combine(temp, "dirlink");
            string brokenLink = Path.Combine(temp, "brokenlink.cbz");
            try
            {
                Directory.CreateSymbolicLink(dirLink, realDir);
                File.CreateSymbolicLink(brokenLink, Path.Combine(temp, "missing.cbz"));
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            string[] directories = [temp, realDir, dirLink, Path.Combine(temp, "missing")];
            string[] files =
            [
                "target.cbz",
                "TARGET.cbz",
                "missing.cbz",
                "brokenlink.cbz",
                "dirlink",
                string.Empty,
            ];
            string[] separators = ["/", Path.DirectorySeparatorChar.ToString()];

            var random = new Random(20261222);
            var context = new PathResolutionContext();
            for (int iteration = 0; iteration < 400; iteration++)
            {
                string directory = directories[random.Next(directories.Length)];
                string file = files[random.Next(files.Length)];
                string separator = separators[random.Next(separators.Length)];
                string path = file.Length == 0 ? directory : directory + separator + file;
                if (random.Next(4) == 0)
                {
                    // Sometimes add a redundant lexical segment on both sides of a component.
                    path = directory + separator + "." + separator + file;
                }

                AssertParity(path, context);
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void GetGateKeys_WithContext_ReturnsSameKeysAndRecordsOneResolutionPerInvocation()
    {
        string temp = Directory.CreateTempSubdirectory("resolver-context-gate-").FullName;
        try
        {
            string realDir = Path.Combine(temp, "real");
            Directory.CreateDirectory(realDir);
            string dirLink = Path.Combine(temp, "dirlink");
            try
            {
                Directory.CreateSymbolicLink(dirLink, realDir);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            string symlinkedPath = Path.Combine(dirLink, "chapter.cbz");
            var context = new PathResolutionContext();
            using (
                PhysicalPathResolver.GateKeyResolutionProbeScope scope =
                    PhysicalPathResolver.BeginGateKeyResolutionProbe()
            )
            {
                for (int i = 0; i < 7; i++)
                {
                    PhysicalPathResolver.GetGateKeys(symlinkedPath, context);
                }

                // The probe records once per GetGateKeys invocation, never once per component probe.
                Assert.Equal(7, scope.Count);
            }

            IReadOnlyList<string> stateless = PhysicalPathResolver.GetGateKeys(symlinkedPath);
            IReadOnlyList<string> withContext = PhysicalPathResolver.GetGateKeys(
                symlinkedPath,
                context
            );
            Assert.Equal(stateless, withContext);
            Assert.Equal(2, withContext.Count);
            Assert.Equal(
                PhysicalPathResolver.TryNormalizeFullPath(symlinkedPath, out string lexical)
                    ? lexical
                    : string.Empty,
                withContext[0],
                StringComparer.Ordinal
            );
            Assert.NotEqual(withContext[0], withContext[1]);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ResolvePhysicalPath_WithContext_MatchesStatelessResolver()
    {
        string temp = Directory.CreateTempSubdirectory("resolver-context-fallback-").FullName;
        try
        {
            string brokenLink = Path.Combine(temp, "brokenlink.cbz");
            try
            {
                File.CreateSymbolicLink(brokenLink, Path.Combine(temp, "missing.cbz"));
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            var context = new PathResolutionContext();
            string[] paths =
            [
                brokenLink,
                Path.Combine(temp, "missing", "nested.cbz"),
                temp,
                Path.Combine(temp, "real", "target.cbz"),
            ];
            foreach (string path in paths)
            {
                Assert.Equal(
                    PhysicalPathResolver.ResolvePhysicalPath(path),
                    PhysicalPathResolver.ResolvePhysicalPath(path, context)
                );
            }

            // A failed resolution falls back to the lexically normalized path, context or not.
            string resolved = PhysicalPathResolver.ResolvePhysicalPath(brokenLink, context);
            Assert.True(PhysicalPathResolver.TryNormalizeFullPath(brokenLink, out string lexical));
            Assert.Equal(lexical, resolved);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void TryResolvePhysicalPath_WithContext_ProbesBoundedByUniqueDirectoriesAndEntries()
    {
        string temp = Directory.CreateTempSubdirectory("resolver-context-bounded-").FullName;
        try
        {
            const int seriesCount = 15;
            const int entriesPerSeries = 140;
            const int entryCount = seriesCount * entriesPerSeries; // 2100 paths, depth 3 below temp.
            var paths = new List<string>(entryCount);
            for (int series = 0; series < seriesCount; series++)
            {
                string seriesDir = Path.Combine(temp, $"Series{series:00}");
                Directory.CreateDirectory(seriesDir);
                for (int entry = 0; entry < entriesPerSeries; entry++)
                {
                    paths.Add(Path.Combine(seriesDir, $"Ch{entry:000}.cbz"));
                }
            }

            var context = new PathResolutionContext();
            var directResults = new List<string>(entryCount);
            foreach (string path in paths)
            {
                bool directResolved = PhysicalPathResolver.TryResolvePhysicalPath(
                    path,
                    out string direct
                );
                bool contextResolved = PhysicalPathResolver.TryResolvePhysicalPath(
                    path,
                    context,
                    out string resolvedWithContext
                );
                Assert.True(directResolved);
                Assert.Equal(directResolved, contextResolved);
                Assert.Equal(direct, resolvedWithContext);
                directResults.Add(direct);
            }

            // One probe per entry's final component plus one per distinct directory component on
            // the chain below the filesystem root — never one full walk per entry.
            Assert.InRange(context.ComponentProbeCount, entryCount, entryCount + 32);
            Assert.True(
                context.ComponentProbeCount * 2 < (long)entryCount * 3,
                $"expected far fewer probes than entries × depth: {context.ComponentProbeCount}"
            );
            Assert.InRange(context.DirectoryResolutionCount, seriesCount, seriesCount + 16);

            // A second pass over the same entries re-probes only the final components: every
            // distinct directory prefix is already memoized.
            long probesAfterFirstPass = context.ComponentProbeCount;
            long directoryResolutionsAfterFirstPass = context.DirectoryResolutionCount;
            for (int i = 0; i < paths.Count; i++)
            {
                Assert.True(
                    PhysicalPathResolver.TryResolvePhysicalPath(
                        paths[i],
                        context,
                        out string resolved
                    )
                );
                Assert.Equal(directResults[i], resolved);
            }

            Assert.Equal(probesAfterFirstPass + entryCount, context.ComponentProbeCount);
            Assert.Equal(directoryResolutionsAfterFirstPass, context.DirectoryResolutionCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void TryResolvePhysicalPath_WithContext_CachesFailuresClosed()
    {
        string temp = Directory.CreateTempSubdirectory("resolver-context-failure-").FullName;
        try
        {
            string brokenLink = Path.Combine(temp, "brokenlink.cbz");
            string loopA = Path.Combine(temp, "loopa");
            string loopB = Path.Combine(temp, "loopb");
            try
            {
                File.CreateSymbolicLink(brokenLink, Path.Combine(temp, "missing.cbz"));
                Directory.CreateSymbolicLink(loopA, loopB);
                Directory.CreateSymbolicLink(loopB, loopA);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            var context = new PathResolutionContext();
            string[] failingPaths =
            [
                brokenLink,
                Path.Combine(brokenLink, "inner.cbz"),
                loopA,
                Path.Combine(loopA, "inner.cbz"),
            ];
            foreach (string path in failingPaths)
            {
                // Fail closed twice: the cached failure must not resurrect on a second call.
                Assert.False(
                    PhysicalPathResolver.TryResolvePhysicalPath(path, context, out string first)
                );
                Assert.Equal(string.Empty, first);
                Assert.False(
                    PhysicalPathResolver.TryResolvePhysicalPath(path, context, out string second)
                );
                Assert.Equal(string.Empty, second);
                Assert.False(
                    PhysicalPathResolver.TryResolvePhysicalPath(path, out string stateless)
                );
                Assert.Equal(string.Empty, stateless);
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static void AssertParity(string path, PathResolutionContext context)
    {
        bool direct = PhysicalPathResolver.TryResolvePhysicalPath(path, out string directResolved);
        bool withContext = PhysicalPathResolver.TryResolvePhysicalPath(
            path,
            context,
            out string contextResolved
        );
        Assert.Equal(direct, withContext);
        if (direct)
        {
            Assert.Equal(directResolved, contextResolved);
        }
        else
        {
            Assert.Equal(string.Empty, contextResolved);
        }

        // The cached context must agree with a fresh one and with the stateless resolver.
        var freshContext = new PathResolutionContext();
        Assert.Equal(
            direct,
            PhysicalPathResolver.TryResolvePhysicalPath(
                path,
                freshContext,
                out string freshResolved
            )
        );
        if (direct)
        {
            Assert.Equal(directResolved, freshResolved);
        }

        Assert.Equal(
            PhysicalPathResolver.ResolvePhysicalPath(path),
            PhysicalPathResolver.ResolvePhysicalPath(path, context)
        );
        Assert.Equal(
            PhysicalPathResolver.GetGateKeys(path),
            PhysicalPathResolver.GetGateKeys(path, context)
        );
    }
}
