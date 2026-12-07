# The deployments build.ps1 can deploy to, one entry per broker. Copy this file outside
# the repo, complete it, and pass its path as -DeploymentsPath. It names servers and
# Octopus projects, which is why the real one is not committed.
#
# An entry's name is what -Octopus takes.
@{
    example = @{
        # How the script's messages refer to the broker.
        Broker      = 'sso.example.com'

        # The Octopus address and API key are the first lines of
        # <SecretsPath>\<SecretsFile>-url.txt and <SecretsPath>\<SecretsFile>-key.txt.
        SecretsFile = 'example-octo'

        # The Octopus space, project, environment and tenant the broker is deployed to.
        Space       = 'Default'
        Project     = 'Sso'
        Environment = 'Production'
        Tenant      = 'example'

        # Where the deployed broker answers. After a deploy, the script reads it until the
        # broker reports the new version.
        HealthUrl   = 'https://sso.example.com/diagnostic/health'
    }
}
