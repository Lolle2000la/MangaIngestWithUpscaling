using System.Globalization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Localization;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Holds the resolved request culture for a single Blazor Server circuit so inbound activities and
/// reconnects keep rendering in the user's locale even when worker/thread-pool threads default to
/// <see cref="CultureInfo.InvariantCulture"/>.
/// </summary>
public sealed class CircuitCultureState
{
    private static readonly CultureInfo FallbackCulture = CultureInfo.GetCultureInfo("en-US");

    private CultureInfo? _culture;
    private CultureInfo? _uiCulture;

    public CircuitCultureState(IHttpContextAccessor httpContextAccessor)
    {
        CaptureFromHttpContext(httpContextAccessor.HttpContext);
    }

    public CultureInfo Culture => _culture ?? FallbackCulture;

    public CultureInfo UICulture => _uiCulture ?? FallbackCulture;

    internal void CaptureFromHttpContext(HttpContext? httpContext)
    {
        IRequestCultureFeature? feature = httpContext?.Features.Get<IRequestCultureFeature>();
        if (feature is not null)
        {
            if (!string.IsNullOrEmpty(feature.RequestCulture.Culture.Name))
            {
                _culture = feature.RequestCulture.Culture;
            }

            if (!string.IsNullOrEmpty(feature.RequestCulture.UICulture.Name))
            {
                _uiCulture = feature.RequestCulture.UICulture;
            }

            return;
        }

        CaptureFromCurrentThreadIfUnset();
    }

    internal void CaptureFromCurrentThreadIfUnset()
    {
        if (_culture is null && !string.IsNullOrEmpty(CultureInfo.CurrentCulture.Name))
        {
            _culture = CultureInfo.CurrentCulture;
        }

        if (_uiCulture is null && !string.IsNullOrEmpty(CultureInfo.CurrentUICulture.Name))
        {
            _uiCulture = CultureInfo.CurrentUICulture;
        }
    }
}

/// <summary>
/// Restores the circuit's captured culture around every inbound Blazor Server activity (clicks,
/// navigations, form posts, and JS interop callbacks).
/// </summary>
public sealed class CultureCircuitHandler(CircuitCultureState cultureState) : CircuitHandler
{
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        cultureState.CaptureFromCurrentThreadIfUnset();
        return Task.CompletedTask;
    }

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next
    ) =>
        async context =>
        {
            cultureState.CaptureFromCurrentThreadIfUnset();
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentCulture = cultureState.Culture;
            CultureInfo.CurrentUICulture = cultureState.UICulture;
            try
            {
                await next(context);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        };
}
