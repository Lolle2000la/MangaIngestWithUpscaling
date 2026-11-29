using MangaIngestWithUpscaling.Shared.Services.FileSystem;

namespace MangaIngestWithUpscaling.Shared.Tests.Infrastructure;

/// <summary>
///     Forwards to the real file system while recording every move and optionally failing it: a rename
///     succeeds on Linux even with the file open, so this is the only deterministic publish failure.
/// </summary>
internal sealed class RecordingFileSystem : IFileSystem
{
    private readonly GenericFileSystem _inner = new();

    public List<MoveCall> Moves { get; } = [];

    /// <summary>When set, <see cref="Move(string, string, bool)"/> throws instead of moving.</summary>
    public bool FailOnMove { get; set; }

    public void Move(string sourceFileName, string destFileName) =>
        Move(sourceFileName, destFileName, overwrite: false);

    public void Move(string sourceFileName, string destFileName, bool overwrite)
    {
        if (FailOnMove)
        {
            throw new IOException($"simulated publish failure for {destFileName}");
        }

        Moves.Add(new MoveCall(sourceFileName, destFileName, overwrite));
        _inner.Move(sourceFileName, destFileName, overwrite);
    }

    public void CreateDirectory(string path) => _inner.CreateDirectory(path);

    public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

    public bool FileExists(string path) => _inner.FileExists(path);

    internal readonly record struct MoveCall(string Source, string Destination, bool Overwrite);
}
