# Builds a release of the broker and deploys it through Octopus.
#
#   .\build\build.ps1                          build dist\Sso.Api.<version>.zip and stop
#   .\build\build.ps1 -Octopus <deployment>    ...then deploy it to that deployment
#   .\build\build.ps1 -Version 0.2.0 -Octopus <deployment>
#                                              deploy a version already in dist\, as it is,
#                                              with the project's current variables
#
# Each deployment is one broker with its own Octopus project, and each project's variables
# hold that broker's settings and secrets. Octopus writes them into appsettings.json at
# deploy time, so the package carries none. Which Octopus, space, project, tenant and
# environment each deployment uses, and where its broker answers, is kept out of this repo,
# in the file -DeploymentsPath names. build\deployments.example.psd1 shows its shape.
#
# The package is self-contained: it carries its own .NET runtime, so no server's installed
# runtime matters, and the build refuses a runtime older than $RuntimeFloor.
[CmdletBinding()]
param(
    # The deployments to deploy to, by their names in the deployments file. Several may be
    # given. Leave it out to build the package and stop.
    [string[]] $Octopus,

    # The deployments file. It names the servers and Octopus projects the brokers run on,
    # so it lives outside this repo.
    [string] $DeploymentsPath = (Join-Path $PSScriptRoot '..\..\infra\sso\deployments.psd1'),

    # Give a version to build exactly that. Otherwise the next one is requested from Bump.
    # A version whose zip is already in dist\ is deployed as it is, without a rebuild, so
    # every broker can run the same bytes.
    [string] $Version,

    [ValidateSet('major', 'minor', 'patch')]
    [string] $BumpLevel = 'patch',
    [string] $AppHandle = 'sso',

    # The Bump server that hands out versions, and the folder that holds its key
    # (bump-api-key.txt) and each deployment's Octopus address and key. Both defaults are
    # placeholders: set your own once, in your profile, with $PSDefaultParameterValues.
    [string] $BumpUrl = 'https://bump.example.com',
    [string] $SecretsPath = 'c:\temp\secrets',

    # A release is built from code whose tests pass. Skip only to rebuild a version that
    # was already tested.
    [switch] $SkipTests
)

$ErrorActionPreference = 'Stop'

# The oldest ASP.NET Core runtime a package may carry. The broker checks every SAML signature
# with the runtime's System.Security.Cryptography.Xml, and 10.0.13 (2026-10-13) fixed the
# latest denial-of-service advisories against it and System.Security.Cryptography.Pkcs:
# CVE-2026-96958, CVE-2026-96959, CVE-2026-96960, CVE-2026-84008 and CVE-2026-70162.
# Raise it when a later patch fixes another. The runtime comes from the newest .NET SDK on
# this machine; SDK 10.0.404 carries 10.0.15, and SDK 10.0.204 would carry 10.0.8.
$RuntimeFloor = [version]'10.0.13'

# One entry per deployment, read before anything is built, so a name that is not in the
# file fails at once rather than after the tests and the publish.
$Deployments = @{}
if ($Octopus) {
    if (-not (Test-Path $DeploymentsPath)) {
        throw ("No deployments file at {0}. Pass -DeploymentsPath; build\deployments.example.psd1 " +
            "shows its shape.") -f $DeploymentsPath
    }
    $Deployments = Import-PowerShellDataFile $DeploymentsPath
    foreach ($name in $Octopus) {
        if (-not $Deployments.ContainsKey($name)) {
            throw "'$name' is not a deployment in $DeploymentsPath. It has: $($Deployments.Keys -join ', ')."
        }
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $repoRoot 'dist'
$solution = Join-Path $repoRoot 'sso.sln'
$project = Join-Path $repoRoot 'src\Sso.Api\Sso.Api.csproj'
$packageId = 'Sso.Api'

# The x.y.z at the start of a version string such as "10.0.15+8e0f8ed".
function Get-LeadingVersion([string] $text) {
    if ($text -match '^(\d+\.\d+\.\d+)') { return [version]$Matches[1] }
    return $null
}

# Builds, tests and checks the package. Returns nothing; the zip is the result.
function Build-Package([string] $zipPath) {
    if (-not $SkipTests) {
        Write-Host ''
        Write-Host 'Running the tests...' -ForegroundColor Cyan
        dotnet test $solution --nologo --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed. Nothing was built.' }
    }

    $publishDir = Join-Path $distDir "$packageId.publish"
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

    Write-Host ''
    Write-Host "Publishing $packageId, self-contained..." -ForegroundColor Cyan
    dotnet publish $project `
        --configuration Release `
        --runtime win-x64 `
        --self-contained `
        --output $publishDir `
        --nologo `
        --verbosity quiet `
        -p:Version=$Version
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $packageId." }

    # The local override can hold real audience secrets. It is excluded from publishing by
    # the project file; this is the second lock on the same door.
    foreach ($leaked in Get-ChildItem $publishDir -Filter 'appsettings.*work*.json' -File) {
        Write-Host "  Removing $($leaked.Name) from the publish output." -ForegroundColor Yellow
        Remove-Item $leaked.FullName -Force
    }

    # A package that carried metadata would let every broker it is installed on serve that
    # company. Each server keeps its own companies' files.
    if (Get-ChildItem $publishDir -Recurse -Filter '*metadata*.xml' -File) {
        throw "The publish output holds identity provider metadata. No package may carry any: $publishDir"
    }

    # The runtime the package carries, as the runtime itself reports it, and the two libraries
    # the advisories are about, as they were actually published. ITfoxtec references older
    # packages of both, and the runtime's copies have to be the ones that won.
    $runtimeConfig = Get-Content (Join-Path $publishDir "$packageId.runtimeconfig.json") -Raw | ConvertFrom-Json
    $carried = @($runtimeConfig.runtimeOptions.includedFrameworks |
            ForEach-Object { [pscustomobject]@{ Name = $_.name; Version = [version]$_.version } })
    foreach ($library in 'System.Security.Cryptography.Xml', 'System.Security.Cryptography.Pkcs') {
        $file = Get-Item (Join-Path $publishDir "$library.dll")
        $carried += [pscustomobject]@{ Name = $library; Version = Get-LeadingVersion $file.VersionInfo.ProductVersion }
    }
    if ($carried.Count -lt 4) { throw "The publish output does not say which runtime it carries: $publishDir" }

    foreach ($item in $carried) {
        if (-not $item.Version -or $item.Version -lt $RuntimeFloor) {
            throw ("The package carries {0} {1}, older than {2}, which has known vulnerabilities. " +
                "Install a newer .NET 10 SDK and build again.") -f $item.Name, $item.Version, $RuntimeFloor
        }
    }
    $runtime = ($carried | Where-Object Name -eq 'Microsoft.AspNetCore.App').Version

    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath
    Remove-Item $publishDir -Recurse -Force
    Write-Host ("  -> {0} ({1:n1} MB, ASP.NET Core {2})" -f $zipPath, ((Get-Item $zipPath).Length / 1MB), $runtime) -ForegroundColor Green
}

# Uploads the package to one Octopus, creates the release, deploys it, waits for the
# deployment, and then asks the broker itself which version it is running.
function Publish-Release([string] $name, [string] $zipPath) {
    $target = $Deployments[$name]

    Write-Host ''
    Write-Host "Deploying Sso $Version to $($target.Broker), through $name's Octopus" -ForegroundColor Green

    # The CLI reads its address and key from the environment. Both are put back afterwards,
    # because a script that changes Env: changes the session that ran it.
    $saved = @{}
    foreach ($key in 'OCTOPUS_URL', 'OCTOPUS_API_KEY', 'OCTOPUS_SPACE') {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
    }

    try {
        $env:OCTOPUS_URL = (Get-Content (Join-Path $SecretsPath "$($target.SecretsFile)-url.txt") -TotalCount 1).Trim()
        $env:OCTOPUS_API_KEY = (Get-Content (Join-Path $SecretsPath "$($target.SecretsFile)-key.txt") -TotalCount 1).Trim()
        $env:OCTOPUS_SPACE = $target.Space

        Write-Host "  Uploading $(Split-Path $zipPath -Leaf)..." -ForegroundColor Cyan
        # A version's package never changes once Octopus has it, because a release may already
        # point at it.
        octopus package upload --package $zipPath --overwrite-mode IgnoreIfExists --no-prompt
        if ($LASTEXITCODE -ne 0) { throw "octopus package upload failed with exit code $LASTEXITCODE." }

        # A release keeps the variables it was created with. So a release that exists is deployed
        # again with its variables refreshed, which is how a changed setting reaches the broker
        # without a new version.
        $releases = octopus release list --project $target.Project --output-format json --no-prompt
        if ($LASTEXITCODE -ne 0) { throw "octopus release list failed with exit code $LASTEXITCODE." }
        $exists = [bool](($releases | Out-String | ConvertFrom-Json) | Where-Object Version -eq $Version)

        $deployArgs = @('--project', $target.Project, '--version', $Version,
            '--environment', $target.Environment, '--tenant', $target.Tenant)
        if ($exists) {
            Write-Host "  Release $Version of $($target.Project) exists; its variables will be refreshed." -ForegroundColor Cyan
            $deployArgs += '--update-variables'
        }
        else {
            Write-Host "  Creating release $Version of $($target.Project)..." -ForegroundColor Cyan
            octopus release create --project $target.Project --version $Version --package "$($packageId):$Version" --no-prompt
            if ($LASTEXITCODE -ne 0) { throw "octopus release create failed with exit code $LASTEXITCODE." }
        }

        # --no-prompt, because without it the CLI asks "Change additional options?" and waits.
        # The basic output is the deployment's task ID, which is what the wait below needs.
        Write-Host "  Deploying to $($target.Environment) for tenant $($target.Tenant)..." -ForegroundColor Cyan
        $output = octopus release deploy @deployArgs --no-prompt --output-format basic
        if ($LASTEXITCODE -ne 0) { throw "octopus release deploy failed with exit code $LASTEXITCODE." }

        $tasks = @($output | Select-String -Pattern 'ServerTasks-\d+' -AllMatches |
                ForEach-Object { $_.Matches.Value } | Select-Object -Unique)
        if ($tasks) {
            Write-Host "  Waiting for $($tasks -join ', ')..." -ForegroundColor Cyan
            octopus task wait @tasks --timeout 900
            if ($LASTEXITCODE -ne 0) { throw "The deployment did not succeed. See $($tasks -join ', ') in Octopus." }
        }
        else {
            Write-Host '  The CLI named no task to wait for, so the health check below waits instead.' -ForegroundColor Yellow
        }
    }
    finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    }

    # Octopus reports success when the files are in place and IIS is configured. Only the
    # broker can say it started on its settings, and which version it is.
    Write-Host "  Checking $($target.HealthUrl)..." -ForegroundColor Cyan
    $expected = [version]$Version
    $deadline = (Get-Date).AddMinutes(3)
    $lastError = $null
    do {
        try {
            $health = Invoke-RestMethod -Uri $target.HealthUrl -TimeoutSec 20
            $running = [version]$health.version
            if ($running.Major -eq $expected.Major -and $running.Minor -eq $expected.Minor -and $running.Build -eq $expected.Build) {
                Write-Host ("  -> {0} is running {1}, environment {2}." -f `
                        $target.Broker, $Version, $health.environment) -ForegroundColor Green
                return
            }
            $lastError = "it reports version $($health.version)"
        }
        catch {
            $lastError = $_.Exception.Message
        }
        Start-Sleep -Seconds 10
    } while ((Get-Date) -lt $deadline)

    throw ("The broker did not report version {0} within 3 minutes; {1}. The previous release can be " +
        "redeployed from the {2} project in Octopus.") -f $Version, $lastError, $target.Project
}

if (-not $Version) {
    $keyFile = Join-Path $SecretsPath 'bump-api-key.txt'
    if (-not (Test-Path $keyFile)) {
        throw "No -Version given and no Bump key at $keyFile. Pass -Version, for example -Version 0.2.0."
    }

    Write-Host "Requesting $BumpLevel bump for $AppHandle from $BumpUrl..." -ForegroundColor Cyan
    $headers = @{
        Authorization     = "Bearer $((Get-Content -Path $keyFile -TotalCount 1).Trim())"
        'Idempotency-Key' = [guid]::NewGuid().ToString()
    }
    $response = Invoke-RestMethod -Method Post `
        -Uri "$($BumpUrl.TrimEnd('/'))/api/apps/$AppHandle/version/bumps" `
        -Headers $headers -ContentType 'application/json' `
        -Body (@{ level = $BumpLevel } | ConvertTo-Json -Compress)

    $Version = $response.version
    if ([string]::IsNullOrWhiteSpace($Version)) { throw 'Bump API returned an empty version.' }
}

# Three parts, because the health check compares them with the three the broker reports.
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "'$Version' is not a version. Pass one like 0.2.0." }

if (-not (Test-Path $distDir)) { New-Item -ItemType Directory -Path $distDir | Out-Null }
$zipPath = Join-Path $distDir "$packageId.$Version.zip"

if (Test-Path $zipPath) {
    # Checked again, because the zip may come from an earlier build with an older runtime, or
    # from before the package was self-contained, and neither would run on a server that has
    # no .NET runtime of its own.
    $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entry = $zip.GetEntry("$packageId.runtimeconfig.json")
        $reader = [System.IO.StreamReader]::new($entry.Open())
        try { $runtimeConfig = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    }
    finally { $zip.Dispose() }

    $frameworks = @($runtimeConfig.runtimeOptions.includedFrameworks)
    if (-not $frameworks -or ($frameworks | Where-Object { [version]$_.version -lt $RuntimeFloor })) {
        throw "$zipPath is not self-contained on ASP.NET Core $RuntimeFloor or newer. Delete it and build again."
    }
    Write-Host "Sso $Version is already built: $zipPath" -ForegroundColor Green
}
else {
    Write-Host "Building Sso $Version" -ForegroundColor Green
    Build-Package $zipPath
}

foreach ($name in $Octopus) {
    Publish-Release $name $zipPath
}

if (-not $Octopus) {
    Write-Host ''
    Write-Host "Sso $Version is built. To deploy it:" -ForegroundColor Green
    Write-Host "  .\build\build.ps1 -Version $Version -Octopus <deployment>" -ForegroundColor DarkGray
}
