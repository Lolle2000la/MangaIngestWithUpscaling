using System.Globalization;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class CultureCircuitHandlerTests
{
    [Fact]
    public async Task CreateInboundActivityHandler_RestoresCapturedRequestCulture()
    {
        var context = new DefaultHttpContext();
        var jaJp = CultureInfo.GetCultureInfo("ja-JP");
        context.Features.Set<IRequestCultureFeature>(
            new RequestCultureFeature(new RequestCulture(jaJp, jaJp), provider: null)
        );
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);

        var state = new CircuitCultureState(accessor);
        var handler = new CultureCircuitHandler(state);

        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

            string? observedUi = null;
            string? observedCulture = null;
            Func<CircuitInboundActivityContext, Task> wrapped =
                handler.CreateInboundActivityHandler(_ =>
                {
                    observedCulture = CultureInfo.CurrentCulture.Name;
                    observedUi = CultureInfo.CurrentUICulture.Name;
                    return Task.CompletedTask;
                });

            await wrapped(null!);

            Assert.Equal("ja-JP", observedCulture);
            Assert.Equal("ja-JP", observedUi);
            Assert.Equal(CultureInfo.InvariantCulture, CultureInfo.CurrentCulture);
            Assert.Equal(CultureInfo.InvariantCulture, CultureInfo.CurrentUICulture);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public void CircuitCultureState_FallsBackToEnUs_WhenHttpContextNullAndInvariant()
    {
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns((HttpContext?)null);

        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

            var state = new CircuitCultureState(accessor);
            Assert.Equal("en-US", state.Culture.Name);
            Assert.Equal("en-US", state.UICulture.Name);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }
}
