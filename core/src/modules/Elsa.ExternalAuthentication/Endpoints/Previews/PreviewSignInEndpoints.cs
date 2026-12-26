using Elsa.Abstractions;
using Elsa.Common.Multitenancy;
using Elsa.ExternalAuthentication.Constants;
using Elsa.ExternalAuthentication.Models;
using Elsa.ExternalAuthentication.Permissions;
using Elsa.ExternalAuthentication.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Elsa.ExternalAuthentication.Endpoints.Previews;

internal sealed class InitiatePreview(PreviewSignInService previews, ITenantAccessor tenantAccessor) : ElsaEndpointWithoutRequest
{
    public override void Configure()
    {
        Post("/external-authentication/connections/{connectionId}/preview");
        RequirePermission(ExternalAuthenticationResourcePermissions.Connections, ExternalAuthenticationVerbs.Preview);
    }

    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        if (!Connections.ConnectionEndpointSupport.TryGetExpectedRevision(HttpContext, out var revision))
        {
            HttpContext.Response.StatusCode = StatusCodes.Status428PreconditionRequired;
            return;
        }
        var result = await previews.InitiateAsync(Route<string>("connectionId")!, revision, tenantAccessor.TenantId, User, cancellationToken);
        switch (result)
        {
            case PreviewInitiationResult.Started(var handle, var expiresAt):
                await HttpContext.Response.WriteAsJsonAsync(new PreviewInitiationResponse(BuildAuthorizePath(HttpContext.Request.PathBase, HttpContext.Request.Path, handle), expiresAt), cancellationToken);
                return;
            case PreviewInitiationResult.PreconditionFailed(var currentRevision):
                HttpContext.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
                await HttpContext.Response.WriteAsJsonAsync(new { error = "precondition_failed", currentRevision }, cancellationToken);
                return;
            case PreviewInitiationResult.NotFound:
                HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            default:
                HttpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
        }
    }

    internal static string BuildAuthorizePath(PathString pathBase, PathString requestPath, string handle)
    {
        const string routeMarker = "/external-authentication/connections/";
        var requestPathValue = requestPath.Value ?? string.Empty;
        var markerIndex = requestPathValue.LastIndexOf(routeMarker, StringComparison.OrdinalIgnoreCase);
        var routePrefix = markerIndex >= 0 ? requestPathValue[..markerIndex].TrimEnd('/') : string.Empty;
        var applicationPrefix = pathBase.Value?.TrimEnd('/') ?? string.Empty;
        return $"{applicationPrefix}{routePrefix}/external-authentication/previews/{Uri.EscapeDataString(handle)}/authorize";
    }
}

internal sealed class AuthorizePreview(PreviewSignInService previews) : ElsaEndpointWithoutRequest
{
    public override void Configure()
    {
        Get("/external-authentication/previews/{previewHandle}/authorize");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(ExternalAuthenticationRateLimitPolicyNames.ExternalInitiation));
    }

    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        var result = await previews.AuthorizeAsync(Route<string>("previewHandle")!, cancellationToken);
        if (result is PreviewAuthorizeResult.Redirect(var navigationUri))
        {
            await Send.RedirectAsync(navigationUri.ToString(), allowRemoteRedirects: true);
            return;
        }
        await Send.StatusCodeAsync(StatusCodes.Status410Gone, cancellationToken);
    }
}

internal sealed class CompletePreview(PreviewSignInService previews) : ElsaEndpointWithoutRequest
{
    public override void Configure()
    {
        Get("/external-authentication/previews/callback/{connectionId}");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(ExternalAuthenticationRateLimitPolicyNames.ProviderCallback));
    }

    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        var parameters = HttpContext.Request.Query.ToDictionary(x => x.Key, x => (IReadOnlyCollection<string>)x.Value.Where(value => value is not null).Select(value => value!).ToArray(), StringComparer.Ordinal);
        var result = await previews.CompleteAsync(Route<string>("connectionId")!, HttpContext.Request.Query["state"].ToString(), parameters, cancellationToken);
        var reason = (result as PreviewCallbackResult.Invalid)?.Reason;
        HttpContext.Response.StatusCode = reason is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest;

        // The provider sends a person's browser here; everything else keeps getting JSON.
        if (HttpContext.Request.GetTypedHeaders().Accept.Any(accept => accept.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)))
        {
            HttpContext.Response.ContentType = "text/html; charset=utf-8";
            HttpContext.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
            await HttpContext.Response.WriteAsync(Page(reason), cancellationToken);
            return;
        }

        await HttpContext.Response.WriteAsJsonAsync(new { completed = reason is null, reason }, cancellationToken);
    }

    // Fixed sentences only: nothing of the request or the provider's answer is written into the page.
    private static string Page(string? reason)
    {
        var (title, text) = reason switch
        {
            null => ("The test sign-in worked", "You can close this tab. The result is on the page where you started the test."),
            PreviewFailureReasons.ConnectionChanged => ("The connection was changed", "Its settings changed after you started this test. Close this tab and start the test again."),
            PreviewFailureReasons.SignInFailed => ("The test sign-in failed", "The identity provider refused the sign-in, or its answer could not be accepted. Close this tab and check the connection's settings."),
            _ => ("This test sign-in is no longer valid", "It expired or was already used. Close this tab and start the test again.")
        };

        return $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{title}}</title>
            <style>:root{color-scheme:light dark}body{font:16px/1.5 system-ui,sans-serif;max-width:32rem;margin:20vh auto;padding:0 1.5rem}h1{font-size:1.25rem}</style></head>
            <body><h1>{{title}}</h1><p>{{text}}</p></body>
            </html>
            """;
    }
}

internal sealed class GetPreviewResult(PreviewSignInService previews, ITenantAccessor tenantAccessor) : ElsaEndpointWithoutRequest
{
    public override void Configure()
    {
        Get("/external-authentication/previews/{previewHandle}");
        RequirePermission(ExternalAuthenticationResourcePermissions.Connections, ExternalAuthenticationVerbs.Preview);
    }

    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        var result = await previews.TakeResultAsync(Route<string>("previewHandle")!, tenantAccessor.TenantId, User, cancellationToken);
        if (result is TakeResult<PreviewResult>.Taken { Value: var preview })
        {
            await HttpContext.Response.WriteAsJsonAsync(PreviewResultDocument.From(preview), cancellationToken);
            return;
        }
        var statusCode = result is TakeResult<PreviewResult>.Expired or TakeResult<PreviewResult>.AlreadyConsumed ? StatusCodes.Status410Gone : StatusCodes.Status404NotFound;
        await Send.StatusCodeAsync(statusCode, cancellationToken);
    }
}

internal sealed record PreviewInitiationResponse(string NavigationUrl, DateTimeOffset ExpiresAt);
internal sealed record PreviewResultDocument(string ConnectionId, string MaterialRevision, string Issuer, string MaskedSubject, IReadOnlyDictionary<string, IReadOnlyCollection<string>> ProjectedClaims, string PolicyDecision, IReadOnlyCollection<PermissionGrant> PermissionProjection, IReadOnlyCollection<string> Warnings)
{
    public static PreviewResultDocument From(PreviewResult value) => new(value.ConnectionId, value.MaterialRevision, value.Issuer, value.MaskedSubject, value.ProjectedClaims, value.PolicyDecision, value.PermissionProjection, value.Warnings);
}
