using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Linq;
using MudBlazor;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;

namespace MangaIngestWithUpscaling.Components.FileSystem;

public class FolderPickerViewModel : ViewModelBase
{
    private readonly ObservableAsPropertyHelper<bool> _canGoToParent;
    private readonly Func<string, string[]> _getDirectories;
    private readonly object _loadGate = new();
    private readonly object _expandGate = new();
    private readonly Dictionary<DirectoryItem, long> _expandSequences = new();
    private readonly Dictionary<DirectoryItem, CancellationTokenSource> _expandCancellations =
        new();
    private CancellationTokenSource? _loadCancellation;
    private long _loadSequence;
    private bool _disabled;
    private string? _errorMessage;
    private bool _loading;
    private string _rootDirectory = Directory.GetCurrentDirectory();
    private string? _selectedPath;
    private string _title = "Select Folder";

    public FolderPickerViewModel()
        : this(Directory.GetDirectories, autoLoadOnRootChange: true) { }

    internal FolderPickerViewModel(Func<string, string[]> getDirectories, bool autoLoadOnRootChange)
    {
        _getDirectories = getDirectories;
        LoadDirectoryItemsCommand = ReactiveCommand.CreateFromTask(LoadDirectoryItemsAsync);
        GoToParentCommand = ReactiveCommand.Create(GoToParent);

        if (autoLoadOnRootChange)
        {
            this.WhenAnyValue(x => x.RootDirectory)
                .Throttle(TimeSpan.FromMilliseconds(300))
                .Select(_ => RxVoid.Default)
                .InvokeCommand(LoadDirectoryItemsCommand);
        }

        _canGoToParent = this.WhenAnyValue(x => x.RootDirectory)
            .Select(path => !string.IsNullOrWhiteSpace(path) && Directory.GetParent(path) != null)
            .ToProperty(this, x => x.CanGoToParent);

        WhenPathSelected = this.WhenAnyValue(x => x.SelectedPath);
    }

    public string RootDirectory
    {
        get => _rootDirectory;
        set => this.RaiseAndSetIfChanged(ref _rootDirectory, value);
    }

    public string Title
    {
        get => _title;
        set => this.RaiseAndSetIfChanged(ref _title, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    public bool Loading
    {
        get => _loading;
        set => this.RaiseAndSetIfChanged(ref _loading, value);
    }

    public string? SelectedPath
    {
        get => _selectedPath;
        set { this.RaiseAndSetIfChanged(ref _selectedPath, value); }
    }

    public bool Disabled
    {
        get => _disabled;
        set => this.RaiseAndSetIfChanged(ref _disabled, value);
    }

    public bool CanGoToParent => _canGoToParent.Value;
    public ObservableCollection<TreeItemData<DirectoryItem>> TreeItems { get; } = [];
    public ReactiveCommand<RxVoid, RxVoid> LoadDirectoryItemsCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> GoToParentCommand { get; }
    public IObservable<string?> WhenPathSelected { get; }

    internal async Task LoadDirectoryItemsAsync()
    {
        long sequence;
        CancellationTokenSource cts;
        string root = RootDirectory;
        lock (_loadGate)
        {
            sequence = ++_loadSequence;
            _loadCancellation?.Cancel();
            cts = new CancellationTokenSource();
            _loadCancellation = cts;
            Loading = true;
            ErrorMessage = null;
        }

        try
        {
            // Snapshot the root before going to the background so a RootDirectory change during
            // the enumeration belongs to the newer load instead of this one.
            string[] directories = await Task.Run(() => _getDirectories(root), cts.Token);

            lock (_loadGate)
            {
                // Latest-wins: a superseded load must not overwrite the newer load's results,
                // error, or Loading flag.
                if (sequence != _loadSequence || cts.IsCancellationRequested)
                {
                    return;
                }

                var items = directories.Select(CreateDirectoryItem).ToList();
                TreeItems.Clear();
                foreach (TreeItemData<DirectoryItem> treeItem in items.Select(CreateTreeItemData))
                {
                    TreeItems.Add(treeItem);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer load; the newer load owns the observable state.
        }
        catch (Exception ex)
        {
            lock (_loadGate)
            {
                if (sequence == _loadSequence && !cts.IsCancellationRequested)
                {
                    ErrorMessage = $"Error accessing directory: {ex.Message}";
                }
            }
        }
        finally
        {
            bool clearLoading = false;
            lock (_loadGate)
            {
                if (sequence == _loadSequence && !cts.IsCancellationRequested)
                {
                    clearLoading = true;
                    if (ReferenceEquals(_loadCancellation, cts))
                    {
                        _loadCancellation = null;
                    }
                }
            }

            cts.Dispose();
            if (clearLoading)
            {
                Loading = false;
            }
        }
    }

    private void GoToParent()
    {
        var parent = Directory.GetParent(RootDirectory)?.FullName;
        if (parent != null)
            RootDirectory = parent;
    }

    private DirectoryItem CreateDirectoryItem(string path) =>
        new()
        {
            Path = path,
            Name = Path.GetFileName(path),
            HasChildren = DirectoryHasSubdirectories(path),
        };

    private TreeItemData<DirectoryItem> CreateTreeItemData(DirectoryItem item) =>
        new()
        {
            Value = item,
            Text = item.Name,
            Expandable = item.HasChildren,
            Selected = item.Path == SelectedPath,
        };

    public async Task<IReadOnlyCollection<TreeItemData<DirectoryItem>>> HandleExpand(
        DirectoryItem item
    )
    {
        long sequence;
        CancellationTokenSource cts;
        lock (_expandGate)
        {
            _expandSequences.TryGetValue(item, out long previousSequence);
            sequence = previousSequence + 1;
            _expandSequences[item] = sequence;
            if (_expandCancellations.Remove(item, out CancellationTokenSource? previousCts))
            {
                previousCts.Cancel();
            }
            cts = new CancellationTokenSource();
            _expandCancellations[item] = cts;
        }

        try
        {
            lock (_expandGate)
            {
                if (!IsExpandCurrentLocked(item, sequence, cts))
                {
                    CompleteExpandLocked(item, sequence, cts);
                    return [];
                }

                item.ChildrenLoading = true;
            }

            string[] subDirs = await Task.Run(() => _getDirectories(item.Path), cts.Token);

            lock (_expandGate)
            {
                bool current = IsExpandCurrentLocked(item, sequence, cts);
                CompleteExpandLocked(item, sequence, cts);
                if (!current)
                {
                    return [];
                }

                item.Children = subDirs.Select(CreateDirectoryItem).ToList();
                item.ChildrenLoading = false;
                return item.Children.Select(CreateTreeItemData).ToList();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer expansion of the same item.
            lock (_expandGate)
            {
                CompleteExpandLocked(item, sequence, cts);
            }
            return [];
        }
        catch (Exception ex)
        {
            lock (_expandGate)
            {
                if (IsExpandCurrentLocked(item, sequence, cts))
                {
                    ErrorMessage = $"Error loading directory: {ex.Message}";
                    item.ChildrenLoading = false;
                }
                CompleteExpandLocked(item, sequence, cts);
            }
            return [];
        }
        finally
        {
            cts.Dispose();
        }
    }

    private bool IsExpandCurrentLocked(
        DirectoryItem item,
        long sequence,
        CancellationTokenSource cts
    ) =>
        !cts.IsCancellationRequested
        && _expandSequences.TryGetValue(item, out long currentSequence)
        && currentSequence == sequence
        && IsItemInTree(item);

    private void CompleteExpandLocked(
        DirectoryItem item,
        long sequence,
        CancellationTokenSource cts
    )
    {
        if (
            _expandSequences.TryGetValue(item, out long currentSequence)
            && currentSequence == sequence
        )
        {
            _expandSequences.Remove(item);
            if (
                _expandCancellations.TryGetValue(item, out CancellationTokenSource? tracked)
                && ReferenceEquals(tracked, cts)
            )
            {
                _expandCancellations.Remove(item);
            }
        }
    }

    private bool IsItemInTree(DirectoryItem item)
    {
        foreach (TreeItemData<DirectoryItem> root in TreeItems)
        {
            if (root.Value is not null && ContainsItem(root.Value, item))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsItem(DirectoryItem candidate, DirectoryItem target)
    {
        if (ReferenceEquals(candidate, target))
        {
            return true;
        }

        foreach (DirectoryItem child in candidate.Children)
        {
            if (ContainsItem(child, target))
            {
                return true;
            }
        }

        return false;
    }

    public void HandleItemsLoaded(
        ITreeItemData<DirectoryItem> parent,
        IReadOnlyCollection<ITreeItemData<DirectoryItem?>> children
    )
    {
        if (parent is TreeItemData<DirectoryItem> treeItemData)
        {
            treeItemData.Children = children.OfType<ITreeItemData<DirectoryItem>>().ToList();
        }
    }

    private bool DirectoryHasSubdirectories(string path)
    {
        try
        {
            return _getDirectories(path).Length != 0;
        }
        catch
        {
            return false;
        }
    }
}
