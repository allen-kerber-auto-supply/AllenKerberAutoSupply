[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-z][a-z0-9-]{4,28}[a-z0-9]$')]
    [string]$ProjectId,

    [ValidatePattern('^[a-z0-9-]+$')]
    [string]$Region = 'us-south1',

    [ValidatePattern('^[a-z][a-z0-9-]{0,62}$')]
    [string]$ArtifactRegistryRepository = 'opportunity-insights',

    [ValidatePattern('^[a-z][a-z0-9-]{0,62}$')]
    [string]$ImageName = 'opportunity-data-job',

    [ValidatePattern('^[a-z][a-z0-9-]{0,62}$')]
    [string]$TrainingImageName = 'retention-training-job',

    [ValidatePattern('^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$')]
    [string]$ImageTag = 'latest'
)

$ErrorActionPreference = 'Stop'

if ($Region -ne 'us-south1') {
    throw "This workflow targets us-south1. Received '$Region'."
}
if (-not (Get-Command gcloud -ErrorAction SilentlyContinue)) {
    throw "The Google Cloud CLI was not found. Install it and authenticate before running this script."
}

$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryRoot = (Resolve-Path (Join-Path $scriptDirectory '..\..')).Path
$buildConfig = Join-Path $scriptDirectory 'cloudbuild-opportunity-export.yaml'
if (-not (Test-Path -LiteralPath (Join-Path $repositoryRoot 'TrainingDataJob\Dockerfile'))) {
    throw "Could not find TrainingDataJob\Dockerfile under '$repositoryRoot'."
}
if (-not (Test-Path -LiteralPath (Join-Path $repositoryRoot 'RetentionTraining\Dockerfile'))) {
    throw "Could not find RetentionTraining\Dockerfile under '$repositoryRoot'."
}

$substitutions = "_REGION=$Region,_REPOSITORY=$ArtifactRegistryRepository,_IMAGE_NAME=$ImageName,_TRAINING_IMAGE_NAME=$TrainingImageName,_IMAGE_TAG=$ImageTag"
& gcloud builds submit $repositoryRoot `
    --project $ProjectId `
    --region $Region `
    --config $buildConfig `
    --substitutions $substitutions
if ($LASTEXITCODE -ne 0) {
    throw "Cloud Build failed with exit code $LASTEXITCODE."
}

$image = "$Region-docker.pkg.dev/$ProjectId/$ArtifactRegistryRepository/${ImageName}:$ImageTag"
$trainingImage = "$Region-docker.pkg.dev/$ProjectId/$ArtifactRegistryRepository/${TrainingImageName}:$ImageTag"
Write-Output "Published export image: $image"
Write-Output "Published retention training image: $trainingImage"
