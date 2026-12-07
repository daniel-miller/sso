using ITfoxtec.Identity.Saml2;

using Sso.Api.Audiences;
using Sso.Api.Tickets;

namespace Sso.Api
{
    public static class SamlLogin
    {
        // GET /saml/{company}/login?return=https://test.example.com/api/auth/ticket
        //
        // The environment sends the user here with the URL it wants them to return to.
        // That URL is checked against the allowlist before an AuthnRequest is built,
        // not after the assertion comes back - a request that would have nowhere
        // legitimate to return to should never reach the IdP at all.
        //
        // The parameter is optional because a company can publish the bare URL across
        // its enterprise, and that link will never carry one. An absent return falls back to
        // defaultReturnUrl, which the broker validated against this same allowlist at
        // startup. A caller cannot reach that path with a URL of its own choosing: a
        // supplied return is still resolved below exactly as before.
        public static IResult Handle(
            HttpContext context,
            Saml2Configuration config,
            string company,
            string? defaultReturnUrl,
            AudienceRegistry audiences,
            PendingRequestStore pending)
        {
            var returnUrl = context.Request.Query["return"].ToString();

            if (string.IsNullOrWhiteSpace(returnUrl))
                returnUrl = defaultReturnUrl ?? string.Empty;

            if (string.IsNullOrWhiteSpace(returnUrl))
                return Results.Problem(
                    title: "A return URL is required.",
                    detail: "Pass ?return= with the absolute URL to come back to after authentication, "
                        + "or configure Sso:DefaultReturnUrl.",
                    statusCode: StatusCodes.Status400BadRequest);

            // Resolving the audience from the URL is also what validates the URL: an
            // address no configured environment claims resolves to nothing.
            var audience = audiences.ResolveByReturnUrl(returnUrl);
            if (audience is null)
                return Results.Problem(
                    title: "The return URL is not allowed.",
                    detail: "It must sit under the configured return URL prefix of a known environment.",
                    statusCode: StatusCodes.Status400BadRequest);

            var request = pending.Create(company, audience.Key, returnUrl);

            var binding = new Saml2RedirectBinding { RelayState = request.Id };
            var authnRequest = new Saml2AuthnRequest(config)
            {
                AssertionConsumerServiceUrl = new Uri($"{config.Issuer}/acs"),
            };

            binding.Bind(authnRequest);
            return Results.Redirect(binding.RedirectLocation.OriginalString);
        }
    }
}
