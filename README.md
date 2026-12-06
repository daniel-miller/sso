# sso

When a company signs its people in to your application with SAML, its Azure administrator
registers one enterprise application in Entra, with an Identifier and a Reply URL. If that
identity followed the deployment, every new environment would need a second registration, and
that is an edit inside the customer's tenant, not yours. A new test environment then cannot sign
anyone in until someone in the customer's IT department gets to it.

This repo is a SAML broker that removes the problem. It runs at a fixed address, such as
`https://sso.example.com/saml/contoso`, completes SAML with the company's identity provider,
and hands the person back to whichever application environment sent them, with a short-lived
ticket. The company registers the broker once, and an environment can come and go without
anyone touching Entra.

## How a sign-in works

1. The application sends the browser to `/saml/{company}/login?return=<url>`, naming the
   address it wants the person back at.
2. The broker checks that address against its audiences (the allowlist), remembers it, and
   redirects to the company's identity provider. The SAML RelayState carries only a 22
   character handle, never the address itself.
3. The identity provider posts an assertion to `/saml/{company}/acs`. The broker validates it,
   issues a ticket, and redirects to the remembered address with `?ticket=<handle>`.
4. The application calls `POST /tickets/redeem` with the ticket in the body and its own
   `X-Audience` and `X-Api-Key` headers. The broker answers with the company and the user's
   name identifier, email, names and roles, once.
5. The application mints its own session cookie. The broker sets no cookie and keeps no session.

## Endpoints

The four `/saml` paths are an external contract: they are what each company registers in its
Entra application. Do not restructure them.

| Route | Purpose |
|---|---|
| `GET /saml/{company}/login` | Starts a sign-in. `?return=` is optional only when `Sso:DefaultReturnUrl` is set |
| `POST /saml/{company}/acs` | Receives the assertion and issues a ticket |
| `GET /saml/{company}/logout-initiate` | Ends the identity provider's session |
| `GET` or `POST /saml/{company}/logout-complete` | Returns from the identity provider after logout |
| `POST /tickets/redeem` | Exchanges a ticket for an identity. Needs `X-Audience` and `X-Api-Key` |
| `GET /diagnostic/health` | Version, environment, tickets outstanding and sign-ins in flight. Anonymous, so it names no audience and no path |

A broker serves the companies whose federation metadata it finds on disk, one file per company.
No package and no commit carries any. A company whose file is missing answers 404, so a broker
can be deployed before its first company's file arrives, and two brokers built from the same
package can serve different companies.

## Settings

`config/appsettings.json` declares every key with an empty value, and each deployment fills the
ones it uses. A blank audience is skipped, and the broker refuses to start while a required
value is missing.

| Key | Meaning |
|---|---|
| `Release:Environment` | The label in the health response, and Bump's environment |
| `Sso:Saml:ServiceProviderUrlTemplate` | The SAML issuer, such as `https://sso.example.com/saml/{company}`. It must be `https://<host>/saml/{company}` and match the Identifier in each company's Entra application exactly |
| `Sso:Saml:ServiceProviderUrls:<n>:Company` and `:Url` | A company's own identity, when its Entra application holds an earlier one, such as `https://old-sso.example.com/saml/contoso`. A slot with no `Url` is skipped |
| `Sso:Saml:IdentityProviderMetadataPathTemplate` | Where each company's federation metadata is, such as `C:\sso\idp\{company}\idp-metadata.xml`. A company without metadata answers 404 |
| `Sso:Tickets:LifetimeSeconds` | 1 to 300; 60 by default |
| `Sso:DefaultReturnUrl` | Where a sign-in with no `?return=` goes. It must sit under an audience |
| `Sso:Audiences:<n>:Handle` | The audience's name, which its environment presents as `X-Audience`. Letters, digits and hyphens |
| `Sso:Audiences:<n>:ReturnUrlPrefix` | The allowlist entry: an absolute https URL that every return address must sit under |
| `Sso:Audiences:<n>:ClientSecret` | What the environment presents as `X-Api-Key` to redeem |
| `Bump:*` | Problem reports to [Bump](https://github.com/daniel-miller/bump). `Bump:AppHandle` names the app; `Bump:Enabled` false turns reporting off |
| `Serilog:WriteTo:0:Args:path` | The log file. A deployment gives an absolute path |

### Why the audiences are numbered slots

You'd expect the audiences to be keyed by handle, as `Sso:Audiences:test:ReturnUrlPrefix`. But a
deployment tool such as Octopus fills keys but does not add them, so every key a deployment uses has to be in the committed file, and keyed by name that file
would list every deployment's environments and companies.

So the audiences and the pinned identities are lists. The committed file holds six audience
slots and two pin slots, and a slot without a prefix and a secret, or without a `Url`, is
skipped. A half-filled slot stops the broker at startup, because a prefix without a secret is an
allowlist entry that anyone could redeem against. A deployment that needs more slots can add them
in its own settings, through environment variables or a work file, or in the committed file if
its tool cannot add keys.

The application that redeems tickets holds three of these values too: the audience handle, its
`ReturnUrlPrefix` and its `ClientSecret` must match on both sides, and the application's broker
address must be the broker's host. A mismatch fails at sign-in, not at deploy, so set them
together.

## Running locally

Bump.Sdk is referenced by relative path, so clone
[daniel-miller/bump](https://github.com/daniel-miller/bump) beside this repo, with `bump` and
`sso` in the same parent folder. Then give the broker a work file, which is gitignored:

```powershell
@'
{
  "Release": { "Environment": "work" },
  "Bump": { "Enabled": false },
  "Sso": {
    "Saml": {
      "ServiceProviderUrlTemplate": "https://sso.example.com/saml/{company}",
      "IdentityProviderMetadataPathTemplate": "tmp/idp/{company}/idp-metadata.xml"
    },
    "Audiences": [
      {
        "Handle": "test",
        "ReturnUrlPrefix": "https://test.example.com/api/auth/ticket",
        "ClientSecret": "local"
      }
    ]
  }
}
'@ | Set-Content config\appsettings.work.json

dotnet run --project src\Sso.Api --urls http://localhost:5090
Invoke-RestMethod http://localhost:5090/diagnostic/health
```

Under `dotnet run`, relative paths resolve against `src\Sso.Api`, so the logs go to
`src\Sso.Api\tmp\logs\sso`. A company signs in locally only when its metadata is at
`src\Sso.Api\tmp\idp\<company>\idp-metadata.xml`; any other company answers 404.

A local broker can start a sign-in but never finish one: Entra posts the assertion to the
registered Reply URL, which is a deployed broker. The tests cover the rest with an identity
provider of their own:

```powershell
dotnet test sso.sln
```

## Building and deploying

In PowerShell:

```powershell
.\build\build.ps1 -Version 0.2.0                      # build dist\Sso.Api.0.2.0.zip
.\build\build.ps1 -Version 0.2.0 -Octopus production  # ...and deploy it
```

Without `-Version`, the script asks the Bump server at `-BumpUrl` for the next version, with the
key in `bump-api-key.txt` under `-SecretsPath`. Both defaults are placeholders, so set your own
once in your PowerShell profile:

```powershell
$PSDefaultParameterValues['build.ps1:BumpUrl'] = 'https://<your Bump server>'
$PSDefaultParameterValues['build.ps1:SecretsPath'] = '<the folder that holds your keys>'
```

It then:

1. **Tests.** A release is built from code whose tests pass.
2. **Publishes self-contained.** The package carries its own .NET runtime, so no server's
   installed runtime matters. The script refuses a package whose runtime, or whose copy of
   `System.Security.Cryptography.Xml` or `.Pkcs`, is older than 10.0.13, which fixed the latest
   advisories against the libraries that check SAML signatures.
3. **Deploys.** It uploads `dist\Sso.Api.<version>.zip` to Octopus, creates the release, deploys
   it to the deployment's tenant and environment, and waits for the deployment.
4. **Checks the broker.** It reads `/diagnostic/health` until the broker reports the new
   version. Octopus reports success when the files are in place; only the broker can say it
   started on its settings.

The deployments are not in this repo. `-Octopus` names an entry in the file `-DeploymentsPath`
gives, and `build\deployments.example.psd1` shows its shape: the Octopus space, project,
environment and tenant, the files that hold the Octopus address and API key, and where the
broker answers. A version whose zip is already in `dist\` is deployed as it is, not rebuilt, so
every broker runs the same bytes. Without `-Octopus`, the script builds and stops.

**Change a setting** in the project's variables, then deploy the running version again with
`-Version`. Octopus keeps the variables each release was created with, so the script deploys a
release that already exists with its variables refreshed.

**Patch the runtime** by deploying a new version. A self-contained broker gets nothing from
Windows Update: when Microsoft ships a .NET 10 security fix, install the new SDK, build, and
deploy. If the fix is to `System.Security.Cryptography.Xml` or `.Pkcs`, raise `$RuntimeFloor` in
`build\build.ps1` in the same change.

**Replace a company's metadata** when its signing certificate rolls over. Download the new
federation metadata from the company's Entra application, put it in place of the old file, and
recycle the site's application pool, because the broker reads each company's metadata once per
process.

### Hosting under IIS

The Octopus project needs one **Deploy to IIS** step, with **Structured configuration
variables** on and targeting `appsettings.json`. Without it nothing is substituted, and the
broker refuses to start on the empty committed values.

- **Application pool.** **No Managed Code**, as any ASP.NET Core pool, with one worker process,
  because tickets live in the process.
- **Authentication.** Anonymous on, Windows off, set by the step on the site. The package
  carries no `web.config` of its own, only the one the SDK writes. IIS locks both
  authentication sections by default, so a `web.config` that sets them is refused whole with
  HTTP 500.19.
- **Metadata and logs.** Outside the install folder, at the paths the settings give, because
  Octopus installs each version into a folder of its own. Make the metadata folder readable by
  administrators, SYSTEM and the site's application pool only.

## Decisions

These shaped the broker, and still hold.

- **A ticket, not a shared cookie.** A cookie on a shared parent domain would make every
  environment validate the broker's token, so a session minted for test would be valid on live
  by construction. With a ticket, each environment signs its own sessions with its own secret,
  under its own cookie name, and a person can hold a test session and a live session at once.
- **Tickets are single use, short-lived and bound to an audience.** A redeemed ticket is dead,
  60 seconds is enough for a redirect and a back-channel call, and a ticket issued for one
  audience cannot be redeemed by another.
- **One instance, in memory.** Tickets and sign-ins in flight live in the process, so the
  broker needs no database. A second instance behind a load balancer would issue a ticket in
  one process and be asked to redeem it in the other, and sign-in would fail intermittently.
- **Logout is scoped.** The broker ends the identity provider's session, and each environment
  clears its own cookie. Signing out of test does not sign you out of live.
- **No user directory.** The broker vouches for an identity and stops there. Membership and
  authorization stay in each application.
- **One broker per set of companies.** A broker lets every company it serves sign in to every
  audience it has. To keep one company's people out of another's applications, give them
  separate brokers, each with only its own companies' metadata.
- **All or nothing.** If the broker is down, SSO is down for every audience it serves. No
  fallback is built for that; password sign-in, where an application has it, does not involve
  the broker.

## Reporting a vulnerability

Report it privately through the repo's **Security** tab, not as an issue. The broker guards live
sign-ins, and a public issue would describe the hole before it is closed.

## Licence

MIT. See `LICENSE`.
