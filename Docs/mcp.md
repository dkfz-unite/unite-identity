# Connect an MCP client to UNITE Search

The portal exposes read-only donor search at `https://<unite-host>/mcp`.
Identity uses the existing `UNITE_INSTANCE_HOST` and `UNITE_API_KEY`.
Composer receives those same settings. Apply the Identity database OAuth
migration before registering clients.

## Register a client

Register an approved MCP client once per installation. As root, send
`POST /api/identity/oauth/clients` with the usual portal bearer token and the
client's exact callback URL. For example:

```json
{
  "id": "research-client",
  "name": "Research client",
  "redirectUris": ["https://client.example/oauth/callback"]
}
```

Invalid registration fields return HTTP 400 with Identity's field-level
validation messages.

Configure that client as an OAuth public client with the registered ID. The
client discovers the authorization and token endpoints through the MCP resource
metadata. It requests `Data.Read` for the canonical `/mcp` resource and uses
Authorization Code with S256 PKCE. UNITE asks the user to sign in with their
existing account when needed and approve the connection on the UNITE portal.
Identity validates the consent request and handles the OAuth redirects and tokens.
Any active account with `Data.Read` can connect, including Root. Searches use
the account's existing project access and Root role.

## Refresh and disconnect

Access JWTs last up to 15 minutes. The client sends its opaque refresh token to
`POST /api/identity/oauth/token` as form data with `grant_type=refresh_token`
and the registered `client_id`. Each successful refresh returns a replacement
refresh token and reloads the account's active status and read permission.
Clients should serialize refreshes and save the replacement before refreshing
again. Reuse of a spent refresh token invalidates the connection's token chain.
The connection expires 30 days after approval.

Users can disconnect a client from **Account → Connected apps**. The client may
also revoke a token at `/api/identity/oauth/revoke`. An access JWT Composer has
already accepted can remain usable until its own expiry. Project scope is
resolved by Composer using the same indexed membership as the portal.

The portal serves the OAuth routes over HTTPS and forwards them to the internal
Identity service. Deploy the portal, Identity, and Composer together for MCP.
