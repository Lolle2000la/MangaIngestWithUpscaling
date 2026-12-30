using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using RouteData = Microsoft.AspNetCore.Components.RouteData;

namespace MangaIngestWithUpscaling.Components;

/// <summary>
/// <see cref="RouteView"/> that preserves <see cref="AuthorizeRouteView"/> authorization semantics
/// while keying the routed page component by page type and route values. Navigating between
/// instances of the same route (e.g. <c>/mangas/1</c> to <c>/mangas/2</c>) disposes the old page
/// and mounts a fresh one — including its subscriptions and child state — without remounting the
/// surrounding layout.
/// </summary>
public sealed class KeyedAuthorizeRouteView : RouteView
{
    [Parameter]
    public RenderFragment<AuthenticationState>? NotAuthorized { get; set; }

    [Parameter]
    public RenderFragment? Authorizing { get; set; }

    [Parameter]
    public object? Resource { get; set; }

    protected override void Render(RenderTreeBuilder builder)
    {
        RouteData routeData = RouteData;
        Type? pageLayoutType = routeData.PageType.GetCustomAttribute<LayoutAttribute>()?.LayoutType
            ?? DefaultLayout;

        builder.OpenComponent<LayoutView>(0);
        builder.AddComponentParameter(1, nameof(LayoutView.Layout), pageLayoutType);
        builder.AddComponentParameter(
            2,
            nameof(LayoutView.ChildContent),
            (RenderFragment)(inner => RenderAuthorizedPage(inner, routeData))
        );
        builder.CloseComponent();
    }

    private void RenderAuthorizedPage(RenderTreeBuilder builder, RouteData routeData)
    {
        Type pageType = routeData.PageType;
        if (pageType.GetCustomAttributes(inherit: true).Any(a => a is IAllowAnonymous))
        {
            RenderKeyedPage(builder, routeData);
            return;
        }

        IAuthorizeData[] authorizeData = pageType
            .GetCustomAttributes(typeof(IAuthorizeData), inherit: true)
            .Cast<IAuthorizeData>()
            .ToArray();

        if (authorizeData.Length == 0)
        {
            RenderKeyedPage(builder, routeData);
            return;
        }

        builder.OpenComponent<AuthorizeRouteGate>(0);
        builder.AddComponentParameter(1, nameof(AuthorizeRouteGate.AuthorizeData), authorizeData);
        builder.AddComponentParameter(
            2,
            nameof(AuthorizeRouteGate.Resource),
            Resource ?? routeData
        );
        builder.AddComponentParameter(
            3,
            nameof(AuthorizeRouteGate.Authorized),
            (RenderFragment<AuthenticationState>)(_ => inner => RenderKeyedPage(inner, routeData))
        );
        builder.AddComponentParameter(4, nameof(AuthorizeRouteGate.NotAuthorized), NotAuthorized);
        builder.AddComponentParameter(5, nameof(AuthorizeRouteGate.Authorizing), Authorizing);
        builder.CloseComponent();
    }

    private static void RenderKeyedPage(RenderTreeBuilder builder, RouteData routeData)
    {
        builder.OpenComponent(0, routeData.PageType);
        builder.SetKey(BuildRouteKey(routeData));
        foreach (KeyValuePair<string, object?> kvp in routeData.RouteValues)
        {
            builder.AddComponentParameter(1, kvp.Key, kvp.Value);
        }

        builder.CloseComponent();
    }

    internal static string BuildRouteKey(RouteData routeData)
    {
        string typeName = routeData.PageType.FullName ?? routeData.PageType.Name;
        if (routeData.RouteValues.Count == 0)
        {
            return typeName;
        }

        var sb = new StringBuilder();
        sb.Append(typeName.Length).Append(':').Append(typeName);
        foreach (
            KeyValuePair<string, object?> kvp in routeData.RouteValues.OrderBy(
                x => x.Key,
                StringComparer.Ordinal
            )
        )
        {
            sb.Append('|').Append(kvp.Key.Length).Append(':').Append(kvp.Key);
            if (kvp.Value is null)
            {
                sb.Append("=N");
            }
            else
            {
                string formatted = Convert.ToString(kvp.Value, CultureInfo.InvariantCulture) ?? "";
                sb.Append("=S").Append(formatted.Length).Append(':').Append(formatted);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Thin <see cref="AuthorizeViewCore"/> wrapper reusing ASP.NET Core's official authorization
    /// pipeline for a routed page's <see cref="IAuthorizeData"/> attributes.
    /// </summary>
    private sealed class AuthorizeRouteGate : AuthorizeViewCore
    {
        [Parameter]
        public IAuthorizeData[]? AuthorizeData { get; set; }

        protected override IAuthorizeData[]? GetAuthorizeData() => AuthorizeData;
    }
}
