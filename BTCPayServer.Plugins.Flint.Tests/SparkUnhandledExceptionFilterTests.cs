using System;
using System.Reflection;
using System.Threading;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.Flint.Controllers;
using BTCPayServer.Plugins.Flint.Filters;
using System.IO;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The plugin's last line of defence against its own controllers throwing.
/// </summary>
/// <remarks>
/// BTCPay answers an unhandled exception whose stack touches the plugin assembly by disabling the plugin and
/// restarting the server, so an aborted browser tab mid-request — an <see cref="OperationCanceledException"/>\n/// with the request gone — or a transient database blip on a merchant's page must be answered inside the
/// request instead. The per-action guards the newest endpoints carry answer with a useful sentence; this
/// filter's job is only that nothing escapes, which is what these tests pin.
/// </remarks>
public class SparkUnhandledExceptionFilterTests
{
    [Fact]
    public async Task A_cancelled_request_is_answered_with_nothing_rather_than_escaping()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var context = Context(typeof(SparkController), requestAborted: cts.Token);
        context.Exception = new OperationCanceledException(cts.Token);

        new SparkUnhandledExceptionFilterAttribute().OnException(context);

        Assert.True(context.ExceptionHandled);
        Assert.IsType<EmptyResult>(context.Result);
    }

    [Fact]
    public void An_unexpected_exception_is_answered_with_a_retryable_503()
    {
        var context = Context(typeof(SparkController));
        context.Exception = new InvalidOperationException("a transient failure");

        new SparkUnhandledExceptionFilterAttribute().OnException(context);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ContentResult>(context.Result);
        Assert.Equal(503, result.StatusCode);
    }

    [Fact]
    public void The_greenfield_surface_answers_with_a_greenfield_shaped_error()
    {
        var context = Context(typeof(GreenfieldSparkController));
        context.Exception = new InvalidOperationException("a transient failure");

        new SparkUnhandledExceptionFilterAttribute().OnException(context);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(503, result.StatusCode);
        var error = Assert.IsType<GreenfieldAPIError>(result.Value);
        Assert.Equal("flint-unavailable", error.Code);
    }

    [Fact]
    public void An_exception_after_the_response_has_started_ends_the_request_rather_than_throwing_out_of_the_filter()
    {
        // A view that throws mid-render leaves headers already on the wire. A result carrying a status
        // code cannot be executed over that — the executor throws — and that throw would be exactly
        // the escape this filter exists to keep from the host's plugin-crash handler. The request ends
        // where it stands, and the error log is the record.
        var context = Context(typeof(SparkController), responseStarted: true);
        context.Exception = new InvalidOperationException("mid-render");

        new SparkUnhandledExceptionFilterAttribute().OnException(context);

        Assert.True(context.ExceptionHandled);
        Assert.IsType<EmptyResult>(context.Result);
    }

    /// <summary>
    /// The filter is only worth anything where it is applied: an attribute that drifted off a controller
    /// class is a silent reopening of the crash-and-restart path, so the application itself is pinned.
    /// </summary>
    [Theory]
    [InlineData(typeof(SparkController))]
    [InlineData(typeof(GreenfieldSparkController))]
    [InlineData(typeof(UIStablecoinCheckoutController))]
    public void Every_controller_carries_the_filter(Type controller)
    {
        Assert.NotNull(controller.GetCustomAttribute<SparkUnhandledExceptionFilterAttribute>());
    }

    private static ExceptionContext Context(
        Type controllerType,
        CancellationToken requestAborted = default,
        bool responseStarted = false)
    {
        var httpContext = new DefaultHttpContext
        {
            RequestAborted = requestAborted,
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        if (responseStarted)
        {
            // DefaultHttpContext's own response feature never starts; a mid-render throw has.
            httpContext.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        }
        var descriptor = new ControllerActionDescriptor
        {
            ControllerTypeInfo = controllerType.GetTypeInfo(),
            ControllerName = controllerType.Name,
            ActionName = "Test",
        };
        return new ExceptionContext(
            new ActionContext(httpContext, new RouteData(), descriptor),
            filters: [])
        {
            Exception = new InvalidOperationException("unset"),
        };
    }

    /// <summary>A response whose headers are already on the wire, as a view that threw mid-render leaves.</summary>
    private sealed class StartedResponseFeature : IHttpResponseFeature
    {
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted => true;
        public void OnStarting(Func<object, Task> callback, object state) { }
        public void OnCompleted(Func<object, Task> callback, object state) { }
        public Microsoft.AspNetCore.Http.IHeaderDictionary Headers { get; set; } = new Microsoft.AspNetCore.Http.HeaderDictionary();
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
    }
}
