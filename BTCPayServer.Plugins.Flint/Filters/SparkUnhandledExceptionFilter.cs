using System;

using BTCPayServer.Client.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Flint.Filters;

/// <summary>
/// Answers exceptions from the plugin's controllers instead of letting them escape the request, on both the
/// MVC and the Greenfield surface.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why such a broad net.</b> BTCPay's <c>PluginExceptionHandler</c> answers an unhandled exception whose
/// stack touches the plugin assembly by <em>disabling the plugin and restarting the server</em>. That is the
/// right default for a plugin that is genuinely broken, and the wrong one for everything transient: a
/// database blip while a merchant opens the status page, an SDK call failing while a payout is being answered,
/// a browser tab closed mid-request — the last of these arrives as an <see cref="OperationCanceledException"/>
/// with the request aborted, and a visitor holding nothing but an invoice link must not be able to restart the
/// server. The plugin's newest endpoints carry their own guards for exactly this reason; this filter extends
/// the same answer to the whole surface, so that safety is a property of the controllers rather than of every
/// action remembering it.
/// </para>
/// <para>
/// <b>What is answered.</b> A cancelled request answers nothing, because nobody is listening. Every other
/// exception is logged with its full stack at error level — a real bug stays as visible as it was — and
/// answered with a <c>503</c> the caller can retry: a plugin page that fails once is transient and
/// reloadable, which is what it could never be again had the plugin disabled itself server-wide. The API
/// surface gets a Greenfield-shaped error body; the MVC pages a plain status the layout can render around.
/// </para>
/// <para>
/// <b>What it is not.</b> Not a substitute for the per-action guards that answer with a <em>useful</em> error —
/// a payer mid-checkout is owed a sentence, not a status code — and it deliberately leaves the antiforgery
/// and store-resolution paths alone: those answer before any of the plugin's own code runs.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SparkUnhandledExceptionFilterAttribute : Attribute, IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is OperationCanceledException
            && context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The caller went away and nobody reads this. Answered rather than rethrown, so not even an
            // aborted request can reach the host's plugin-crash handler.
            context.Result = new EmptyResult();
            context.ExceptionHandled = true;
            return;
        }

        var controller = (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerName ?? "Controller";
        context.HttpContext.RequestServices.GetService<ILoggerFactory>()
            ?.CreateLogger($"{typeof(SparkUnhandledExceptionFilterAttribute).Namespace}.{controller}")
            .LogError(context.Exception,
                "An unexpected error answering {Method} {Path} for {User}",
                context.HttpContext.Request.Method,
                context.HttpContext.Request.Path,
                context.HttpContext.User.Identity?.Name ?? "(anonymous)");

        if (context.HttpContext.Response.HasStarted)
        {
            // The response is already on the wire — headers flushed, body part-written by a view that threw
            // mid-render. A result carrying a status code cannot be executed over it (the executor throws,
            // which is exactly the escape this filter exists to prevent), so the request ends where it
            // stands and the log above is the record.
            context.Result = new EmptyResult();
            context.ExceptionHandled = true;
            return;
        }

        if (IsGreenfield(context))
        {
            context.Result = new ObjectResult(new GreenfieldAPIError(
                "flint-unavailable",
                "Flint could not answer this request. The failure was logged on the server; please retry."))
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };
        }
        else
        {
            context.Result = new ContentResult
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable,
                ContentType = "text/plain; charset=utf-8",
                Content = "Flint could not answer this request. The failure was logged on the server; please retry."
            };
        }
        context.ExceptionHandled = true;
    }

    private static bool IsGreenfield(ExceptionContext context) =>
        (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerTypeInfo
            .IsDefined(typeof(ApiControllerAttribute), inherit: false) is true;
}
