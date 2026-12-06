using System.Collections.Concurrent;

using Bump.Sdk;

using ITfoxtec.Identity.Saml2;

using Serilog;
using Serilog.Extensions.Logging;

using Sso.Api;
using Sso.Api.Audiences;
using Sso.Api.Tickets;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile(
    Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
    optional: false, reloadOnChange: true);
builder.Configuration.AddJsonFile(
    Path.Combine(AppContext.BaseDirectory, "appsettings.work.json"),
    optional: true, reloadOnChange: true);

// A deployed broker's own values, secrets included, are written into appsettings.json
// by Octopus at deploy time, from the variables of that broker's Octopus project. The
// committed file declares every key with an empty value, because Octopus fills keys
// and does not add them. The lists that differ between deployments, the audiences and
// the pinned identities, are numbered slots, so the committed file names none of a
// deployment's environments or companies.

// CreateBuilder reads environment variables before the files above, which would let
// an empty placeholder in appsettings.json override a value a deployment set in its
// environment. Adding them again here puts the environment last, so it wins.
builder.Configuration.AddEnvironmentVariables();

// The file sink is configured rather than coded, at Serilog:WriteTo, so each
// deployment gives its own path: tmp/logs/sso/ locally, and a folder outside the
// install folder on a server, where logs survive a redeploy and have their own
// retention.
//
// It matters more here than in most services. Under IIS in-process hosting
// stdout is discarded unless stdoutLogEnabled is set, so without a file sink this
// process would produce no readable trace at all, and every sign-in through the
// broker depends on it.
//
// Providers registered on builder.Logging - Bump's, below - hear from Serilog only
// through this collection. A bare UseSerilog() installs a logger factory that never
// calls them, so a registered Bump provider would sit there receiving nothing.
var loggerProviders = new LoggerProviderCollection();

var logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.Providers(loggerProviders)
    .CreateLogger();

// Passed explicitly rather than left to the static Log.Logger, which the next host
// in the same process replaces. The tests boot several.
Log.Logger = logger;
builder.Host.UseSerilog(logger, providers: loggerProviders);

// The framework's default providers would now hear every event too: a second copy
// on the console, and warnings in the Windows event log under IIS. Serilog already
// writes everywhere this app logs to, so the only provider kept is Bump's.
builder.Logging.ClearProviders();

var logPath = builder.Configuration["Serilog:WriteTo:0:Args:path"];

// A relative path resolves against the working directory, which under IIS is not
// where anyone looks. A deployment's settings give an absolute one, so a relative
// path here means those settings did not reach the broker - worth saying at startup
// rather than leaving someone to wonder where the log went.
if (!string.IsNullOrWhiteSpace(logPath) && !Path.IsPathRooted(logPath))
{
    Log.Warning(
        "Serilog file path {LogPath} is relative, so logs land under the application directory. "
        + "A deployment should give an absolute path in its settings.", logPath);
}

// Configuration, validated at startup rather than on the first sign-in. A SAML
// misconfiguration that surfaces lazily surfaces on the login path, which is the
// worst place to discover it and the hardest to reproduce afterwards.

var environmentLabel = builder.Configuration["Release:Environment"];
if (string.IsNullOrWhiteSpace(environmentLabel))
    throw new InvalidOperationException(
        "Release:Environment is not configured. It labels this deployment in the health response.");

// Bump exception reporting. Each deployment's settings give the Bump address, key and
// app handle. Any Error or Critical log that carries an exception becomes a problem
// report, and Bump emails each new one.
//
// Rejected assertions, failed redemptions and allowlist refusals are logged as
// warnings and stay out of it. Anyone can provoke them with a request, so reporting
// them would let a stranger fill the inbox.
var bumpOptions = builder.Configuration.GetSection("Bump").Get<BumpOptions>() ?? new BumpOptions();

// Bump:Environment is committed empty so the label is defined once, at
// Release:Environment. The key has to be present for that to work: when it is
// absent, binding keeps the SDK's own default of "live".
if (string.IsNullOrWhiteSpace(bumpOptions.Environment))
    bumpOptions.Environment = environmentLabel;

// The SDK no-ops on a missing endpoint rather than throwing, so without this a
// deployment whose settings left the Bump address out would boot green and report
// nothing. Turning reporting off is a deliberate Bump:Enabled=false.
if (bumpOptions.Enabled)
{
    if (string.IsNullOrWhiteSpace(bumpOptions.Api.Hosting.BaseUrl))
        throw new InvalidOperationException(
            "Bump:Enabled is true but Bump:Api:Hosting:BaseUrl is empty. Set the Bump address "
            + "in this deployment's settings, or set Bump:Enabled to false.");

    if (string.IsNullOrWhiteSpace(bumpOptions.Api.Hosting.ClientSecret))
        throw new InvalidOperationException(
            "Bump:Enabled is true but Bump:Api:Hosting:ClientSecret is empty. Reports would be "
            + "rejected with 401. Set the key, or set Bump:Enabled to false.");

    if (string.IsNullOrWhiteSpace(bumpOptions.AppHandle))
        throw new InvalidOperationException(
            "Bump:Enabled is true but Bump:AppHandle is empty. Reports would be rejected "
            + "with 422. Set the handle registered in Bump, or set Bump:Enabled to false.");
}

builder.Logging.AddBump(bumpOptions);

// Required by the parameterless UseExceptionHandler below, which writes its 500 as
// problem details.
builder.Services.AddProblemDetails();

// Fixed, and the entire point of the service: one identity per company for every
// environment, independent of where any of them is deployed. Each deployment of the
// broker has its own, so the committed values are empty and the deployment gives them.
var identities = ServiceProviderIdentities.FromConfiguration(builder.Configuration);

// Where each company's federation metadata is. A broker serves exactly the companies
// whose files it finds there, so no package carries any: each deployment keeps the
// files for its own companies beside its settings, and the path is its to give.
var idpMetadataPathTemplate = builder.Configuration["Sso:Saml:IdentityProviderMetadataPathTemplate"];
if (string.IsNullOrWhiteSpace(idpMetadataPathTemplate))
    throw new InvalidOperationException(
        "Sso:Saml:IdentityProviderMetadataPathTemplate is not configured. It is where each "
        + "company's federation metadata is, for example C:\\sso\\idp\\{company}\\idp-metadata.xml.");

if (!idpMetadataPathTemplate.Contains("{company}", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException(
        "Sso:Saml:IdentityProviderMetadataPathTemplate must contain the {company} placeholder. "
        + "Without it every company would be checked against one identity provider's metadata.");

var ticketLifetime = TimeSpan.FromSeconds(
    builder.Configuration.GetValue("Sso:Tickets:LifetimeSeconds", 60));

// Long enough for a redirect and a back-channel call, short enough that a ticket
// found in a proxy log later is worthless. The design records 30 to 60 seconds.
if (ticketLifetime <= TimeSpan.Zero || ticketLifetime > TimeSpan.FromMinutes(5))
    throw new InvalidOperationException(
        "Sso:Tickets:LifetimeSeconds must be between 1 and 300. A ticket is a bearer credential "
        + "in a query string; a long lifetime is the one thing that makes it dangerous.");

var audiences = AudienceRegistry.FromConfiguration(builder.Configuration);

// Where a sign-in with no ?return= goes. A company can publish the bare
// https://<broker>/saml/<company>/login across its enterprise, as a bookmark or an
// intranet link, so the broker cannot require a parameter that link will never
// carry. A sign-in button in an application always sends one and is unaffected.
//
// Configured rather than inferred. A broker can serve several audiences, and guessing
// between them would silently land production users in the wrong environment.
// Empty keeps the previous behaviour, which is to refuse the request.
var defaultReturnUrl = builder.Configuration["Sso:DefaultReturnUrl"];

// Checked at startup because the alternative place to find out is an enterprise-wide
// link answering 400. A default that no audience claims is a deploy-time mistake,
// and it should stop the deploy rather than wait for a user to find it.
if (!string.IsNullOrWhiteSpace(defaultReturnUrl) && audiences.ResolveByReturnUrl(defaultReturnUrl) is null)
    throw new InvalidOperationException(
        $"Sso:DefaultReturnUrl ('{defaultReturnUrl}') does not sit under any configured "
        + "Sso:Audiences ReturnUrlPrefix. It is subject to the same allowlist as a return URL "
        + "supplied by a caller, so an unlisted default would be refused on every sign-in that relied on it.");

builder.Services.AddSingleton(audiences);
builder.Services.AddSingleton(new TicketStore(ticketLifetime));

// The pending request only spans the trip to Entra and back, but that includes the
// user typing a password and answering an MFA prompt, so it gets minutes rather
// than the ticket's seconds.
builder.Services.AddSingleton(new PendingRequestStore(TimeSpan.FromMinutes(10)));

var app = builder.Build();

var samlConfigCache = new ConcurrentDictionary<string, Saml2Configuration>(StringComparer.OrdinalIgnoreCase);

string MetadataPath(string company) => Path.Combine(
    app.Environment.ContentRootPath, CompanyTemplate.Apply(idpMetadataPathTemplate, company));

// A company is SAML-capable when its IdP metadata is on disk. An application can
// know a company that signs in with a password until its metadata arrives, so absent
// metadata is an expected state answered with 404, not an unhandled exception.
bool SamlConfigured(string company) =>
    !string.IsNullOrWhiteSpace(company)
    && company.All(c => char.IsLetterOrDigit(c) || c == '-')
    && File.Exists(MetadataPath(company));

Saml2Configuration GetSamlConfig(string company) => samlConfigCache.GetOrAdd(company, t =>
    SamlConfig.CreateConfiguration(app.Environment, identities.For(t), CompanyTemplate.Apply(idpMetadataPathTemplate, t)));

IResult? SamlUnavailable(string company) => SamlConfigured(company)
    ? null
    : Results.Problem(
        title: "SAML is not configured for this company.",
        statusCode: StatusCodes.Status404NotFound);

app.UseSerilogRequestLogging();

// Inside request logging on purpose. An unhandled exception is logged once, here,
// and that log is the Bump report. Placed outside, the exception would also reach
// request logging and every fault would be reported twice.
app.UseExceptionHandler();

// These four paths are an external contract: they are what is registered in each
// customer's Entra application. Never restructure them.
var saml = app.MapGroup("/saml");

saml.MapGet("/{company}/login", (HttpContext context, string company) =>
    SamlUnavailable(company)
    ?? SamlLogin.Handle(
        context, GetSamlConfig(company), company, defaultReturnUrl,
        app.Services.GetRequiredService<AudienceRegistry>(),
        app.Services.GetRequiredService<PendingRequestStore>()));

saml.MapPost("/{company}/acs", (HttpContext context, string company, ILoggerFactory loggers) =>
    SamlUnavailable(company)
    ?? SamlAcs.Handle(
        context, GetSamlConfig(company), company,
        app.Services.GetRequiredService<PendingRequestStore>(),
        app.Services.GetRequiredService<TicketStore>(),
        loggers.CreateLogger("Sso.Api.Acs")));

saml.MapGet("/{company}/logout-initiate", (HttpContext context, string company) =>
    SamlUnavailable(company)
    ?? SamlLogout.Initiate(
        context, GetSamlConfig(company),
        app.Services.GetRequiredService<AudienceRegistry>()));

saml.MapMethods("/{company}/logout-complete", ["GET", "POST"], (HttpContext context, string company, ILoggerFactory loggers) =>
    SamlUnavailable(company)
    ?? SamlLogout.Complete(
        context, GetSamlConfig(company),
        app.Services.GetRequiredService<AudienceRegistry>(),
        loggers.CreateLogger("Sso.Api.Logout")));

// Back-channel redemption. The only endpoint that returns an identity, and the only
// one that requires a credential: the environment authenticates with the client
// secret it was issued, and may redeem only tickets addressed to itself.
app.MapPost("/tickets/redeem", (
    HttpContext context,
    TicketRedemptionRequest body,
    AudienceRegistry registry,
    TicketStore tickets,
    ILoggerFactory loggers) =>
{
    var logger = loggers.CreateLogger("Sso.Api.Redeem");

    var audienceKey = context.Request.Headers["X-Audience"].ToString();
    var presentedSecret = context.Request.Headers["X-Api-Key"].ToString();

    var audience = registry.Find(audienceKey);

    // One answer for an unknown environment and for a wrong key. Distinguishing
    // them would confirm which environment names exist.
    if (audience is null || !SecretComparer.Matches(presentedSecret, audience.ClientSecret))
    {
        logger.LogWarning("Ticket redemption rejected for audience {Audience}.", audienceKey);
        return Results.Problem(title: "Unauthorized.", statusCode: StatusCodes.Status401Unauthorized);
    }

    var result = tickets.Redeem(body.Ticket, audience.Key);
    if (!result.Succeeded)
    {
        // Logged with the reason, answered without it. A caller probing handles
        // learns nothing from "expired" versus "not found".
        logger.LogWarning(
            "Ticket redemption failed for {Audience}: {Failure}.", audience.Key, result.Failure);
        return Results.Problem(
            title: "The ticket is not valid.",
            statusCode: StatusCodes.Status400BadRequest);
    }

    var ticket = result.Ticket!;
    logger.LogInformation("Redeemed ticket for {Company} by {Audience}.", ticket.Company, ticket.Audience);

    return Results.Ok(new
    {
        company = ticket.Company,
        // Emitted through the tenant -> company rename so an environment a deploy behind, still
        // reading "tenant", can redeem. Retire once every environment reads "company".
        tenant = ticket.Company,
        user = ticket.User,
        issuedAt = ticket.IssuedAt.ToString("O"),
    });
});

// Anonymous, so it answers nothing a stranger could use. The audience handles and
// the log path stay out: /tickets/redeem gives one answer for an unknown audience
// and a wrong key so as not to confirm which handles exist, and listing them here
// would undo that.
app.MapGet("/diagnostic/health", (TicketStore tickets, PendingRequestStore pending) => Results.Ok(new
{
    status = "online",
    environment = environmentLabel,
    version = typeof(SamlUser).Assembly.GetName().Version?.ToString(),
    ticketsOutstanding = tickets.Count,
    signInsInFlight = pending.Count,
}));

try
{
    app.Run();
}
catch (Exception ex)
{
    // A host that fails to start, or stops, has no request pipeline left to log
    // through, so the report is sent directly. Rethrown so the process still exits
    // non-zero and IIS shows the failure.
    Log.Fatal(ex, "Broker terminated unexpectedly.");
    using var reporter = new ExceptionReporter(bumpOptions);
    await reporter.CaptureAsync(ex);
    throw;
}
finally
{
    Log.CloseAndFlush();
}

// The ticket handle arrives in a JSON body rather than a query string so it stays
// out of the access log of whatever sits in front of this.
public record TicketRedemptionRequest(string Ticket);

// Named so the test project can drive the app through WebApplicationFactory.
public partial class Program;
