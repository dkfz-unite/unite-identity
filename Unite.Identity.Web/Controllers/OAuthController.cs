using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Unite.Identity.Data.Entities;
using Unite.Identity.Data.Entities.Enums;
using Unite.Identity.Services;
using Unite.Identity.Web.Configuration.Constants;
using Unite.Identity.Web.Configuration.Extensions;
using Unite.Identity.Web.Helpers;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static Unite.Identity.Web.Configuration.Extensions.McpAuthorizationExtensions;

namespace Unite.Identity.Web.Controllers;

[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public class OAuthController : ControllerBase
{
    private record OAuthConnection(string Id, string Client, DateTimeOffset Expires);

    private const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    private const string ExpiryClaim = "unite_connection_expires";


    private readonly UserService _users;
    private readonly IOpenIddictApplicationManager _applications;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly IOpenIddictTokenManager _tokens;
    private readonly McpResource _resource;
    private readonly IAntiforgery _antiforgery;


    public OAuthController(UserService users, IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, McpResource resource,
        IAntiforgery antiforgery)
    {
        _users = users;
        _applications = applications;
        _authorizations = authorizations;
        _tokens = tokens;
        _resource = resource;
        _antiforgery = antiforgery;
    }


    [HttpGet(AuthorizePath)]
    public IActionResult AuthorizeClient()
    {
        var request = HttpContext.GetOpenIddictServerRequest();
        if (!IsSearchAuthorization(request))
            return Reject(Errors.InvalidRequest, $"The MCP resource and {SearchScope} scope are required.");

        var user = GetBrowserUser();
        if (user == null)
            return Redirect(QueryHelpers.AddQueryString("/login", "oauth_return", AuthorizePath + Request.QueryString));

        if (!CanConnect(user))
            return Reject(Errors.AccessDenied, "This account cannot connect to UNITE Search.");

        return Redirect("/oauth/consent" + Request.QueryString);
    }

    [HttpGet(ConsentPath)]
    public async Task<IActionResult> Consent()
    {
        var request = HttpContext.GetOpenIddictServerRequest();
        if (!IsSearchAuthorization(request))
            return BadRequest($"The MCP resource and {SearchScope} scope are required.");

        var user = GetBrowserUser();
        if (user == null)
            return Unauthorized();

        if (!CanConnect(user))
            return Forbid();

        var client = await _applications.FindByClientIdAsync(request.ClientId, HttpContext.RequestAborted);
        var name = await _applications.GetDisplayNameAsync(client, HttpContext.RequestAborted);
        var token = _antiforgery.GetAndStoreTokens(HttpContext);

        return Ok(new
        {
            Client = name ?? request.ClientId,
            SessionService.LifetimeDays,
            FormField = token.FormFieldName,
            FormToken = token.RequestToken
        });
    }

    [HttpPost(AuthorizePath)]
    public async Task<IActionResult> ApproveClient([FromForm] string decision)
    {
        var isConsentValid = await _antiforgery.IsRequestValidAsync(HttpContext);
        if (!isConsentValid)
            return BadRequest("The consent form has expired. Restart the connection.");

        var request = HttpContext.GetOpenIddictServerRequest();
        if (!IsSearchAuthorization(request))
            return Reject(Errors.InvalidRequest, $"The MCP resource and {SearchScope} scope are required.");

        var user = GetBrowserUser();
        if (decision != "approve" || !CanConnect(user))
            return Reject(Errors.AccessDenied, "The connection was declined or the session expired.");

        var expires = DateTimeOffset.UtcNow.AddDays(SessionService.LifetimeDays);
        var principal = CreatePrincipal(user, expires);
        var client = await _applications.FindByClientIdAsync(request.ClientId, HttpContext.RequestAborted);
        var clientId = await _applications.GetIdAsync(client, HttpContext.RequestAborted);
        var grant = await _authorizations.CreateAsync(new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = clientId,
            Subject = principal.GetClaim(Claims.Subject),
            Scopes = { SearchScope },
            Status = Statuses.Valid,
            Type = AuthorizationTypes.Permanent
        }, HttpContext.RequestAborted);

        var authorizationId = await _authorizations.GetIdAsync(grant, HttpContext.RequestAborted);
        principal.SetAuthorizationId(authorizationId);

        return SignIn(principal, Scheme);
    }

    [HttpPost(TokenPath)]
    public async Task<IActionResult> Exchange()
    {
        var request = HttpContext.GetOpenIddictServerRequest();
        var resources = request.GetResources();
        var checkResource = request.IsAuthorizationCodeGrantType() || !resources.IsEmpty;
        if (checkResource && !resources.SequenceEqual([_resource.Uri]))
            return Reject(Errors.InvalidTarget, "The token is only available for the UNITE MCP resource.");

        var authentication = await HttpContext.AuthenticateAsync(Scheme);
        var principal = authentication.Principal;
        if (principal == null)
            return RejectInvalidGrant();

        if (!int.TryParse(principal.GetClaim(Claims.Subject), out var userId))
            return RejectInvalidGrant();

        if (!long.TryParse(principal.GetClaim(ExpiryClaim), out var deadline))
            return RejectInvalidGrant();

        var expires = DateTimeOffset.FromUnixTimeSeconds(deadline);
        var user = _users.Get(userId);
        var lifetime = expires - DateTimeOffset.UtcNow;
        if (lifetime <= TimeSpan.Zero || !CanConnect(user))
            return RejectInvalidGrant();

        var updated = CreatePrincipal(user, expires);
        updated.SetAuthorizationId(principal.GetAuthorizationId());

        var accessLifetime = TimeSpan.FromMinutes(TokenHelper.TOKEN_EXPIRY_MINUTES);
        updated.SetAccessTokenLifetime(lifetime < accessLifetime ? lifetime : accessLifetime);
        updated.SetRefreshTokenLifetime(lifetime);
        _users.UpdateActivity(user);

        return SignIn(updated, Scheme);
    }

    [HttpGet(ConnectionsPath)]
    [Authorize(Policy = Policies.User)]
    public async Task<IActionResult> Connections()
    {
        var user = GetAccountUser();
        if (user == null)
            return Forbid();

        var connections = new List<OAuthConnection>();
        var cancellationToken = HttpContext.RequestAborted;
        var subject = user.Id.ToString(CultureInfo.InvariantCulture);

        await foreach (var grant in _authorizations.FindBySubjectAsync(subject, cancellationToken))
        {
            var isValidGrant = await _authorizations.HasStatusAsync(grant, Statuses.Valid, cancellationToken);
            if (!isValidGrant)
                continue;

            var id = await _authorizations.GetIdAsync(grant, cancellationToken);
            var expires = await GetRefreshTokenExpiry(id, cancellationToken);
            if (expires == null || expires <= DateTimeOffset.UtcNow)
                continue;

            var clientId = await _authorizations.GetApplicationIdAsync(grant, cancellationToken);
            var client = await _applications.FindByIdAsync(clientId, cancellationToken);
            if (client == null)
                continue;

            var name = await _applications.GetDisplayNameAsync(client, cancellationToken);
            connections.Add(new OAuthConnection(id, name, expires.Value));
        }

        return Ok(connections);
    }

    [HttpDelete(ConnectionsPath + "/{id}")]
    [Authorize(Policy = Policies.User)]
    public async Task<IActionResult> Disconnect(string id)
    {
        var user = GetAccountUser();
        if (user == null)
            return Forbid();

        var cancellationToken = HttpContext.RequestAborted;
        var grant = await _authorizations.FindByIdAsync(id, cancellationToken);
        if (grant == null)
            return NotFound();

        var subject = await _authorizations.GetSubjectAsync(grant, cancellationToken);
        if (subject != user.Id.ToString(CultureInfo.InvariantCulture))
            return NotFound();

        var revoked = await _authorizations.TryRevokeAsync(grant, cancellationToken);
        if (!revoked)
            return Conflict("The connection has changed. Reload and try again.");

        return NoContent();
    }


    private bool IsSearchAuthorization(OpenIddictRequest request)
    {
        return request.HasScope(SearchScope) && request.GetResources().SequenceEqual([_resource.Uri]);
    }

    private async Task<DateTimeOffset?> GetRefreshTokenExpiry(string authorizationId, CancellationToken cancellationToken)
    {
        await foreach (var token in _tokens.FindByAuthorizationIdAsync(authorizationId, cancellationToken))
        {
            var isRefreshToken = await _tokens.HasTypeAsync(token, TokenTypeIdentifiers.RefreshToken, cancellationToken);
            if (!isRefreshToken)
                continue;

            var isValidToken = await _tokens.HasStatusAsync(token, Statuses.Valid, cancellationToken);
            if (!isValidToken)
                continue;

            var expires = await _tokens.GetExpirationDateAsync(token, cancellationToken);
            return expires;
        }

        return null;
    }

    private User GetBrowserUser()
    {
        var session = CookieHelper.GetSessionCookie(Request);
        if (string.IsNullOrEmpty(session))
            return null;

        var now = DateTime.UtcNow;
        return _users.Get(user => user.IsActive &&
            user.UserSessions.Any(entry => entry.Session == session && entry.Expires > now));
    }

    private User GetAccountUser()
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
            return null;

        return _users.Get(user => user.Id == id && user.IsActive);
    }

    private static bool CanConnect(User user)
    {
        if (user == null)
            return false;

        if (!user.IsActive)
            return false;

        return user.UserPermissions.Any(permission => permission.PermissionId == Permission.DataRead);
    }

    private ClaimsPrincipal CreatePrincipal(User user, DateTimeOffset expires)
    {
        var identity = new ClaimsIdentity(Scheme);
        identity.SetClaim(Claims.Subject, user.Id.ToString(CultureInfo.InvariantCulture));
        identity.SetClaim(ClaimsHelper.PermissionClaimType, SearchScope);
        identity.SetClaim(ExpiryClaim, expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

        if (user.IsRoot)
            identity.SetClaim(Claims.Role, ClaimsHelper.RootRole);

        identity.SetDestinations(claim => claim.Type == ExpiryClaim ? [] : [Destinations.AccessToken]);

        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(SearchScope, Scopes.OfflineAccess);
        principal.SetResources(_resource.Uri);

        return principal;
    }

    private ForbidResult RejectInvalidGrant()
    {
        return Reject(Errors.InvalidGrant, "Reconnect to UNITE Search.");
    }

    private ForbidResult Reject(string error, string description)
    {
        var properties = new AuthenticationProperties(new Dictionary<string, string>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description
        });

        return Forbid(properties, Scheme);
    }
}
