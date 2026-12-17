[CmdletBinding()]
param(
    [switch]$Apply,
    [switch]$RunExport,
    [string]$ApiServiceName,
    [ValidatePattern('^[a-z0-9-]+$')]
    [string]$ApiRegion = 'us-south1'
)

$ErrorActionPreference = 'Stop'

$ProjectId = 'project-1f056de4-4404-411c-8ac'
$Region = 'us-south1'
$FirestoreDatabase = 'allenkerber-invoice-database'
$DatasetId = 'opportunity_insights'
$BucketName = 'project-1f056de4-4404-411c-8ac-opp-ml-us-south1-264126702387'
$ExtractorServiceAccount = 'opportunity-extractor'
$TrainingServiceAccount = 'opportunity-trainer'
$JobName = 'opportunity-data-export'
$ArtifactRegistryRepository = 'opportunity-insights'
$ImageTag = 'latest'
$ApiImageName = 'allen-kerber-auto-supply'

if ($RunExport -and -not $Apply) {
    throw '-RunExport requires -Apply.'
}
if (-not (Get-Command gcloud -ErrorAction SilentlyContinue)) {
    throw 'The Google Cloud CLI was not found. Install it and authenticate before running this script.'
}

$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryRoot = (Resolve-Path (Join-Path $scriptDirectory '..\..')).Path
$provisionScript = Join-Path $scriptDirectory 'provision-opportunity-insights.ps1'
$buildScript = Join-Path $scriptDirectory 'build-opportunity-export.ps1'
$executeExportScript = Join-Path $scriptDirectory 'execute-opportunity-export.ps1'
$exportImage = "$Region-docker.pkg.dev/$ProjectId/$ArtifactRegistryRepository/opportunity-data-job:$ImageTag"
$trainingImage = "$Region-docker.pkg.dev/$ProjectId/$ArtifactRegistryRepository/retention-training-job:$ImageTag"
$apiImage = "$Region-docker.pkg.dev/$ProjectId/$ArtifactRegistryRepository/${ApiImageName}:$ImageTag"

$configuredProject = & gcloud projects describe $ProjectId --format 'value(projectId)'
if ($LASTEXITCODE -ne 0 -or $configuredProject -ne $ProjectId) {
    throw "Cannot access configured Google Cloud project '$ProjectId' with the current gcloud identity."
}

if ([string]::IsNullOrWhiteSpace($ApiServiceName)) {
    $serviceNameOutput = & gcloud run services list `
        --project $ProjectId `
        --region $ApiRegion `
        --format 'value(metadata.name)'
    if ($LASTEXITCODE -ne 0) {
        throw "Could not list Cloud Run services in '$ApiRegion'."
    }
    $serviceNames = @(
        $serviceNameOutput |
            Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) }
    )
    if ($serviceNames.Count -ne 1) {
        $availableServices = if ($serviceNames.Count -eq 0) {
            'No services were found.'
        } else {
            "Found services: $($serviceNames -join ', ')."
        }
        throw "$availableServices Rerun with -ApiServiceName and -ApiRegion for the existing web service."
    }
    $ApiServiceName = [string]$serviceNames[0]
}

$apiServiceAccount = [string](& gcloud run services describe $ApiServiceName `
    --project $ProjectId `
    --region $ApiRegion `
    --format 'value(spec.template.spec.serviceAccountName)')
if ($LASTEXITCODE -ne 0) {
    throw "Could not read the identity for Cloud Run service '$ApiServiceName' in '$ApiRegion'."
}
if ([string]::IsNullOrWhiteSpace($apiServiceAccount)) {
    $projectNumber = [string](& gcloud projects describe $ProjectId --format 'value(projectNumber)')
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($projectNumber)) {
        throw "Could not resolve the default Cloud Run service identity for project '$ProjectId'."
    }
    $apiServiceAccount = "$($projectNumber.Trim())-compute@developer.gserviceaccount.com"
}

Write-Output "Project: $ProjectId"
Write-Output "Pipeline region: $Region"
Write-Output "Cloud Run web service: $ApiServiceName ($ApiRegion)"
Write-Output "API service identity: $apiServiceAccount"
Write-Output "BigQuery dataset: $ProjectId.$DatasetId"
Write-Output "Pipeline bucket: gs://$BucketName"
Write-Output "Export image: $exportImage"
Write-Output "Training image: $trainingImage"
Write-Output "Web image: $apiImage"

& $provisionScript `
    -ProjectId $ProjectId `
    -Region $Region `
    -DatasetId $DatasetId `
    -FirestoreDatabase $FirestoreDatabase `
    -ExtractorServiceAccount $ExtractorServiceAccount `
    -TrainingServiceAccount $TrainingServiceAccount `
    -ApiServiceAccount $apiServiceAccount `
    -JobName $JobName `
    -ArtifactRegistryRepository $ArtifactRegistryRepository `
    -BucketName $BucketName `
    -DryRun
if (-not $?) {
    throw 'The provisioning dry run failed.'
}

if (-not $Apply) {
    Write-Output 'Preview only. Review the plan above, then rerun with -Apply to provision, build, and deploy.'
    return
}

$confirmation = Read-Host "Type APPLY to provision GCP resources and update '$ApiServiceName'"
if ($confirmation -cne 'APPLY') {
    Write-Output 'No cloud changes were made.'
    return
}

& $provisionScript `
    -ProjectId $ProjectId `
    -Region $Region `
    -DatasetId $DatasetId `
    -FirestoreDatabase $FirestoreDatabase `
    -ExtractorServiceAccount $ExtractorServiceAccount `
    -TrainingServiceAccount $TrainingServiceAccount `
    -ApiServiceAccount $apiServiceAccount `
    -JobName $JobName `
    -ArtifactRegistryRepository $ArtifactRegistryRepository `
    -BucketName $BucketName
if (-not $?) {
    throw 'Initial GCP provisioning failed.'
}

& $buildScript `
    -ProjectId $ProjectId `
    -Region $Region `
    -ArtifactRegistryRepository $ArtifactRegistryRepository `
    -ImageTag $ImageTag
if (-not $?) {
    throw 'Building the export and training images failed.'
}

& gcloud builds submit $repositoryRoot `
    --project $ProjectId `
    --region $Region `
    --tag $apiImage
if ($LASTEXITCODE -ne 0) {
    throw 'Building the web application image failed.'
}

& $provisionScript `
    -ProjectId $ProjectId `
    -Region $Region `
    -DatasetId $DatasetId `
    -FirestoreDatabase $FirestoreDatabase `
    -ExtractorServiceAccount $ExtractorServiceAccount `
    -TrainingServiceAccount $TrainingServiceAccount `
    -ApiServiceAccount $apiServiceAccount `
    -JobName $JobName `
    -ArtifactRegistryRepository $ArtifactRegistryRepository `
    -BucketName $BucketName `
    -JobImage $exportImage
if (-not $?) {
    throw 'Deploying the Cloud Run export job failed.'
}

$runtimeSettings = @(
    "GoogleCloud__ProjectId=$ProjectId"
    "GoogleCloud__Region=$Region"
    "GoogleCloud__FirestoreDatabase=$FirestoreDatabase"
    "GoogleCloud__BigQueryDataset=$DatasetId"
    "GoogleCloud__RetentionTrainingBucket=$BucketName"
    "GoogleCloud__RetentionTrainingImage=$trainingImage"
    "GoogleCloud__RetentionTrainingServiceAccount=$TrainingServiceAccount"
) -join ','
& gcloud run services update $ApiServiceName `
    --project $ProjectId `
    --region $ApiRegion `
    --image $apiImage `
    --update-env-vars $runtimeSettings `
    --quiet
if ($LASTEXITCODE -ne 0) {
    throw "Updating Cloud Run service '$ApiServiceName' failed."
}

if ($RunExport) {
    & $executeExportScript -ProjectId $ProjectId -Region $Region -JobName $JobName
    if (-not $?) {
        throw 'Running the Firestore export job failed.'
    }
} else {
    Write-Output "Cloud resources and images are ready. Run .\scripts\gcp\execute-opportunity-export.ps1 -ProjectId $ProjectId to export data."
}

Write-Output 'After a successful export, start Vertex AI training from Sales > Opportunity Insights as a Sales Admin.'
