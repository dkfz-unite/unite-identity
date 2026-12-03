using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using Unite.Identity.Data.Services;
using Unite.Identity.Services;
using Unite.Identity.Web.Configuration.Options;
using Unite.Identity.Web.Helpers;
using IdentityPermissions = Unite.Identity.Data.Entities.Constants.Permissions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Unite.Identity.Web.Configuration.Extensions;

public sealed record McpResource(Uri Issuer, string Uri);

public static class McpAuthorizationExtensions
{
    public const string MetadataPath = "/.well-known/oauth-authorization-server";
    public const string OAuthPath = "/api/identity/oauth";
    public const string AuthorizePath = OAuthPath + "/authorize";
    public const string ConsentPath = OAuthPath + "/consent";
    public const string TokenPath = OAuthPath + "/token";
    public const string ConnectionsPath = OAuthPath + "/connections";
    public const string SearchScope = IdentityPermissions.Data.Read;

    public static void AddMcpAuthorizationServer(this IServiceCollection services)
    {
        var host = Environment.GetEnvironmentVariable("UNITE_INSTANCE_HOST") ?? "https://localhost";
        var instance = new Uri(host);
        var issuer = new UriBuilder(Uri.UriSchemeHttps, instance.Host, instance.IsDefaultPort ? -1 : instance.Port).Uri;
        var resource = new Uri(issuer, "/mcp").AbsoluteUri;
        var key = new ApiOptions().Key;
        var signingKey = new SymmetricSecurityKey(HMACSHA256.HashData(key, "unite-mcp-signing"u8));
        var encryptionKey = new SymmetricSecurityKey(HMACSHA256.HashData(key, "unite-mcp-encryption"u8));

        services.AddOpenIddict()
            .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<IdentityDbContext>())
            .AddServer(options =>
            {
                options.SetIssuer(issuer)
                    .SetConfigurationEndpointUris(MetadataPath)
                    .SetJsonWebKeySetEndpointUris(Array.Empty<Uri>())
                    .SetAuthorizationEndpointUris(AuthorizePath, ConsentPath)
                    .SetTokenEndpointUris(TokenPath)
                    .SetRevocationEndpointUris(OAuthPath + "/revoke")
                    .AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .RequireProofKeyForCodeExchange()
                    .RegisterResources(resource)
                    .RegisterScopes(SearchScope)
                    .SetAccessTokenLifetime(TimeSpan.FromMinutes(TokenHelper.TOKEN_EXPIRY_MINUTES))
                    .SetRefreshTokenLifetime(TimeSpan.FromDays(SessionService.LifetimeDays))
                    .SetRefreshTokenReuseLeeway(null)
                    .DisableSlidingRefreshTokenExpiration()
                    .UseReferenceRefreshTokens()
                    .DisableAccessTokenEncryption()
                    .AddSigningCredentials(new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256))
                    // OpenIddict also requires an asymmetric signing key.
                    .AddEphemeralSigningKey()
                    .AddEncryptionKey(encryptionKey);

                options.Configure(server => server.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
                options.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough();
            });

        services.AddSingleton(new McpResource(issuer, resource));
    }

    public static void UseMcpPublicAddress(this WebApplication app)
    {
        var resource = app.Services.GetRequiredService<McpResource>();
        var publicHost = HostString.FromUriComponent(resource.Issuer.Authority);

        app.UseWhen(context => context.Request.Path.StartsWithSegments(OAuthPath) ||
                               context.Request.Path == MetadataPath, branch =>
        {
            branch.Use(async (context, next) =>
            {
                // These routes are proxied from the portal's HTTPS listener on the private service network.
                if (!context.Request.IsHttps && context.Request.Headers["X-Forwarded-Proto"] == "https")
                    context.Request.Scheme = Uri.UriSchemeHttps;
                if (!context.Request.IsHttps)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                context.Request.Host = publicHost;
                await next(context);
            });
        });
    }
}
