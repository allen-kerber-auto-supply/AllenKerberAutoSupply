[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-z][a-z0-9-]{4,28}[a-z0-9]$')]
    [string]$ProjectId,

    [ValidatePattern('^[a-z0-9-]+$')]
    [string]$Region = 'us-south1',

    [ValidatePattern('^[a-z][a-z0-9_]{0,62}$')]
    [string]$DatasetId = 'opportunity_insights',

    [ValidatePattern('^[a-z][a-z0-9-]{0,62}$')]
    [string]$FirestoreDatabase = 'allenkerber-invoice-database',

    [ValidatePattern('^[a-z][a-z0-9-]{4,28}[a-z0-9]$')]
    [string]$ExtractorServiceAccount = 'opportunity-extractor',

    [ValidatePattern('^[a-z][a-z0-9-]{4,28}[a-z0-9]$')]
    [string]$TrainingServiceAccount = 'opportunity-trainer',

    [string]$ApiServiceAccount = 'opportunity-orchestrator',

    [ValidatePattern('^(user|serviceAccount):[^@\s]+@[^@\s]+$')]
    [string]$LocalApplicationPrincipal,

    [ValidatePattern('^[a-z][a-z0-9-]{0,48}$')]
    [string]$JobName = 'opportunity-data-export',

    [ValidatePattern('^[a-z][a-z0-9-]{0,62}$')]
    [string]$ArtifactRegistryRepository = 'opportunity-insights',

    [string]$JobImage,

    [string]$BucketName,

    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Assert-CommandExists {
    param([Parameter(Mandatory = $true)][string]$Name)

    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "Required command '$Name' was not found. Install the Google Cloud CLI and BigQuery CLI, then retry."
    }
}

function Invoke-Gcloud {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    if ($DryRun) {
        Write-Output ("DRY RUN: gcloud " + ($Arguments -join ' '))
        return
    }

    & gcloud @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "gcloud failed with exit code $LASTEXITCODE."
    }
}

function Invoke-Bq {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    if ($DryRun) {
        Write-Output ("DRY RUN: bq " + ($Arguments -join ' '))
        return
    }

    & bq @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "bq failed with exit code $LASTEXITCODE."
    }
}

function Invoke-QuietProbe {
    param(
        [Parameter(Mandatory = $true)][string]$Command,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    $previousErrorActionPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = & $Command @Arguments 2>$null
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }

    return [PSCustomObject]@{
        Output = $output
        ExitCode = $exitCode
    }
}

function Get-ServiceAccountEmail {
    param([Parameter(Mandatory = $true)][string]$AccountId)
    return "$AccountId@$ProjectId.iam.gserviceaccount.com"
}

function Ensure-ServiceAccount {
    param(
        [Parameter(Mandatory = $true)][string]$AccountId,
        [Parameter(Mandatory = $true)][string]$DisplayName
    )

    if ($DryRun) {
        Invoke-Gcloud @(
            'iam', 'service-accounts', 'create', $AccountId,
            '--display-name', $DisplayName,
            '--project', $ProjectId,
            '--quiet'
        )
        return
    }

    $email = Get-ServiceAccountEmail $AccountId
    $accounts = & gcloud iam service-accounts list --project $ProjectId --filter "email=$email" --format 'value(email)'
    if ($LASTEXITCODE -ne 0) {
        throw "Could not list service accounts in project '$ProjectId'."
    }

    if (-not $accounts) {
        Invoke-Gcloud @(
            'iam', 'service-accounts', 'create', $AccountId,
            '--display-name', $DisplayName,
            '--project', $ProjectId,
            '--quiet'
        )
    }
}

function Add-ProjectRole {
    param(
        [Parameter(Mandatory = $true)][string]$AccountEmail,
        [Parameter(Mandatory = $true)][string]$Role
    )

    Invoke-Gcloud @(
        'projects', 'add-iam-policy-binding', $ProjectId,
        '--member', "serviceAccount:$AccountEmail",
        '--role', $Role,
        '--quiet'
    )
}

Assert-CommandExists 'gcloud'
Assert-CommandExists 'bq'

if ($Region -ne 'us-south1') {
    throw "This setup targets us-south1. Received '$Region'."
}

if (-not $BucketName) {
    $BucketName = "$ProjectId-opportunity-ml-$Region"
}
if ($BucketName -notmatch '^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$') {
    throw "Bucket name '$BucketName' is invalid. Supply a globally unique GCS bucket name."
}

$extractorEmail = Get-ServiceAccountEmail $ExtractorServiceAccount
$trainingEmail = Get-ServiceAccountEmail $TrainingServiceAccount
if ($ApiServiceAccount.Contains('@')) {
    if ($ApiServiceAccount -notmatch '^[A-Za-z0-9._%+-]+@(?:[A-Za-z0-9-]+\.iam\.gserviceaccount\.com|developer\.gserviceaccount\.com)$') {
        throw "ApiServiceAccount must be a service-account ID or a service-account email address."
    }
    $apiAccountId = $null
    $apiEmail = $ApiServiceAccount
} else {
    if ($ApiServiceAccount -notmatch '^[a-z][a-z0-9-]{4,28}[a-z0-9]$') {
        throw "ApiServiceAccount must be a valid service-account ID or a service-account email address."
    }
    $apiAccountId = $ApiServiceAccount
    $apiEmail = Get-ServiceAccountEmail $apiAccountId
}
$jobExists = $false
$setBucketLifecycle = $false

if (-not $DryRun) {
    $project = & gcloud projects describe $ProjectId --format 'value(projectId)'
    if ($LASTEXITCODE -ne 0 -or $project -ne $ProjectId) {
        throw "Cannot access Google Cloud project '$ProjectId' with the current gcloud identity."
    }
}

Invoke-Gcloud @(
    'services', 'enable',
    'run.googleapis.com',
    'firestore.googleapis.com',
    'storage.googleapis.com',
    'bigquery.googleapis.com',
    'aiplatform.googleapis.com',
    'artifactregistry.googleapis.com',
    'cloudbuild.googleapis.com',
    'iam.googleapis.com',
    '--project', $ProjectId,
    '--quiet'
)

if ($DryRun) {
    Invoke-Gcloud @(
        'artifacts', 'repositories', 'create', $ArtifactRegistryRepository,
        '--project', $ProjectId,
        '--location', $Region,
        '--repository-format', 'docker',
        '--description', 'Container images for opportunity insight workloads.',
        '--quiet'
    )
} else {
    $repositoryProbe = Invoke-QuietProbe -Command 'gcloud' -Arguments @(
        'artifacts', 'repositories', 'describe', $ArtifactRegistryRepository,
        '--project', $ProjectId,
        '--location', $Region,
        '--format=json'
    )
    if ($repositoryProbe.ExitCode -ne 0) {
        Invoke-Gcloud @(
            'artifacts', 'repositories', 'create', $ArtifactRegistryRepository,
            '--project', $ProjectId,
            '--location', $Region,
            '--repository-format', 'docker',
            '--description', 'Container images for opportunity insight workloads.',
            '--quiet'
        )
    } else {
        $repository = $repositoryProbe.Output | ConvertFrom-Json
        if ($repository.format -ne 'DOCKER') {
            throw "Artifact Registry repository '$ArtifactRegistryRepository' is not a Docker repository."
        }
    }
}

if ($DryRun) {
    Write-Output "DRY RUN: grant the Cloud Build default service account roles/artifactregistry.writer on '$ArtifactRegistryRepository'."
} else {
    $buildServiceAccountResource = & gcloud builds get-default-service-account `
        --project $ProjectId --region $Region --format 'value(serviceAccountEmail)'
    if ($LASTEXITCODE -ne 0) {
        throw "Could not determine the Cloud Build default service account for project '$ProjectId'."
    }

    $buildServiceAccountResource = [string]$buildServiceAccountResource
    if ($buildServiceAccountResource -match '^projects/[^/]+/serviceAccounts/(.+)$') {
        $buildServiceAccountEmail = $Matches[1]
    } elseif ($buildServiceAccountResource -match '^[A-Za-z0-9._%+-]+@(?:[A-Za-z0-9-]+\.iam\.gserviceaccount\.com|developer\.gserviceaccount\.com|cloudbuild\.gserviceaccount\.com)$') {
        $buildServiceAccountEmail = $buildServiceAccountResource
    } else {
        throw "Cloud Build returned an empty or unrecognized default service account: '$buildServiceAccountResource'."
    }

    Invoke-Gcloud @(
        'artifacts', 'repositories', 'add-iam-policy-binding', $ArtifactRegistryRepository,
        '--project', $ProjectId,
        '--location', $Region,
        '--member', "serviceAccount:$buildServiceAccountEmail",
        '--role', 'roles/artifactregistry.writer',
        '--quiet'
    )
}

if ($DryRun) {
    Invoke-Gcloud @(
        'storage', 'buckets', 'create', "gs://$BucketName",
        '--project', $ProjectId,
        '--location', $Region,
        '--uniform-bucket-level-access',
        '--public-access-prevention',
        '--quiet'
    )
} else {
    $bucketProbe = Invoke-QuietProbe -Command 'gcloud' -Arguments @(
        'storage', 'buckets', 'describe', "gs://$BucketName", '--raw', '--format=json'
    )
    if ($bucketProbe.ExitCode -eq 0 -and $bucketProbe.Output) {
        $bucket = $bucketProbe.Output | ConvertFrom-Json
        $projectNumber = [string](& gcloud projects describe $ProjectId --format 'value(projectNumber)')
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($projectNumber)) {
            throw "Could not read the project number for '$ProjectId' while verifying bucket ownership."
        }
        $projectNumber = $projectNumber.Trim()
        $bucketProjectNumber = [string]$bucket.projectNumber
        if ([string]::IsNullOrWhiteSpace($bucketProjectNumber)) {
            throw "Could not verify ownership of bucket '$BucketName'; bucket metadata did not include a project number."
        }
        if ($bucketProjectNumber -ne $projectNumber) {
            throw "Bucket '$BucketName' belongs to project number '$bucketProjectNumber', not target project '$projectNumber'. Choose another bucket name."
        }
        if (-not [string]::Equals([string]$bucket.location, $Region, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Bucket '$BucketName' already exists in location '$($bucket.location)' instead of '$Region'."
        }
        $existingLifecycleRules = @()
        if ($bucket.lifecycle -and $bucket.lifecycle.rule) {
            $existingLifecycleRules = @($bucket.lifecycle.rule)
        }
        $hasOpportunityLifecycleRule = $false
        $hasRetentionCsvLifecycleRule = $false
        $hasRetentionScoringLifecycleRule = $false
        $hasRetentionOutcomesLifecycleRule = $false
        $hasSourceDeltasLifecycleRule = $false
        $hasManagedLifecycleRule = $false
        foreach ($rule in $existingLifecycleRules) {
            $matchesPrefix = @($rule.condition.matchesPrefix)
            if ($rule.action.type -eq 'Delete' -and [int]$rule.condition.age -eq 90 -and ($matchesPrefix -contains 'opportunity-features/')) {
                $hasOpportunityLifecycleRule = $true
                $hasManagedLifecycleRule = $true
                if ($matchesPrefix -contains 'retention-training/') {
                    $hasRetentionCsvLifecycleRule = $true
                }
                if ($matchesPrefix -contains 'retention-scoring-features/') {
                    $hasRetentionScoringLifecycleRule = $true
                }
                if ($matchesPrefix -contains 'retention-outcomes/') {
                    $hasRetentionOutcomesLifecycleRule = $true
                }
                if ($matchesPrefix -contains 'opportunity-source-deltas/') {
                    $hasSourceDeltasLifecycleRule = $true
                }
            }
        }
        if ($hasOpportunityLifecycleRule -and $hasRetentionCsvLifecycleRule -and $hasRetentionScoringLifecycleRule -and $hasRetentionOutcomesLifecycleRule -and $hasSourceDeltasLifecycleRule) {
            $setBucketLifecycle = $false
        } elseif ($existingLifecycleRules.Count -eq 0 -or ($existingLifecycleRules.Count -eq 1 -and $hasManagedLifecycleRule)) {
            $setBucketLifecycle = $true
        } else {
            throw "Bucket '$BucketName' already has other lifecycle rules. Merge the 90-day opportunity-features/, retention-training/, retention-scoring-features/, retention-outcomes/, and opportunity-source-deltas/ prefixes without replacing existing rules, then rerun."
        }
        Invoke-Gcloud @(
            'storage', 'buckets', 'update', "gs://$BucketName",
            '--uniform-bucket-level-access',
            '--public-access-prevention',
            '--quiet'
        )
    } else {
        $setBucketLifecycle = $true
        Invoke-Gcloud @(
            'storage', 'buckets', 'create', "gs://$BucketName",
            '--project', $ProjectId,
            '--location', $Region,
            '--uniform-bucket-level-access',
            '--public-access-prevention',
            '--quiet'
        )
    }
}

$lifecycleJson = '{"rule":[{"action":{"type":"Delete"},"condition":{"age":90,"matchesPrefix":["opportunity-features/","retention-training/","retention-scoring-features/","retention-outcomes/","opportunity-source-deltas/"]}}]}'
if ($DryRun) {
    Write-Output "DRY RUN: configure deletion of opportunity-features/, retention-training/, retention-scoring-features/, retention-outcomes/, and opportunity-source-deltas/ staging objects after 90 days."
} elseif ($setBucketLifecycle) {
    $lifecyclePath = Join-Path ([System.IO.Path]::GetTempPath()) "opportunity-bucket-lifecycle-$([guid]::NewGuid().ToString('N')).json"
    try {
        [System.IO.File]::WriteAllText($lifecyclePath, $lifecycleJson)
        Invoke-Gcloud @(
            'storage', 'buckets', 'update', "gs://$BucketName",
            '--lifecycle-file', $lifecyclePath,
            '--quiet'
        )
    }
    finally {
        if (Test-Path -LiteralPath $lifecyclePath) {
            Remove-Item -LiteralPath $lifecyclePath -Force
        }
    }
} else {
    Write-Output "The staging bucket already has the required 90-day lifecycle rules for export, retention, and source-delta CSVs."
}

if ($DryRun) {
    Invoke-Bq @(
        'mk', '--dataset',
        '--location', $Region,
        '--description', 'Minimized invoice and sales-call features and opportunity insights.',
        "$ProjectId`:$DatasetId"
    )
} else {
    $datasetProbe = Invoke-QuietProbe -Command 'bq' -Arguments @(
        'show', '--format=json', "$ProjectId`:$DatasetId"
    )
    if ($datasetProbe.ExitCode -ne 0) {
        Invoke-Bq @(
            'mk', '--dataset',
            '--location', $Region,
            '--description', 'Minimized invoice and sales-call features and opportunity insights.',
            "$ProjectId`:$DatasetId"
        )
    } else {
        $dataset = $datasetProbe.Output | ConvertFrom-Json
        if (-not [string]::Equals([string]$dataset.location, $Region, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "BigQuery dataset '$ProjectId.$DatasetId' already exists in location '$($dataset.location)' instead of '$Region'."
        }
    }
}

$feedbackTableIdentifier = '`' + $ProjectId + '.' + $DatasetId + '.retention_training_feedback`'
$feedbackTableDdl = "CREATE TABLE IF NOT EXISTS $feedbackTableIdentifier (" +
    'feedback_id STRING NOT NULL, ' +
    'run_id STRING NOT NULL, ' +
    'cutoff_date TIMESTAMP NOT NULL, ' +
    'customer_number INT64 NOT NULL, ' +
    'comparison_window_days INT64, ' +
    'invoice_count_last_90_days INT64, ' +
    'invoice_count_same_period_last_year INT64, ' +
    'invoice_amount_last_90_days FLOAT64, ' +
    'invoice_amount_same_period_last_year FLOAT64, ' +
    'days_since_last_invoice INT64, ' +
    'completed_call_count_last_90_days INT64, ' +
    'completed_call_count_same_period_last_year INT64, ' +
    'other_closed_call_count_last_90_days INT64, ' +
    'other_closed_call_count_same_period_last_year INT64, ' +
    'average_call_duration_minutes_last_90_days FLOAT64, ' +
    'at_risk_90d BOOL NOT NULL, ' +
    'submitted_at TIMESTAMP NOT NULL)'
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $feedbackTableDdl
)

$predictionTableIdentifier = '`' + $ProjectId + '.' + $DatasetId + '.retention_model_predictions`'
$predictionTableDdl = "CREATE TABLE IF NOT EXISTS $predictionTableIdentifier (" +
    'prediction_id STRING, ' +
    'model_run_id STRING, ' +
    'snapshot_time TIMESTAMP, ' +
    'customer_number INT64, ' +
    'comparison_window_days INT64, ' +
    'invoice_count_last_90_days INT64, ' +
    'invoice_count_same_period_last_year INT64, ' +
    'invoice_amount_last_90_days FLOAT64, ' +
    'invoice_amount_same_period_last_year FLOAT64, ' +
    'days_since_last_invoice INT64, ' +
    'completed_call_count_last_90_days INT64, ' +
    'completed_call_count_same_period_last_year INT64, ' +
    'other_closed_call_count_last_90_days INT64, ' +
    'other_closed_call_count_same_period_last_year INT64, ' +
    'average_call_duration_minutes_last_90_days FLOAT64, ' +
    'estimated_risk FLOAT64, ' +
    'outcome_at_risk_90d BOOL, ' +
    'recorded_at TIMESTAMP, ' +
    'resolved_by_run_id STRING) ' +
    'PARTITION BY DATE(snapshot_time) ' +
    'CLUSTER BY prediction_id, customer_number'
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $predictionTableDdl
)

$sourceMirrorTableIdentifier = '`' + $ProjectId + '.' + $DatasetId + '.opportunity_source_mirror`'
$sourceMirrorTableDdl = "CREATE TABLE IF NOT EXISTS $sourceMirrorTableIdentifier (" +
    'source_collection STRING NOT NULL, ' +
    'document_key_hash STRING NOT NULL, ' +
    'updated_at TIMESTAMP NOT NULL, ' +
    'is_deleted BOOL NOT NULL, ' +
    'customer_number INT64, ' +
    'customer_name STRING, ' +
    'invoice_date TIMESTAMP, ' +
    'invoice_amount FLOAT64, ' +
    'account_name STRING, ' +
    'call_date TIMESTAMP, ' +
    'call_status INT64, ' +
    'call_duration INT64) ' +
    'CLUSTER BY source_collection, customer_number, document_key_hash'
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $sourceMirrorTableDdl
)

$exportCheckpointTableIdentifier = '`' + $ProjectId + '.' + $DatasetId + '.opportunity_export_checkpoints`'
$exportCheckpointTableDdl = "CREATE TABLE IF NOT EXISTS $exportCheckpointTableIdentifier (" +
    'source_collection STRING NOT NULL, ' +
    'checkpoint_time TIMESTAMP NOT NULL)'
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $exportCheckpointTableDdl
)

Ensure-ServiceAccount -AccountId $ExtractorServiceAccount -DisplayName 'Opportunity data extraction job'
Ensure-ServiceAccount -AccountId $TrainingServiceAccount -DisplayName 'Vertex AI retention model training job'
if ($apiAccountId) {
    Ensure-ServiceAccount -AccountId $apiAccountId -DisplayName 'Opportunity insights API orchestrator'
}

Add-ProjectRole -AccountEmail $extractorEmail -Role 'roles/datastore.viewer'
Add-ProjectRole -AccountEmail $extractorEmail -Role 'roles/bigquery.jobUser'
Add-ProjectRole -AccountEmail $apiEmail -Role 'roles/bigquery.jobUser'
Add-ProjectRole -AccountEmail $apiEmail -Role 'roles/aiplatform.user'
Add-ProjectRole -AccountEmail $trainingEmail -Role 'roles/bigquery.jobUser'
Add-ProjectRole -AccountEmail $trainingEmail -Role 'roles/aiplatform.user'

Invoke-Gcloud @(
    'storage', 'buckets', 'add-iam-policy-binding', "gs://$BucketName",
    '--member', "serviceAccount:$extractorEmail",
    '--role', 'roles/storage.objectCreator',
    '--quiet'
)
Invoke-Gcloud @(
    'storage', 'buckets', 'add-iam-policy-binding', "gs://$BucketName",
    '--member', "serviceAccount:$trainingEmail",
    '--role', 'roles/storage.objectCreator',
    '--quiet'
)
Invoke-Gcloud @(
    'storage', 'buckets', 'add-iam-policy-binding', "gs://$BucketName",
    '--member', "serviceAccount:$apiEmail",
    '--role', 'roles/storage.objectViewer',
    '--quiet'
)

$datasetIdentifier = '`' + $ProjectId + '`.' + $DatasetId
$trainingPrincipal = "'serviceAccount:" + $trainingEmail + "'"
$trainingDatasetGrant = 'GRANT `roles/bigquery.dataViewer` ON SCHEMA ' +
    $datasetIdentifier + ' TO ' + $trainingPrincipal
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $trainingDatasetGrant
)
$trainingPredictionsGrant = 'GRANT `roles/bigquery.dataEditor` ON TABLE ' +
    $predictionTableIdentifier + ' TO ' + $trainingPrincipal
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $trainingPredictionsGrant
)

Invoke-Gcloud @(
    'iam', 'service-accounts', 'add-iam-policy-binding', $trainingEmail,
    '--project', $ProjectId,
    '--member', "serviceAccount:$apiEmail",
    '--role', 'roles/iam.serviceAccountUser',
    '--quiet'
)
if (-not [string]::IsNullOrWhiteSpace($LocalApplicationPrincipal)) {
    Invoke-Gcloud @(
        'projects', 'add-iam-policy-binding', $ProjectId,
        '--member', $LocalApplicationPrincipal,
        '--role', 'roles/aiplatform.user',
        '--quiet'
    )
    Invoke-Gcloud @(
        'iam', 'service-accounts', 'add-iam-policy-binding', $trainingEmail,
        '--project', $ProjectId,
        '--member', $LocalApplicationPrincipal,
        '--role', 'roles/iam.serviceAccountUser',
        '--quiet'
    )
    Invoke-Gcloud @(
        'storage', 'buckets', 'add-iam-policy-binding', "gs://$BucketName",
        '--member', $LocalApplicationPrincipal,
        '--role', 'roles/storage.objectViewer',
        '--quiet'
    )
}
Invoke-Gcloud @(
    'storage', 'buckets', 'add-iam-policy-binding', "gs://$BucketName",
    '--member', "serviceAccount:$extractorEmail",
    '--role', 'roles/storage.objectViewer',
    '--quiet'
)
Invoke-Gcloud @(
    'storage', 'buckets', 'add-iam-policy-binding', "gs://$BucketName",
    '--member', "serviceAccount:$extractorEmail",
    '--role', 'roles/storage.legacyBucketReader',
    '--quiet'
)

$extractorPrincipal = "'serviceAccount:" + $extractorEmail + "'"
$extractorDatasetGrant = 'GRANT `roles/bigquery.dataEditor` ON SCHEMA ' +
    $datasetIdentifier + ' TO ' + $extractorPrincipal
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $extractorDatasetGrant
)

$apiPrincipal = "'serviceAccount:" + $apiEmail + "'"
$apiDatasetGrant = 'GRANT `roles/bigquery.dataViewer` ON SCHEMA ' +
    $datasetIdentifier + ' TO ' + $apiPrincipal
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $apiDatasetGrant
)

$apiFeedbackGrant = 'GRANT `roles/bigquery.dataEditor` ON TABLE ' +
    $feedbackTableIdentifier + ' TO ' + $apiPrincipal
Invoke-Bq @(
    'query',
    '--use_legacy_sql=false',
    '--location', $Region,
    '--project_id', $ProjectId,
    $apiFeedbackGrant
)

if ($JobImage) {
    Invoke-Gcloud @(
        'run', 'jobs', 'deploy', $JobName,
        '--project', $ProjectId,
        '--region', $Region,
        '--image', $JobImage,
        '--service-account', $extractorEmail,
        '--set-env-vars', "GOOGLE_CLOUD_PROJECT=$ProjectId,GOOGLE_CLOUD_REGION=$Region,GOOGLE_CLOUD_FIRESTORE_DATABASE=$FirestoreDatabase,GOOGLE_CLOUD_STORAGE_BUCKET=$BucketName,BIGQUERY_DATASET=$DatasetId",
        '--tasks', '1',
        '--parallelism', '1',
        '--max-retries', '1',
        '--task-timeout', '3600s',
        '--quiet'
    )

    $jobExists = $true
}

if ($jobExists) {
    Invoke-Gcloud @(
        'run', 'jobs', 'add-iam-policy-binding', $JobName,
        '--project', $ProjectId,
        '--region', $Region,
        '--member', "serviceAccount:$apiEmail",
        '--role', 'roles/run.invoker',
        '--quiet'
    )
    Invoke-Gcloud @(
        'run', 'jobs', 'add-iam-policy-binding', $JobName,
        '--project', $ProjectId,
        '--region', $Region,
        '--member', "serviceAccount:$apiEmail",
        '--role', 'roles/run.viewer',
        '--quiet'
    )
}

if ($DryRun) {
    Write-Output "Dry-run command plan generated for project '$ProjectId' in '$Region'."
} else {
    Write-Output "Provisioning configuration applied for project '$ProjectId' in '$Region'."
}
Write-Output "Storage bucket: gs://$BucketName"
Write-Output "BigQuery dataset: $ProjectId.$DatasetId"
Write-Output "Extractor identity: $extractorEmail"
Write-Output "Retention trainer identity: $trainingEmail"
Write-Output "API identity: $apiEmail"
if (-not [string]::IsNullOrWhiteSpace($LocalApplicationPrincipal)) {
    Write-Output "Local application principal: $LocalApplicationPrincipal"
}
if (-not $JobImage) {
    Write-Output "Cloud Run Job deployment was skipped. Rerun with -JobImage after publishing the job image."
}
