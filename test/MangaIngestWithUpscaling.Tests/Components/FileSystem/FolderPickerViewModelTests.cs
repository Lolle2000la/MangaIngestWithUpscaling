using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.FileSystem;
using MudBlazor;
using ReactiveUI.Builder;

namespace MangaIngestWithUpscaling.Tests.Components.FileSystem;

public class FolderPickerViewModelTests
{
    static FolderPickerViewModelTests()
    {
        RxAppBuilder.CreateReactiveUIBuilder().WithCoreServices().BuildApp();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadDirectoryItems_WhenOlderLoadFinishesAfterNewer_KeepsNewerResultsAndLoading()
    {
        const string oldRoot = "/virtual/old-root";
        const string newRoot = "/virtual/new-root";
        using var oldStarted = new ManualResetEventSlim(false);
        using var oldGate = new ManualResetEventSlim(false);
        using var newGate = new ManualResetEventSlim(false);

        string[] GetDirectories(string path)
        {
            if (path == oldRoot)
            {
                oldStarted.Set();
                oldGate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                return [Path.Combine(oldRoot, "old-child")];
            }

            if (path == newRoot)
            {
                newGate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                return [Path.Combine(newRoot, "new-child")];
            }

            return [];
        }

        var viewModel = new FolderPickerViewModel(GetDirectories, autoLoadOnRootChange: false);
        viewModel.RootDirectory = oldRoot;

        Task first = viewModel.LoadDirectoryItemsAsync();
        Assert.True(
            oldStarted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );
        Assert.True(viewModel.Loading);

        viewModel.RootDirectory = newRoot;
        Task second = viewModel.LoadDirectoryItemsAsync();
        Assert.True(viewModel.Loading);

        newGate.Set();
        await second;
        Assert.False(viewModel.Loading);
        Assert.Equal(
            Path.Combine(newRoot, "new-child"),
            Assert.Single(viewModel.TreeItems).Value!.Path
        );

        oldGate.Set();
        await first;

        // The stale load must not overwrite the newer result or clear/raise Loading.
        Assert.False(viewModel.Loading);
        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal(
            Path.Combine(newRoot, "new-child"),
            Assert.Single(viewModel.TreeItems).Value!.Path
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadDirectoryItems_WhenOlderLoadFailsAfterNewer_DoesNotOverwriteNewerErrorOrResults()
    {
        const string oldRoot = "/virtual/old-root";
        const string newRoot = "/virtual/new-root";
        using var oldStarted = new ManualResetEventSlim(false);
        using var oldGate = new ManualResetEventSlim(false);

        string[] GetDirectories(string path)
        {
            if (path == oldRoot)
            {
                oldStarted.Set();
                oldGate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                throw new IOException("old failure");
            }

            if (path == newRoot)
            {
                return [Path.Combine(newRoot, "new-child")];
            }

            return [];
        }

        var viewModel = new FolderPickerViewModel(GetDirectories, autoLoadOnRootChange: false);
        viewModel.RootDirectory = oldRoot;

        Task first = viewModel.LoadDirectoryItemsAsync();
        Assert.True(
            oldStarted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );

        viewModel.RootDirectory = newRoot;
        await viewModel.LoadDirectoryItemsAsync();

        oldGate.Set();
        await first;

        Assert.Null(viewModel.ErrorMessage);
        Assert.False(viewModel.Loading);
        Assert.Equal(
            Path.Combine(newRoot, "new-child"),
            Assert.Single(viewModel.TreeItems).Value!.Path
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadDirectoryItems_WithMissingDirectory_SetsErrorAndClearsLoading()
    {
        var viewModel = new FolderPickerViewModel(
            Directory.GetDirectories,
            autoLoadOnRootChange: false
        );
        viewModel.RootDirectory = Path.Combine(
            Path.GetTempPath(),
            $"folderpicker-missing-{Guid.NewGuid():N}"
        );

        await viewModel.LoadDirectoryItemsAsync();

        Assert.False(viewModel.Loading);
        Assert.NotNull(viewModel.ErrorMessage);
        Assert.Contains("Error accessing directory", viewModel.ErrorMessage);
        Assert.Empty(viewModel.TreeItems);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadDirectoryItems_WithRapidRootChanges_EndsWithLatestDirectory()
    {
        string baseDirectory = Path.Combine(
            Path.GetTempPath(),
            $"folderpicker-rapid-{Guid.NewGuid():N}"
        );
        string rootA = Path.Combine(baseDirectory, "a");
        string rootB = Path.Combine(baseDirectory, "b");
        string rootC = Path.Combine(baseDirectory, "c");
        try
        {
            Directory.CreateDirectory(Path.Combine(rootA, "child-a"));
            Directory.CreateDirectory(Path.Combine(rootB, "child-b"));
            Directory.CreateDirectory(Path.Combine(rootC, "child-c"));

            var viewModel = new FolderPickerViewModel(
                Directory.GetDirectories,
                autoLoadOnRootChange: false
            );
            viewModel.RootDirectory = rootA;
            Task first = viewModel.LoadDirectoryItemsAsync();
            viewModel.RootDirectory = rootB;
            Task second = viewModel.LoadDirectoryItemsAsync();
            viewModel.RootDirectory = rootC;
            Task third = viewModel.LoadDirectoryItemsAsync();

            await Task.WhenAll(first, second, third);

            Assert.False(viewModel.Loading);
            Assert.Equal(
                Path.Combine(rootC, "child-c"),
                Assert.Single(viewModel.TreeItems).Value!.Path
            );
        }
        finally
        {
            try
            {
                Directory.Delete(baseDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleExpand_WhenSuperseded_DoesNotApplyOlderChildrenOrClearNewerLoading()
    {
        const string rootPath = "/virtual/root";
        const string childPath = "/virtual/root/child";
        using var firstStarted = new ManualResetEventSlim(false);
        using var secondStarted = new ManualResetEventSlim(false);
        using var firstGate = new ManualResetEventSlim(false);
        using var secondGate = new ManualResetEventSlim(false);
        int expandCalls = 0;
        bool gatingEnabled = false;

        string[] GetDirectories(string path)
        {
            if (path == rootPath)
            {
                return [childPath];
            }

            if (path == childPath && gatingEnabled)
            {
                int call = Interlocked.Increment(ref expandCalls);
                if (call == 1)
                {
                    firstStarted.Set();
                    firstGate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                    return [Path.Combine(childPath, "old")];
                }

                if (call == 2)
                {
                    secondStarted.Set();
                    secondGate.Wait(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    );
                    return [Path.Combine(childPath, "new")];
                }
            }

            return [];
        }

        var viewModel = new FolderPickerViewModel(GetDirectories, autoLoadOnRootChange: false);
        viewModel.RootDirectory = rootPath;
        await viewModel.LoadDirectoryItemsAsync();
        DirectoryItem item = Assert.Single(viewModel.TreeItems).Value!;
        gatingEnabled = true;

        Task<IReadOnlyCollection<TreeItemData<DirectoryItem>>> first = viewModel.HandleExpand(item);
        Assert.True(
            firstStarted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );
        Assert.True(item.ChildrenLoading);

        Task<IReadOnlyCollection<TreeItemData<DirectoryItem>>> second = viewModel.HandleExpand(
            item
        );
        Assert.True(
            secondStarted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );
        Assert.True(item.ChildrenLoading);

        secondGate.Set();
        IReadOnlyCollection<TreeItemData<DirectoryItem>> secondResult = await second;
        Assert.False(item.ChildrenLoading);
        Assert.Equal(Path.Combine(childPath, "new"), Assert.Single(secondResult).Value!.Path);
        Assert.Equal(Path.Combine(childPath, "new"), Assert.Single(item.Children).Path);

        firstGate.Set();
        IReadOnlyCollection<TreeItemData<DirectoryItem>> firstResult = await first;
        Assert.Empty(firstResult);
        Assert.False(item.ChildrenLoading);
        Assert.Equal(Path.Combine(childPath, "new"), Assert.Single(item.Children).Path);
        Assert.Null(viewModel.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleExpand_WhenCurrentExpandFails_SetsErrorAndClearsLoading()
    {
        const string rootPath = "/virtual/root";
        const string childPath = "/virtual/root/child";
        bool throwOnExpand = false;

        string[] GetDirectories(string path)
        {
            if (path == rootPath)
            {
                return [childPath];
            }

            if (path == childPath && throwOnExpand)
            {
                throw new IOException("expand failure");
            }

            return [];
        }

        var viewModel = new FolderPickerViewModel(GetDirectories, autoLoadOnRootChange: false);
        viewModel.RootDirectory = rootPath;
        await viewModel.LoadDirectoryItemsAsync();
        DirectoryItem item = Assert.Single(viewModel.TreeItems).Value!;
        throwOnExpand = true;

        IReadOnlyCollection<TreeItemData<DirectoryItem>> result = await viewModel.HandleExpand(
            item
        );

        Assert.Empty(result);
        Assert.Empty(item.Children);
        Assert.False(item.ChildrenLoading);
        Assert.NotNull(viewModel.ErrorMessage);
        Assert.Contains("Error loading directory", viewModel.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleExpand_WhenItemIsNoLongerInTree_DoesNotApplyChildren()
    {
        const string rootPath = "/virtual/root";
        const string childPath = "/virtual/root/child";

        string[] GetDirectories(string path)
        {
            if (path == rootPath)
            {
                return [childPath];
            }

            return [];
        }

        var viewModel = new FolderPickerViewModel(GetDirectories, autoLoadOnRootChange: false);
        viewModel.RootDirectory = rootPath;
        await viewModel.LoadDirectoryItemsAsync();
        DirectoryItem item = Assert.Single(viewModel.TreeItems).Value!;
        viewModel.TreeItems.Clear();

        IReadOnlyCollection<TreeItemData<DirectoryItem>> result = await viewModel.HandleExpand(
            item
        );

        Assert.Empty(result);
        Assert.Empty(item.Children);
        Assert.False(item.ChildrenLoading);
    }
}
