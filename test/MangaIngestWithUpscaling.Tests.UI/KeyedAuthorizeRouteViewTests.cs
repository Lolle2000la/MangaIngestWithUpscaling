using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using RouteData = Microsoft.AspNetCore.Components.RouteData;

namespace MangaIngestWithUpscaling.Tests.UI;

public class KeyedAuthorizeRouteViewTests : BunitContext
{
    private void RegisterAuth(bool authenticated)
    {
        var auth = AddAuthorization();
        if (authenticated)
        {
            auth.SetAuthorized("tester");
        }
        else
        {
            auth.SetNotAuthorized();
        }
    }

    [Fact]
    public void RouteParameterChange_RemountsPageAndKeepsLayoutAlive()
    {
        RegisterAuth(authenticated: true);
        TestLayout.MountCount = 0;
        AuthorizedSamplePage.MountCount = 0;
        AuthorizedSamplePage.DisposeCount = 0;

        var route1 = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["ItemId"] = 1 }
        );
        var route2 = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["ItemId"] = 2 }
        );

        IRenderedComponent<CascadingAuthenticationState> cut = Render<CascadingAuthenticationState>(
            p =>
                p.AddChildContent<KeyedAuthorizeRouteView>(rv =>
                    rv.Add(x => x.RouteData, route1).Add(x => x.DefaultLayout, typeof(TestLayout))
                )
        );

        Assert.Equal(1, TestLayout.MountCount);
        Assert.Equal(1, AuthorizedSamplePage.MountCount);
        Assert.Equal(0, AuthorizedSamplePage.DisposeCount);
        Assert.Contains("Item:1:Init:1", cut.Markup);

        cut.Render(p =>
            p.AddChildContent<KeyedAuthorizeRouteView>(rv =>
                rv.Add(x => x.RouteData, route2).Add(x => x.DefaultLayout, typeof(TestLayout))
            )
        );

        Assert.Equal(1, TestLayout.MountCount);
        Assert.Equal(2, AuthorizedSamplePage.MountCount);
        Assert.Equal(1, AuthorizedSamplePage.DisposeCount);
        Assert.Contains("Item:2:Init:2", cut.Markup);
        Assert.DoesNotContain("Item:1:", cut.Markup);
    }

    [Fact]
    public void AuthorizedPage_WhenUnauthenticated_RendersNotAuthorized()
    {
        RegisterAuth(authenticated: false);
        var route = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["ItemId"] = 1 }
        );

        IRenderedComponent<CascadingAuthenticationState> cut = Render<CascadingAuthenticationState>(
            p =>
                p.AddChildContent<KeyedAuthorizeRouteView>(rv =>
                    rv.Add(x => x.RouteData, route)
                        .Add(x => x.DefaultLayout, typeof(TestLayout))
                        .Add(x => x.NotAuthorized, _ => builder => builder.AddContent(0, "DENIED"))
                )
        );

        Assert.Contains("DENIED", cut.Markup);
        Assert.DoesNotContain("Item:1:", cut.Markup);
    }

    [Fact]
    public void AllowAnonymousPage_WhenUnauthenticated_RendersKeyedPage()
    {
        RegisterAuth(authenticated: false);
        var route = new RouteData(
            typeof(AnonymousSamplePage),
            new Dictionary<string, object?> { ["Name"] = "public" }
        );

        IRenderedComponent<CascadingAuthenticationState> cut = Render<CascadingAuthenticationState>(
            p =>
                p.AddChildContent<KeyedAuthorizeRouteView>(rv =>
                    rv.Add(x => x.RouteData, route).Add(x => x.DefaultLayout, typeof(TestLayout))
                )
        );

        Assert.Contains("Anon:public", cut.Markup);
    }

    [Fact]
    public void BuildRouteKey_IsDeterministicAcrossParameterOrdering()
    {
        var routeA = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["A"] = 1, ["B"] = "x" }
        );
        var routeB = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["B"] = "x", ["A"] = 1 }
        );

        Assert.Equal(
            KeyedAuthorizeRouteView.BuildRouteKey(routeA),
            KeyedAuthorizeRouteView.BuildRouteKey(routeB)
        );

        var routeNull = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["A"] = null }
        );
        var routeEmpty = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["A"] = "" }
        );
        Assert.NotEqual(
            KeyedAuthorizeRouteView.BuildRouteKey(routeNull),
            KeyedAuthorizeRouteView.BuildRouteKey(routeEmpty)
        );

        var routeInjected = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["A"] = "1|B=2" }
        );
        var routeSplit = new RouteData(
            typeof(AuthorizedSamplePage),
            new Dictionary<string, object?> { ["A"] = "1", ["B"] = "2" }
        );
        Assert.NotEqual(
            KeyedAuthorizeRouteView.BuildRouteKey(routeInjected),
            KeyedAuthorizeRouteView.BuildRouteKey(routeSplit)
        );
    }

    private sealed class TestLayout : LayoutComponentBase
    {
        public static int MountCount;

        protected override void OnInitialized() => MountCount++;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "div");
            builder.AddAttribute(1, "class", "test-layout");
            builder.AddContent(2, Body);
            builder.CloseElement();
        }
    }

    [Authorize]
    private sealed class AuthorizedSamplePage : ComponentBase, IDisposable
    {
        public static int MountCount;
        public static int DisposeCount;
        private int _initId;

        [Parameter]
        public int ItemId { get; set; }

        protected override void OnInitialized() => _initId = ++MountCount;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.AddContent(0, $"Item:{ItemId}:Init:{_initId}");
        }

        public void Dispose() => DisposeCount++;
    }

    [AllowAnonymous]
    private sealed class AnonymousSamplePage : ComponentBase
    {
        [Parameter]
        public string? Name { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.AddContent(0, $"Anon:{Name}");
        }
    }
}
