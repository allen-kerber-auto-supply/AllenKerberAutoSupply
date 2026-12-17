# Allen and Kerber Auto Supply

The application uses Google Application Default Credentials (ADC) for Firestore,
Cloud Storage, and Secret Manager in every environment. No service-account key is
stored in this project.

## Development setup

1. Install the Google Cloud CLI and authenticate ADC:

   ```powershell
   gcloud auth application-default login
   gcloud auth application-default set-quota-project YOUR_PROJECT_ID
   ```

2. Ensure the authenticated account can access the configured Google Cloud
   project, Firestore database, and image bucket.

3. Set Google credentials in local configuration or environment variables:

   ```powershell
   $env:ExternalAuth__Google__ClientId="YOUR_GOOGLE_CLIENT_ID"
   $env:ExternalAuth__Google__ClientSecret="YOUR_GOOGLE_CLIENT_SECRET"
   ```

   The app automatically skips Google sign-in if either value is missing, so it will still start without live Google credentials during local development.

4. Configure these exact Google OAuth redirect URIs in the Google Cloud OAuth client:

   - Production: `https://www.allenandkerberautosupply.net/auth/google-callback`
   - Local: `https://localhost:4595/auth/google-callback`

5. Start the application:

   ```powershell
   dotnet run --project .\AllenKerberAutoSupply.csproj --launch-profile AllenKerberAutoSupply
   ```

The Google libraries automatically discover ADC. For a non-user local
credential, set `GOOGLE_APPLICATION_CREDENTIALS` to a credential file path
without committing that file.

Invoice upload reconciliation uses explicit Firestore flags. Invoice records
with `HasImages: false` are missing stored images, and `invoice_images` records
with `HasInvoice: false` are images without matching invoice records. New
invoice and image uploads update both flags and the stored image object name;
documents without an explicit false flag are not included in the missing lists.

## Frontend structure

The Angular application is organized under `ClientApp/src/app` by feature:

- `auth`: login, password changes, and access-denied views
- `invoices`: search, upload, viewer, image, and email workflows
- `sales`: navigation, new calls, scheduled calls, history, administration, and call modals
- `admin`: user administration
- `shell`: application header and root shell pieces
- `workspace`: workspace selection
- `shared`: models and theme services

The root shell is defined by `main.ts`, `app.component.html`, and
`app.component.css`. Feature components own their presentation and focused
transport services, while the root shell coordinates authentication, workspace
selection, and cross-feature navigation.

## Backend structure

Backend code is grouped by responsibility: `Repository` contains repository
contracts and implementations, `Stores` contains persistence stores,
`Services` contains application services, and `Factories`, `Mappers`,
`Normalizers`, and `Caches` contain their corresponding helpers.
The standalone `TrainingDataJob` project contains the Cloud Run Firestore
export worker; `scripts/gcp` contains PowerShell provisioning and execution
scripts for the opportunity pipeline.

## User provisioning and authorization

Both Google and email/password sign-in require a matching document in the
Firestore `users` collection. The document is keyed by the normalized
lowercase email (the store also supports an `Email` field lookup) and uses
these fields:

- `Email`: the user's email address
- `DisplayName`: the name shown after sign-in
- `PasswordHash`: an ASP.NET Identity password hash for email/password users;
  it may be empty for Google-only users
- `MustChangePassword`: when `true`, the account must replace its temporary
  password after its next email/password sign-in
- `Roles`: one or more of `InvoiceAdmin`, `InvoiceUser`,
  `CustomerInvoiceUser`, `SalesAdmin`, `SalesUser`, or `TrendsUser`

There is no public registration or access-request workflow. User documents and
password hashes can be provisioned by a user with an `InvoiceAdmin` or
`SalesAdmin` role through the **User administration** workspace. New users and
password resets receive a temporary password and must change it before accessing
protected application features. A Google
account is not granted access unless its verified email matches a provisioned
document with a recognized role.

## Customer invoice trends

Users with the `TrendsUser` role can select an inclusive date range, defaulting
to month-to-date, and aggregate trends by invoice amount or invoice count. The
Trends workspace compares the selected metric with the identical calendar range
one year earlier. Customers with invoices in either period are included, with a
zero value used when a customer is absent from one side of the comparison. Results
are sorted with the most negative percentage changes first. Select a customer in
the list to expand its details and show its graph; selecting the same customer
again hides the graph. Amount mode includes the selected customer's full invoice
history with invoice date and amount points. Count mode groups that history by
calendar month and plots the invoice count for each month. Both modes provide
hover details and spreadsheet-compatible CSV export.

The backend uses a deterministic range key and caches each selected analysis as
`trends/{key}.json` in the configured Google Cloud Storage image bucket. Storage
is checked first; when the object is missing or stale, invoice data is queried,
the result is generated, and the JSON object is replaced. Invoice counts are
retained as supporting detail, but trend direction and ordering use the selected
aggregate metric.

## Business opportunity insights: Google Cloud provisioning

The provisioning script prepares the regional foundation for the invoice and
sales-call opportunity pipeline. It enables the required APIs, creates a
uniform-access Cloud Storage bucket and BigQuery dataset in `us-south1`, creates
an extraction service account, and applies IAM bindings to the supplied API
service account (or creates a dedicated API identity when none is supplied).
It also creates the BigQuery source-mirror and export-checkpoint tables, and
configures a 90-day lifecycle for exported staging CSVs under
`opportunity-features/`, `retention-training/`,
`retention-scoring-features/`, `retention-outcomes/`, and
`opportunity-source-deltas/`. It does not create or modify the existing
Firestore database. BigQuery feature snapshots and model prediction history
remain available for training.

The ready-to-run wrapper has the project, Firestore database, training bucket,
and image names prefilled from this repository's GCP configuration. It
discovers the existing Cloud Run web-service identity and requires
`-ApiServiceName` if there is more than one service in `us-south1`. It previews
provisioning by default:

```powershell
.\scripts\gcp\run-opportunity-insights-cloud.ps1
```

After reviewing the preview, apply provisioning, build and publish the export,
training, and web images, deploy them, and run the initial export with:

```powershell
.\scripts\gcp\run-opportunity-insights-cloud.ps1 -Apply -RunExport
```

The script asks you to type `APPLY` before changing Cloud resources. To skip
the initial data export, omit `-RunExport`; start Vertex AI training from the
Sales Admin Opportunity Insights page after the export completes. If the
existing web service is not the only one in `us-south1`, provide
`-ApiServiceName NAME`; use `-ApiRegion REGION` if it is in another region.

Install the Google Cloud CLI and BigQuery CLI, authenticate with an account
authorized to enable services and manage IAM/resources in the target project,
find the existing web service identity, and review the generated commands
before applying them:

```powershell
$apiServiceAccount = gcloud run services describe YOUR_EXISTING_SERVICE `
  --project YOUR_PROJECT_ID `
  --region us-south1 `
  --format="value(spec.template.spec.serviceAccountName)"
if (-not $apiServiceAccount) { throw "Read the Cloud Run service identity and set it explicitly." }

.\scripts\gcp\provision-opportunity-insights.ps1 `
  -ProjectId YOUR_PROJECT_ID `
  -FirestoreDatabase allenkerber-invoice-database `
  -ApiServiceAccount $apiServiceAccount `
  -DryRun
```

Apply the provisioning after reviewing the dry run:

```powershell
.\scripts\gcp\provision-opportunity-insights.ps1 `
  -ProjectId YOUR_PROJECT_ID `
  -FirestoreDatabase allenkerber-invoice-database `
  -ApiServiceAccount $apiServiceAccount
```

The script defaults to bucket `YOUR_PROJECT_ID-opportunity-ml-us-south1` and
dataset `opportunity_insights`; `-BucketName` and `-DatasetId` can override
those names. It also creates the `opportunity-insights` Docker repository in
Artifact Registry, enables Cloud Build, and grants the Cloud Build default
service account writer access to that repository.

Build and publish the extraction job image after the initial provisioning.
Cloud Build avoids requiring a local Docker installation:

```powershell
.\scripts\gcp\build-opportunity-export.ps1 `
  -ProjectId YOUR_PROJECT_ID `
  -ImageTag latest

$image = "us-south1-docker.pkg.dev/YOUR_PROJECT_ID/opportunity-insights/opportunity-data-job:latest"
```

Then deploy the Cloud Run Job and grant the API identity permission to invoke
and inspect it by rerunning the provisioning script with `-JobImage $image`.
To preserve the existing Cloud Run service identity, read its configured
service account and pass that email through `-ApiServiceAccount` when running
the provisioning script:

```powershell
.\scripts\gcp\provision-opportunity-insights.ps1 `
  -ProjectId YOUR_PROJECT_ID `
  -FirestoreDatabase allenkerber-invoice-database `
  -ApiServiceAccount $apiServiceAccount `
  -JobImage $image
```

The app's existing runtime configuration may set `GoogleCloud__Region` and
`GoogleCloud__OpportunityExportJobName`; the options default to `us-south1` and
`opportunity-data-export`. Do not replace the web service identity unless its
existing Firestore, Storage, and other application permissions have also been
preserved.

To manually run an export and wait for completion:

```powershell
.\scripts\gcp\execute-opportunity-export.ps1 -ProjectId YOUR_PROJECT_ID
```

The job reads Firestore invoices, sales customers, and sales calls; it uses
customer number and exact normalized account-name matches to join records.
Ambiguous and unmatched call-account joins are counted and excluded. Its
BigQuery snapshots contain account numbers and structured metrics only. Contact
names, phone numbers, invoice numbers, and free-text call comments are excluded.
Each run appends a timestamped CSV to Cloud Storage and feature rows to the
`opportunity_feature_snapshots` BigQuery table.

The first successful export performs a full Firestore backfill into the
`opportunity_source_mirror` table. Later exports read only source documents
changed since their per-collection BigQuery checkpoints, with a 10-minute
overlap to cover retries and timestamp ties. The mirror merge is idempotent and
checkpoints advance only after the merge succeeds. Firestore invoice, sales
customer, and sales call writes stamp server-side `UpdatedAt` values; deletes
are recorded as `IsDeleted` tombstones so the mirror can remove those records.
Raw Firestore document IDs, invoice numbers, contacts, and call comments are
not stored in the mirror; source document keys are SHA-256 hashes and only the
fields required for joins and features are retained.

The export still reads the complete BigQuery mirror to rebuild historical
training examples and current scoring features, but subsequent runs avoid
rereading unchanged Firestore documents. Existing Firestore records are
included in the initial full scan without a one-time rewrite.

The same export also rebuilds `opportunity_insights.retention_training_examples`
from historical invoice and matched closed-call events. Each monthly example
uses only activity up to its cutoff and compares the latest available portion
of the 90-day period with the matching dates one calendar year earlier. The
current and prior-year windows are kept the same length, including when source
history only covers part of the earlier window. An account is included only when
it has invoices in at least three of the four trailing three-month periods at
the cutoff. This excludes irregular and long-inactive accounts while retaining
accounts that missed one recent period as possible early-warning cases. Included
accounts are labeled at risk when they have no invoice during the following 90
days. Invoice and matched-call features use the same seasonal comparison.
Cutoffs without a fully observed 90-day label window are excluded. The training
table is replaced on each run to avoid duplicating examples; the current
feature snapshot table continues to append runs.

The export also resolves earlier model predictions as outcomes become known.
For a regular account, if an export observes an invoice after scoring and within
the next 90 days, it records the corrected prediction at that export; if no
invoice has appeared, it waits until the full 90-day window ends before recording
that outcome. Predictions for accounts that did not meet the regular-activity
rule at scoring time are marked resolved without a label, so they are not reused
for training or checked on every later export. The export appends the original
prediction, numeric features, and any observed outcome to
`opportunity_insights.retention_model_predictions`. The trainer records
predictions under a stable account-and-month ID; only the latest score for that
ID is eligible for outcome resolution and training. The export appends an
outcome based on whether an invoice occurred after the scoring timestamp
through day 90, and the trainer deduplicates by that ID so repeated exports do
not multiply an example. The next training run includes observed outcomes as
ordinary labeled examples. No-invoice outcomes are deferred if invoice account
numbers or dates are missing. Account names, contact details, invoice numbers,
and call text are not stored in this table. Prediction/outcome CSV staging
objects expire after 90 days; BigQuery prediction history is retained for
ongoing training.

Check the generated example count, label balance, and cutoff span with:

```sql
SELECT
  COUNT(*) AS examples,
  COUNTIF(at_risk_90d) AS at_risk_examples,
  COUNT(DISTINCT customer_number) AS customers,
  MIN(cutoff_date) AS first_cutoff,
  MAX(cutoff_date) AS last_cutoff
FROM `YOUR_PROJECT_ID.opportunity_insights.retention_training_examples`;
```

This is a dataset sanity check, not a model-quality metric. The trainer fits
logistic regression on historical cutoffs, reserves the latest two observed
monthly cutoffs for a time-based holdout, and purges the two preceding cutoff
months so 90-day label windows do not overlap across the split. With the current
data through December 16, 2026, this is expected to train through May 2026,
purge June and July, and test August and September. Holdout metrics are an
out-of-time check, but the small number of periods can make them noisy and does
not guarantee calibrated probabilities.

After the web Cloud Run service uses the orchestrator service account, a
`SalesAdmin` can start an export from **Sales → Opportunity Insights** and
refresh its status. The same page lets a `SalesAdmin` launch and monitor a
Vertex AI retention-training job. The page refreshes job status automatically
and presents account risk probabilities separately from year-over-year activity
declines.

The training image is built and published alongside the export worker. Publish
the updated image before starting a new Vertex AI training run; a successful
job can still show historical metrics only if it ran an older trainer image:

```powershell
.\scripts\gcp\build-opportunity-export.ps1 -ProjectId YOUR_PROJECT_ID
```

Then grant the Vertex trainer and web API identities their access and deploy
the updated export worker:

```powershell
$image = "us-south1-docker.pkg.dev/YOUR_PROJECT_ID/opportunity-insights/opportunity-data-job:latest"
.\scripts\gcp\provision-opportunity-insights.ps1 `
  -ProjectId YOUR_PROJECT_ID `
  -FirestoreDatabase allenkerber-invoice-database `
  -BucketName YOUR_PIPELINE_BUCKET `
  -ApiServiceAccount YOUR_EXISTING_API_SERVICE_ACCOUNT `
  -JobImage $image
```

The application settings identify the retention-training image, dataset,
artifact bucket, and training service account. To ensure current code and data,
publish both images, update the Cloud Run export job as shown above, run a new
export, then start training from **Sales → Opportunity Insights**. Training
reads the image configured by `GoogleCloud__RetentionTrainingImage`; rerunning
an export or training job does not update an image already published to
Artifact Registry. Each export also refreshes
`retention_scoring_features` with current 90-day and same-period-last-year
account features and account names for the internal SalesAdmin review list.
Contact names, phone numbers, invoice numbers, and free-text call comments
remain excluded. The training job fits logistic regression on the training
period, evaluates it on the purged time-based holdout, then scores current
accounts meeting the regular-activity rule and adds a ranked review list with
account names, estimated probabilities, a year-over-year decline score, and
observable invoice/call activity signals. Same-period comparisons use matching
90-day windows from the current and prior year. Recorded call duration remains
in the exported data but is excluded from model features and score calculations
because it may not represent actual call length.

The list ranks Accounts with an invoice baseline in the prior-year comparison
period before accounts without one, then sorts each group by estimated risk.
**High** is the top 10% of that ordering, **Monitor** is the next 20%, and
**Lower** is the remainder. These are relative priority bands, not fixed
probability thresholds. The probability estimates the chance of no invoice in
the 90 days after scoring. Holdout ranking metrics provide an out-of-time
check, but are not a guarantee that each probability is calibrated or that the
customer will leave. Training writes the metrics, model artifact, and current ranked scores under
`retention-training-runs/`; it does not deploy a live prediction endpoint or
automatically trigger outreach. Review account context before taking retention
actions.
Training consumes Vertex AI and Cloud Storage resources and may incur charges.

During each training run, Gemini 3.8 Flash generates a business-friendly
explanation for each of the top 10 ranked accounts and every account with an
estimated 90-day inactivity risk of 99% or higher. The explanations use the
account's invoice activity, sales-call counts, and model results, and appear in
**Ranking details** alongside the exact scoring formula and feature
contributions. The request does not include invoice documents, contact details,
or free-text call comments. Gemini is called through the US multi-region
Vertex AI endpoint; the provisioning script grants the training service
account `roles/aiplatform.user`. This adds Vertex AI usage and may incur charges.
The model and endpoint can be overridden with
`GoogleCloud__OpportunityExplanationModel` and
`GoogleCloud__OpportunityExplanationLocation`.

Sales Admins can select **Not risky** beside an account to submit a human
review. The API snapshots that account's numeric features from the displayed
scoring run into `retention_training_feedback`; customer names and call text are
not stored there. These reviews are low-weight guidance in the final model,
not confirmed 90-day outcomes or proof that an account is safe. They are kept
out of historical holdout evaluation and do not force reviewed accounts to the
bottom of the ranking. Repeated predictions are compared with actual invoices
only after their full 90-day window has elapsed, so a failed prediction can
correct future model training without treating an admin review as ground truth.
Before using feedback and prediction learning, rerun
`provision-opportunity-insights.ps1` with the existing project settings so it
creates both tables and grants the API write access only to the feedback table
and the training identity write access only to the prediction table. Rebuild
and deploy the web app, extraction worker, and training image to enable the
workflow end to end.

The extraction identity receives read-only Firestore access, permission to
create and read staging objects and read bucket metadata for BigQuery loads,
and write access to the BigQuery dataset through dataset-level `GRANT`
statements. The API identity receives read access to that dataset plus
write access only to the `retention_training_feedback` table, while the
training identity receives table-level write access only to
`retention_model_predictions`, and the API also receives
permission to invoke and inspect the deployed job and use Vertex AI. Google
Cloud currently applies the
`roles/datastore.viewer` binding at project scope through the supported `gcloud`
command, so it is read-only but covers Firestore databases in the project.
Neither identity uses a downloaded service-account key.

For local web-app testing with Application Default Credentials, rerun the
provisioning script with `-LocalApplicationPrincipal 'user:YOUR_GOOGLE_ACCOUNT'`
(or `serviceAccount:YOUR_LOCAL_SERVICE_ACCOUNT` if local ADC uses a service
account). This grants the local principal Vertex AI job access, permission to
act as the trainer service account, and read access to the training artifact
bucket. The trainer service account remains the identity used by the training
job.

Provisioning and subsequent Cloud Run, BigQuery, Cloud Storage, and Vertex AI
usage may incur charges. The extraction workflow must omit contact names,
phone numbers, and unredacted call comments. Verify account matching and data
quality before using the resulting scores.
