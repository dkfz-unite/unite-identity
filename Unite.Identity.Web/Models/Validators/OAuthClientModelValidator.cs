using FluentValidation;

namespace Unite.Identity.Web.Models.Validators;

public class OAuthClientModelValidator : AbstractValidator<OAuthClientModel>
{
    public OAuthClientModelValidator()
    {
        RuleFor(model => model.Id)
            .NotEmpty().WithMessage("Provide a client id.");

        RuleFor(model => model.Name)
            .NotEmpty().WithMessage("Provide a display name.");

        RuleFor(model => model.RedirectUris)
            .NotEmpty().WithMessage("Provide at least one redirect URI.");

        RuleForEach(model => model.RedirectUris)
            .Must(BeValidRedirectUri)
            .WithMessage("Redirects must use HTTPS or loopback HTTP and have no fragment or credentials.");
    }


    private static bool BeValidRedirectUri(Uri uri)
    {
        if (uri == null)
            return false;

        if (!uri.IsAbsoluteUri)
            return false;

        if (!uri.IsWellFormedOriginalString())
            return false;

        if (!string.IsNullOrEmpty(uri.Fragment))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        if (uri.Scheme == Uri.UriSchemeHttps)
            return true;

        if (uri.Scheme != Uri.UriSchemeHttp)
            return false;

        return uri.IsLoopback;
    }
}
