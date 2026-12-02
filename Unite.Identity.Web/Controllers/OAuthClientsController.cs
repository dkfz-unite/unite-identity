using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using Unite.Identity.Web.Configuration.Extensions;
using Unite.Identity.Web.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Unite.Identity.Web.Controllers;

[ApiController]
[Authorize(Roles = "Root")]
[Route(McpAuthorizationExtensions.OAuthPath + "/clients")]
public class OAuthClientsController : ControllerBase
{
    private readonly IOpenIddictApplicationManager _applications;
    private readonly McpResource _resource;


    public OAuthClientsController(IOpenIddictApplicationManager applications, McpResource resource)
    {
        _applications = applications;
        _resource = resource;
    }


    [HttpPost]
    public async Task<IActionResult> Register(OAuthClientModel model, CancellationToken cancellationToken)
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = model.Id,
            DisplayName = model.Name,
            ClientType = ClientTypes.Public,
            ConsentType = ConsentTypes.Explicit,
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + McpAuthorizationExtensions.SearchScope,
                Permissions.Prefixes.Resource + _resource.Uri
            }
        };

        descriptor.RedirectUris.UnionWith(model.RedirectUris);

        var existingClient = await _applications.FindByClientIdAsync(model.Id, cancellationToken);
        if (existingClient != null)
            return Conflict("A client with that id is already registered.");

        try
        {
            await _applications.CreateAsync(descriptor, cancellationToken);
        }
        catch (OpenIddictExceptions.ValidationException exception)
        {
            return BadRequest(exception.Results.Select(result => result.ErrorMessage));
        }

        return Created(Request.Path, new { model.Id, model.Name, model.RedirectUris });
    }
}
