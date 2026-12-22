using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

/// <summary>
///     Pins exact-set equality and hashing for <see cref="LibraryRootSet" />: comparing the root set
///     and the derived gate-key set case-insensitively, independent of the order roots were supplied
///     in, while still refusing extra or missing roots.
/// </summary>
public class LibraryRootSetTests : IDisposable
{
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("library-root-set-tests-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private string CreateRoot(string name)
    {
        string root = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Equality_IsOrderInsensitive_AndHashCodeAgrees()
    {
        string rootA = CreateRoot("order-a");
        string rootB = CreateRoot("order-b");
        LibraryRootSet setAB = LibraryRootSet.Create([rootA, rootB]);
        LibraryRootSet setBA = LibraryRootSet.Create([rootB, rootA]);

        // The retained first-seen order really differs, so this is not a trivial same-set case.
        Assert.False(setAB.Roots.SequenceEqual(setBA.Roots, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(setAB.GateKeys.ToArray(), setBA.GateKeys.ToArray());

        Assert.True(setAB.Equals(setBA));
        Assert.True(setBA.Equals(setAB));
        Assert.Equal(setAB.GetHashCode(), setBA.GetHashCode());

        var deduped = new HashSet<LibraryRootSet> { setAB, setBA };
        Assert.Single(deduped);
        Assert.Contains(setBA, deduped);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Equality_RemainsCaseInsensitive_AndHashCodeAgrees()
    {
        string rootA = CreateRoot("case-a");
        string rootB = CreateRoot("case-b");
        LibraryRootSet lower = LibraryRootSet.Create([rootA, rootB]);
        LibraryRootSet upper = LibraryRootSet.Create([
            rootB.ToUpperInvariant(),
            rootA.ToUpperInvariant(),
        ]);

        Assert.True(lower.Equals(upper));
        Assert.Equal(lower.GetHashCode(), upper.GetHashCode());
        Assert.Single(new HashSet<LibraryRootSet> { lower, upper });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Equality_RefusesExtraOrMissingRoots()
    {
        string rootA = CreateRoot("bounds-a");
        string rootB = CreateRoot("bounds-b");
        LibraryRootSet onlyA = LibraryRootSet.Create([rootA]);
        LibraryRootSet pair = LibraryRootSet.Create([rootA, rootB]);
        LibraryRootSet pairReversed = LibraryRootSet.Create([rootB, rootA]);

        Assert.False(onlyA.Equals(pair));
        Assert.False(pair.Equals(onlyA));
        Assert.False(onlyA.Equals(pairReversed));
        Assert.False(pairReversed.Equals(onlyA));
        Assert.Equal(2, new HashSet<LibraryRootSet> { onlyA, pair, pairReversed }.Count);
    }
}
