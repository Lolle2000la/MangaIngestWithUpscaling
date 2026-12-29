using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.RemoteWorker.Background;

/// <summary>
/// The optional page-streaming capabilities negotiated with the connected server in the
/// <c>CheckConnection</c> handshake, stored for the lifetime of this worker process. A server that
/// predates the capability field advertises 0 (<see cref="UpscalingCapabilities.None" />): every
/// optional feature must then fall back to its legacy wire shape (for example the manifest carries
/// no attempt id and uploads omit it too).
/// </summary>
public static class ServerCapabilities
{
    private static int _negotiated;

    /// <summary>
    /// What this worker and the server both support: the server's advertised flags intersected with
    /// <see cref="UpscalingCapabilities.Supported" />.
    /// </summary>
    public static UpscalingCapabilities Negotiated =>
        (UpscalingCapabilities)Volatile.Read(ref _negotiated);

    /// <summary>True when the negotiated set contains every flag in <paramref name="capability" />.</summary>
    public static bool Has(UpscalingCapabilities capability) =>
        (Negotiated & capability) == capability;

    /// <summary>
    /// Records what the server advertised in its <c>CheckConnection</c> response and returns the
    /// intersection with what this worker supports. Bits the worker does not itself speak are
    /// dropped, so the worker never relies on a capability it cannot honour.
    /// </summary>
    public static UpscalingCapabilities Negotiate(int serverCapabilities)
    {
        UpscalingCapabilities negotiated =
            (UpscalingCapabilities)serverCapabilities & UpscalingCapabilities.Supported;
        Volatile.Write(ref _negotiated, (int)negotiated);
        return negotiated;
    }

    /// <summary>Clears the negotiated capabilities, restoring the legacy (0) default.</summary>
    public static void Reset() => Volatile.Write(ref _negotiated, 0);

    /// <summary>
    /// The <c>CheckConnection</c> request this worker sends: its protocol range and the optional
    /// capabilities it supports, so the server can compute the intersection.
    /// </summary>
    public static CheckConnectionRequest CreateHandshakeRequest(
        string? workerId = null,
        bool isEphemeral = false,
        string? displayName = null
    ) =>
        new()
        {
            ProtocolVersion = UpscalingProtocolVersion.Current,
            MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
            Capabilities = (int)UpscalingCapabilities.Supported,
            WorkerId = workerId ?? Environment.MachineName,
            IsEphemeral = isEphemeral,
            DisplayName = displayName ?? Environment.MachineName,
        };
}
