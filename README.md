# sso

When people at a company sign in to your application with SAML, the company's administrator
registers your application as an enterprise application in Entra, the company's identity
provider. The registration holds two addresses for your application: an Identifier, which Entra
uses to recognize it, and a Reply URL, where Entra sends each person after they sign in.

Each environment of your application, such as test and live, runs at its own address. If the
company registered those addresses directly, each environment would need its own entry in the
company's Entra, and every new environment would mean another change there. That change happens
in the company's own Entra tenant, not in yours, so only the company's administrator can make
it. Until they do, nobody can sign in to the new environment.

This repo is a SAML broker that removes the problem. The company registers the broker once, at a
fixed address such as `https://sso.example.com/saml/contoso`. Each environment sends people to
the broker to sign in, and the broker returns them with a short-lived ticket, which the
environment exchanges for the person's identity. Environments can then come and go without any
change in Entra.

## How a sign-in works

Each environment of your application that uses the broker is an *audience* in the broker's
settings, with a handle, a return address prefix and a client secret. In this example, a person
at Contoso signs in to your test environment. The broker answers at `https://sso.example.com`,
and the test environment is the audience `test`, with the prefix
`https://test.example.com/api/auth/`.

1. **The environment sends the browser to the broker.** The person clicks **Sign in** in the
   test environment, which sends their browser to the broker's login address for Contoso:

   ```
   https://sso.example.com/saml/contoso/login?return=https://test.example.com/api/auth/ticket
   ```

   `contoso` is the company's handle, the name the broker files its metadata under. `return` is
   the address in the test environment that the person should come back to. It is shown
   unencoded here; the environment URL-encodes it.

2. **The broker checks the return address.** The address sits under the `test` audience's
   prefix: it has the same scheme, host and port, and a path at or below the prefix's path. An
   address under no audience's prefix is refused with 400 and never reaches Entra.

   The broker then remembers the return address for up to 10 minutes, long enough for a
   password and an MFA prompt, and sends the browser to Contoso's Entra sign-in page. The SAML
   request carries only a random 22-character key for the address, in its RelayState field.
   SAML caps RelayState at 80 bytes, and an address the broker keeps to itself cannot be
   changed on its way through Entra.

3. **The person signs in at Contoso.** This is the Microsoft sign-in page they use for Outlook
   and Teams, with their password and MFA. The broker never sees the password.

4. **Entra vouches for the person.** Entra returns the browser to the broker with a signed
   assertion, which is SAML's statement of who the person is, as a form posted to the broker's
   assertion consumer service:

   ```
   POST https://sso.example.com/saml/contoso/acs
   ```

   The broker validates the assertion, including its signature against the certificate in
   Contoso's metadata. An assertion that Contoso's Entra did not sign is refused here.

5. **The broker hands back a ticket.** It redirects the browser to the remembered address, with
   a ticket added:

   ```
   https://test.example.com/api/auth/ticket?ticket=k7Rm2xQp9VbLw4TzN8cYhJ3fGs6DaE1uWo5PiK0tXqM
   ```

   A ticket is a random 43-character value that stands for the person's identity. It can be
   redeemed once, only by the `test` audience, and only for 60 seconds by default.

6. **The environment trades the ticket for an identity.** The test environment's server, not
   the browser, redeems the ticket with the audience's handle and client secret:

   ```http
   POST https://sso.example.com/tickets/redeem
   X-Audience: test
   X-Api-Key: <the test audience's ClientSecret>
   Content-Type: application/json

   { "ticket": "k7Rm2xQp9VbLw4TzN8cYhJ3fGs6DaE1uWo5PiK0tXqM" }
   ```

   The broker answers with the company and the person's identity:

   ```json
   {
     "company": "contoso",
     "user": {
       "nameId": "pat.worker@contoso.example",
       "email": "pat.worker@contoso.example",
       "firstName": "Pat",
       "lastName": "Worker",
       "displayName": "Pat Worker",
       "roles": ["operator"]
     },
     "issuedAt": "2026-12-07T14:32:05.1234567+00:00"
   }
   ```

   When Entra sends no email claim, `email` repeats `nameId`. Redeeming the same ticket again
   fails with 400, as does redeeming an expired ticket or one issued to another audience. A
   wrong `X-Audience` or `X-Api-Key` fails with 401.

7. **The environment decides.** The test environment checks the person against its own records
   for Contoso, and if they belong, starts a session for them under its own cookie. The broker
   sets no cookie and keeps no session, so its part in the sign-in ends at step 6.

## How a sign-out works

Signing out ends two sessions: the environment's own, and the person's Entra session. Without
the second, the next sign-in would go straight through Entra without asking for a password.
Continuing the example above:

1. **The environment clears its own session.** The person clicks **Sign out** in the test
   environment. The environment clears its own session cookie, then sends the browser to the
   broker:

   ```
   https://sso.example.com/saml/contoso/logout-initiate?return=https://test.example.com/api/auth/signed-out&nameId=pat.worker@contoso.example
   ```

   `nameId` is the value the environment got when it redeemed the ticket. `return` is where the
   person ends up, and it must sit under the audience's prefix, as at sign-in. The broker
   refuses any other address with 400.

2. **The broker sends the browser to Entra.** It goes to Contoso's Entra sign-out page with a
   SAML logout request for that `nameId`. If Contoso's metadata names no sign-out page, the
   broker skips Entra and sends the browser straight to the return address.

3. **Entra ends its session and returns the browser.** Entra sends the browser to the Logout
   URL in Contoso's Entra application, so this step reaches the broker only when Contoso has
   registered the broker's `logout-complete` address there:

   ```
   https://sso.example.com/saml/contoso/logout-complete
   ```

   The broker checks the return address against its audiences again, since the address went
   through Entra and back, and sends the browser there.

A session the person holds in another environment, such as live, stays open until that
environment clears it.

## Endpoints

| Route | Purpose |
|---|---|
| `GET /saml/{company}/login` | Starts a sign-in. `?return=` is the address to come back to, and is optional only when `Sso:DefaultReturnUrl` is set |
| `POST /saml/{company}/acs` | Receives the assertion from Entra and issues a ticket |
| `GET /saml/{company}/logout-initiate` | Starts a sign-out. Takes `?return=` and `?nameId=` |
| `GET` or `POST /saml/{company}/logout-complete` | Where Entra sends the browser after a sign-out. Forwards it to the return address |
| `POST /tickets/redeem` | Exchanges a ticket for an identity. Needs `X-Audience` and `X-Api-Key` |
| `GET /diagnostic/health` | Version, environment, tickets outstanding and sign-ins in flight. Needs no credential, so it lists no audiences and no log path |

The four `/saml` paths are an external contract, so do not restructure them. A company registers
the broker by adding an application in its Entra, with the broker's `/saml/{company}` address
as the Identifier and `/saml/{company}/acs` as the Reply URL. For sign-out to come back to the
broker, it also registers `/saml/{company}/logout-complete` as the Logout URL. Applications, and
any links a company publishes, point at `/saml/{company}/login`.

## Companies

A broker serves each company whose federation metadata it finds on disk. Federation metadata is
an XML file from the company's Entra application, with its sign-in and sign-out addresses and
the certificate that signs its assertions. Each company has one file, at the path
`Sso:Saml:IdentityProviderMetadataPathTemplate` gives.

The files are in neither this repo nor the build package; each server holds its own. For a
company with no file, the broker answers 404. So a broker can be deployed before its first
company's file arrives, and two brokers built from the same package can serve different
companies.

## Settings

`config/appsettings.json` declares every key with an empty value. Each deployment, meaning one
installed broker, fills in the values it uses, usually through Octopus at deploy time. The
broker refuses to start while a required value is missing.

| Key | Meaning |
|---|---|
| `Release:Environment` | The broker's environment name, such as `production`, shown in the health response and in Bump's problem reports |
| `Sso:Saml:ServiceProviderUrlTemplate` | The broker's address for each company, such as `https://sso.example.com/saml/{company}`, where `{company}` stands for the company's handle. Each company's Entra application holds this address as its Identifier, and the address plus `/acs` as its Reply URL. It must be `https://<host>/saml/{company}`, and match the Identifier exactly |
| `Sso:Saml:ServiceProviderUrls:<n>:Company` and `:Url` | A pinned identity: a different address for one company whose Entra application was registered under an older host name, such as `https://old-sso.example.com/saml/contoso`. The broker must also answer on that host. A slot with no `Url` is skipped |
| `Sso:Saml:IdentityProviderMetadataPathTemplate` | The path to each company's federation metadata file, such as `C:\sso\idp\{company}\idp-metadata.xml` |
| `Sso:Tickets:LifetimeSeconds` | How long a ticket can be redeemed after it is issued: 1 to 300 seconds, 60 by default |
| `Sso:DefaultReturnUrl` | Where a sign-in with no `?return=` goes. A company can publish the bare login address as a bookmark or an intranet link, and that link carries no `?return=`. It must sit under an audience's `ReturnUrlPrefix` |
| `Sso:Audiences:<n>:Handle` | The audience's handle, such as `test`, which its environment sends as `X-Audience`. Letters, digits and hyphens |
| `Sso:Audiences:<n>:ReturnUrlPrefix` | The audience's allowlist entry, an absolute https URL. Every return address for the audience must sit under it |
| `Sso:Audiences:<n>:ClientSecret` | What the environment sends as `X-Api-Key` to redeem a ticket |
| `Bump:*` | Problem reports to [Bump](https://github.com/daniel-miller/bump), which collects the broker's errors and emails each new one. Setting `Bump:Enabled` to false turns off reporting. While it is true, `Bump:Api:Hosting:BaseUrl`, `Bump:Api:Hosting:ClientSecret` and `Bump:AppHandle` are required |
| `Serilog:WriteTo:0:Args:path` | The log file. A deployment gives an absolute path |

### Why the audiences are numbered slots

You'd expect the audiences to be keyed by handle, as `Sso:Audiences:test:ReturnUrlPrefix`. They
are not, because of how Octopus fills in settings. Its structured configuration replaces the
value of a key that is already in `appsettings.json`, but it cannot add a key, so every key a
deployment uses has to be in the committed file. Keyed by handle, that file would list every
deployment's environments, and the pinned identities would list every deployment's companies.

So the audiences and the pinned identities are numbered lists. The committed file holds six
audience slots and two pin slots. An audience slot with neither a prefix nor a secret is
skipped, and so is a pin slot without a `Url`. An audience slot with only one of the two stops
the broker at startup, because a prefix without a secret is an allowlist entry that anyone could
redeem against.

A deployment that needs more slots can add them in environment variables, such as
`Sso__Audiences__6__Handle`, in an `appsettings.work.json` beside `appsettings.json`, or in the
committed file if its tool cannot add keys.

### Settings each environment must match

Each environment of your application holds four values that must agree with the broker's:

- **Broker address.** The host it sends people to for sign-in and sign-out.
- **Audience handle.** What it sends as `X-Audience`, the audience's `Handle`.
- **Client secret.** What it sends as `X-Api-Key`, the audience's `ClientSecret`.
- **Return addresses.** Where tickets and signed-out people land, under the audience's
  `ReturnUrlPrefix`.

A mismatch shows up only when someone tries to sign in, not when you deploy, so change both
sides together.

## Running locally

Bump.Sdk is referenced by relative path, so clone
[daniel-miller/bump](https://github.com/daniel-miller/bump) beside this repo, with `bump` and
`sso` in the same parent folder. Then give the broker a work file,
`config\appsettings.work.json`, which is gitignored and overrides `config\appsettings.json` on
your machine.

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
        "ReturnUrlPrefix": "https://test.example.com/api/auth/",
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
`src\Sso.Api\tmp\logs\sso`, and the broker looks for each company's metadata at
`src\Sso.Api\tmp\idp\<company>\idp-metadata.xml`. It answers 404 for a company with no file
there.

A local broker can start a sign-in but never finish one. Entra sends the assertion to the Reply
URL in the company's Entra application, which is a deployed broker's address, not your machine.
The tests cover the rest with a stand-in identity provider,
`tests/Sso.Api.Tests/TestIdentityProvider.cs`, which signs its own assertions:

```powershell
dotnet test sso.sln
```

## Building and deploying

In PowerShell:

```powershell
.\build\build.ps1 -Version 0.2.0                      # build dist\Sso.Api.0.2.0.zip
.\build\build.ps1 -Version 0.2.0 -Octopus example     # ...and deploy it
```

Without `-Version`, the script asks the Bump server at `-BumpUrl` for the next version number,
using the key in `bump-api-key.txt` in the `-SecretsPath` folder. Both defaults are
placeholders, so set your own once in your PowerShell profile:

```powershell
$PSDefaultParameterValues['build.ps1:BumpUrl'] = 'https://<your Bump server>'
$PSDefaultParameterValues['build.ps1:SecretsPath'] = '<the folder that holds your keys>'
```

The script then:

1. **Runs the tests.** A release is built only from code whose tests pass.
2. **Publishes self-contained.** The package carries its own .NET runtime, so the version
   installed on a server does not matter, although IIS still needs the ASP.NET Core Module (see
   [Hosting under IIS](#hosting-under-iis)). The script refuses a package whose runtime, or
   whose copy of `System.Security.Cryptography.Xml` or `System.Security.Cryptography.Pkcs`, is
   older than 10.0.13. Those two libraries check SAML signatures, and 10.0.13 (2026-10-13)
   fixed five denial-of-service advisories against them, listed in `build\build.ps1`.
3. **Deploys.** It uploads `dist\Sso.Api.<version>.zip` to Octopus, creates the release, deploys
   it to the Octopus tenant and environment that the deployment's entry names, and waits for
   Octopus to finish.
4. **Checks the broker.** It reads `/diagnostic/health` for up to 3 minutes, until the broker
   reports the new version. Octopus reports success once the files are copied, even if the
   broker then refuses to start on a bad setting, so only the health response shows that the
   new version is running.

The list of brokers to deploy to is kept outside this repo, because it names servers and
Octopus projects. `-Octopus` names an entry in that file, and `-DeploymentsPath` says where the
file is: by default, `sso\deployments.psd1` in an `infra` repo cloned beside this one.
`build\deployments.example.psd1` shows an entry's shape, under the name `example`: the Octopus
space, project, environment and tenant, the files that hold the Octopus address and API key,
and the broker's health address.

A version whose zip is already in `dist\` is deployed as it is, not rebuilt, so every broker
runs the same bytes. Without `-Octopus`, the script builds and stops.

**Change a setting** in the Octopus project's variables, then deploy the running version again
with `-Version`. Octopus saves a copy of a project's variables when it creates a release, so
redeploying the release as it stands would use the old values. When the release already exists,
the script deploys it with `--update-variables`, which replaces that copy with the current
variables.

**Patch the runtime** by deploying a new version. Windows Update does not patch a runtime that
ships inside the package: when Microsoft ships a .NET 10 security fix, install the new SDK,
build, and deploy. If the fix is to `System.Security.Cryptography.Xml` or `.Pkcs`, raise
`$RuntimeFloor` in `build\build.ps1` in the same change.

**Replace a company's metadata** when its signing certificate rolls over. Download the new
federation metadata from the company's Entra application, put it in place of the old file, and
recycle the site's application pool. The broker reads a company's metadata the first time
someone from that company signs in after the process starts, and keeps it until the process
stops.

### Hosting under IIS

The Octopus project needs one **Deploy to IIS** step, with its **Structured configuration
variables** option on and targeting `appsettings.json`. Without that option Octopus fills in no
values, and the broker refuses to start on the empty committed ones.

- **ASP.NET Core Module.** IIS runs every ASP.NET Core app through this module, self-contained
  or not. Install it with the .NET Hosting Bundle; `OPT_NO_RUNTIME=1` skips the runtimes, which
  the broker carries itself.
- **Application pool.** **No Managed Code**, as for any ASP.NET Core site, and one worker
  process, because tickets live in the process.
- **Authentication.** Anonymous on and Windows off, set on the site by the Deploy to IIS step.
  The package carries no `web.config` of its own, only the one the SDK writes, because IIS locks
  both authentication sections by default and rejects a whole `web.config` that sets them, with
  HTTP 500.19.
- **Metadata and logs.** Outside the install folder, at the paths the settings give. Octopus
  installs each version into a folder of its own, so anything inside the install folder is left
  behind on the next deploy. Make the metadata folder readable by administrators, SYSTEM and the
  site's application pool only.

## Decisions

These shaped the broker, and still hold.

- **A ticket, not a shared cookie.** The alternative was a session cookie that the broker sets on
  a parent domain the environments share, such as `.example.com`, and that every environment
  trusts. Then a session started on test would also be valid on live, because both would trust
  the same cookie. With a ticket, each environment signs its own sessions with its own secret,
  under its own cookie name, and a person can hold a test session and a live session at once.
- **Tickets are single use, short-lived and bound to an audience.** A redeemed ticket is dead,
  60 seconds is enough for a redirect and a back-channel call, and a ticket issued for one
  audience cannot be redeemed by another.
- **One instance, in memory.** Tickets and sign-ins in flight live in the process, so the
  broker needs no database. A second instance behind a load balancer would issue a ticket in
  one process and be asked to redeem it in the other, and sign-in would fail intermittently.
- **Sign-out is scoped.** The broker ends the Entra session, and each environment clears its
  own cookie. Signing out of test does not end your session on live.
- **No user directory.** The broker vouches for an identity and stops there. Membership and
  authorization stay in each application.
- **One broker per set of companies.** A broker lets people from every company it serves get a
  ticket for every audience it serves. So that one company's people cannot reach another
  company's applications, serve the two from separate brokers, each holding only its own
  companies' metadata.
- **All or nothing.** If the broker is down, SSO is down for every audience it serves. No
  fallback is built for that; password sign-in, where an application has it, does not involve
  the broker.

## Reporting a vulnerability

Report it privately through the repo's **Security** tab, not as an issue. The broker guards live
sign-ins, and a public issue would describe the hole before it is closed.

## Licence

MIT. See `LICENSE`.
