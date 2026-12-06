using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.MvcCore;
using ITfoxtec.Identity.Saml2.Schemas;

using Microsoft.IdentityModel.Tokens.Saml2;

using Sso.Api.Audiences;

namespace Sso.Api
{
    // Logout is scoped, per the decision in the README: the broker ends the
    // IdP session, and each environment clears its own cookie. It clears no cookie
    // here because it sets none - the ticket handoff means the broker never holds a
    // session of its own.
    //
    // The part worth ending is the Entra session. Without it "sign out" leaves the
    // user one click from being signed back in with no credentials, which looks like
    // authentication and is not.
    public static class SamlLogout
    {
        // GET /saml/{company}/logout-initiate?return=https://test.example.com/
        public static IResult Initiate(
            HttpContext context,
            Saml2Configuration config,
            AudienceRegistry audiences)
        {
            var returnUrl = context.Request.Query["return"].ToString();
            var audience = audiences.ResolveByReturnUrl(returnUrl);

            // Same allowlist as sign-in. A logout redirect is a smaller prize than a
            // ticket, but it is still an open redirect if anything is accepted here.
            if (!string.IsNullOrWhiteSpace(returnUrl) && audience is null)
                return Results.Problem(
                    title: "The return URL is not allowed.",
                    statusCode: StatusCodes.Status400BadRequest);

            if (config.SingleLogoutDestination is null)
                return Results.Redirect(returnUrl is { Length: > 0 } ? returnUrl : "/");

            var nameId = context.Request.Query["nameId"].ToString();
            var binding = new Saml2RedirectBinding { RelayState = returnUrl };
            var logoutRequest = new Saml2LogoutRequest(config)
            {
                NameId = new Saml2NameIdentifier(
                    string.IsNullOrWhiteSpace(nameId) ? "unknown" : nameId,
                    new Uri(NameIdentifierFormats.Unspecified.OriginalString)),
            };

            binding.Bind(logoutRequest);
            return Results.Redirect(binding.RedirectLocation.OriginalString);
        }

        // GET or POST /saml/{company}/logout-complete
        public static IResult Complete(
            HttpContext context,
            Saml2Configuration config,
            AudienceRegistry audiences,
            ILogger logger)
        {
            string? relayState = null;

            try
            {
                var binding = new Saml2RedirectBinding();
                var response = new Saml2LogoutResponse(config);
                binding.Unbind(context.Request.ToGenericHttpRequest(), response);
                relayState = binding.RelayState;

                if (response.Status != Saml2StatusCodes.Success)
                    logger.LogWarning("SAML logout returned status {Status}.", response.Status);
            }
            catch (Exception ex)
            {
                // A logout that fails to parse is still a logout. The environment has
                // already cleared its cookie by this point, so the user is signed out
                // where it counts and the worst case is a surviving IdP session. A
                // warning, not an error: anyone can request this URL with nothing on it,
                // and an error is a Bump report that emails someone.
                logger.LogWarning(ex, "SAML logout response could not be read.");
            }

            // Re-validated on the way out. RelayState made a round trip through the
            // IdP, so it is caller-influenced by the time it comes back.
            var audience = audiences.ResolveByReturnUrl(relayState);
            return Results.Redirect(audience is null ? "/" : relayState!);
        }
    }
}
