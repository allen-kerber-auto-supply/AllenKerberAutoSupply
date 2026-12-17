[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-z][a-z0-9-]{4,28}[a-z0-9]$')]
    [string]$ProjectId,

    [ValidatePattern('^[a-z0-9-]+$')]
    [string]$Region = 'us-south1',

    [ValidatePattern('^[a-z][a-z0-9-]{0,48}$')]
    [string]$JobName = 'opportunity-data-export'
)

$ErrorActionPreference = 'Stop'

if ($Region -ne 'us-south1') {
    throw "This workflow targets us-south1. Received '$Region'."
}
if (-not (Get-Command gcloud -ErrorAction SilentlyContinue)) {
    throw "The Google Cloud CLI was not found. Install it and authenticate before running this script."
}

& gcloud run jobs execute $JobName --project $ProjectId --region $Region --wait
if ($LASTEXITCODE -ne 0) {
    throw "Cloud Run Job '$JobName' failed with exit code $LASTEXITCODE."
}
