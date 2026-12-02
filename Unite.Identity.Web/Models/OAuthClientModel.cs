namespace Unite.Identity.Web.Models;

public class OAuthClientModel
{
    public string Id { get; set; }
    public string Name { get; set; }
    public Uri[] RedirectUris { get; set; }
}
