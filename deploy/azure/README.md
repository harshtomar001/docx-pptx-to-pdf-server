# PDF Forge — Azure Container Apps Deployment Guide

This directory contains the Azure Container Apps (ACA) Consumption deployment templates for PDF Forge:

- `managed-environment.bicep`: Provisions the Log Analytics workspace and ACA Consumption Managed Environment.
- `containerapp.bicep`: Provisions the single multi-container Container App (`api` + `gotenberg` sidecar).
- `containerapp.parameters.example.json`: Example parameter file for `containerapp.bicep`.

## 1. Architecture Overview

- **Plan**: Azure Container Apps Standard (`environmentMode: 'WorkloadProfiles'`) with Consumption workload profile only (no dedicated workload profiles, no NAT Gateway, no private endpoints, no Application Gateway). Note: `terminationGracePeriodSeconds` is omitted from `containerapp.bicep`.
- **Single multi-container replica** (`minReplicas: 0`, `maxReplicas: 1`):
  - `api`: `0.5 vCPU` / `1 GiB` RAM, port `8080`, image `ghcr.io/harshtomar001/pdf-forge-api:a63aedf` (or your built GHCR tag).
  - `gotenberg`: `1.5 vCPU` / `3 GiB` RAM, port `3000` (localhost-only, not exposed externally), pinned immutable OCI index digest `gotenberg/gotenberg@sha256:688e1574bc4506aef9d4b9dafbbbbdee33f5e6e8b8684e212559675f67a38467` (Gotenberg `9.16.0`, ACA selects `linux/amd64`).
  - **Combined replica allocation**: `2.0 vCPU` / `4.0 GiB` RAM.
- **API-to-Gotenberg communication**: `Gotenberg__BaseUrl=http://localhost:3000`.
- **External ingress**: HTTPS only (`allowInsecure: false`), TLS terminated at ACA ingress, targeting `api` port `8080`.
- **Application limits**:
  - Max file size: `130 MiB` (`136314880` bytes)
  - Max request body: `132 MiB` (`138412032` bytes)
  - End-to-end request deadline: `180` seconds (below ACA's `240`-second ingress timeout)

## 2. Prerequisites & Policy Constraints

- Azure CLI (`az`) with Bicep installed (`az bicep version`).
- Registered resource providers: `Microsoft.App` and `Microsoft.OperationalInsights`.
- **Policy-allowed regions** for the current subscription:
  - `koreacentral`
  - `indonesiacentral`
  - `japaneast`
  - `eastasia`
  - `austriaeast`
- **Container registry**: Public GHCR images (`ghcr.io/...` and `gotenberg/gotenberg@...`) require no Azure Container Registry (ACR), avoiding ACR monthly cost.

## 3. Deployment Sequence

### Step 1 — Validate subscription, region, and Bicep compilation

```powershell
az account show --query "{name:name, id:id, state:state}" -o table
az bicep build --file deploy/azure/managed-environment.bicep
az bicep build --file deploy/azure/containerapp.bicep
```

### Step 2 — Create a resource group and deploy the Managed Environment

Choose one of the policy-allowed regions (for example, `indonesiacentral` for staging):

```powershell
$rg = "rg-pdfforge-staging"
$location = "indonesiacentral"

az group create --name $rg --location $location

az deployment group create `
  --resource-group $rg `
  --template-file deploy/azure/managed-environment.bicep `
  --parameters location=$location managedEnvironmentName=cae-pdfforge logAnalyticsWorkspaceName=law-pdfforge retentionInDays=31 dailyQuotaGb="0.1"
```

### Step 3 — Capture `managedEnvironmentId`

```powershell
$managedEnvId = az deployment group show `
  --resource-group $rg `
  --name managed-environment `
  --query "properties.outputs.managedEnvironmentId.value" -o tsv
```

### Step 4 — Deploy the Container App

```powershell
az deployment group create `
  --resource-group $rg `
  --template-file deploy/azure/containerapp.bicep `
  --parameters managedEnvironmentId=$managedEnvId `
  --parameters location=$location `
  --parameters apiImage="ghcr.io/harshtomar001/pdf-forge-api:<commit-sha>"
```

To allow a browser frontend origin, pass `corsAllowedOrigins='["https://your-frontend.example"]'`. Leave `corsAllowedOrigins='[]'` for Android-only clients (native mobile clients do not use browser CORS).

### Step 5 — Verify `/health` and `/ready`

```powershell
$fqdn = az containerapp show `
  --resource-group $rg `
  --name pdfforge-api `
  --query "properties.configuration.ingress.fqdn" -o tsv

curl.exe -i "https://$fqdn/health"
curl.exe -i "https://$fqdn/ready"
```

Both endpoints must return `HTTP/1.1 200 OK` (the first request after scale-to-zero may experience a cold start while the `api` and `gotenberg` containers initialize).

### Step 6 — Verify revisions, logs, failed-startup recovery, and rollback

List revisions and check provisioning/running state:

```powershell
az containerapp show `
  --resource-group $rg `
  --name pdfforge-api `
  --query "{provisioningState:properties.provisioningState, runningStatus:properties.runningStatus, latestRevision:properties.latestRevisionName, latestReady:properties.latestReadyRevisionName}" -o json

az containerapp revision list `
  --resource-group $rg `
  --name pdfforge-api `
  --query "[].{name:name, active:properties.active, health:properties.healthState, provisioning:properties.provisioningState, trafficWeight:properties.trafficWeight, created:properties.createdTime}" -o table
```

#### Log inspection

Inspect ACA system events (image pulls, probe failures, scaling) and container console logs using `az containerapp logs show`:

```powershell
# System logs (image pull errors, startup/readiness probe failures, lifecycle events)
az containerapp logs show --resource-group $rg --name pdfforge-api --type system --tail 100

# API container console logs
az containerapp logs show --resource-group $rg --name pdfforge-api --type console --container api --tail 100

# Gotenberg sidecar console logs
az containerapp logs show --resource-group $rg --name pdfforge-api --type console --container gotenberg --tail 100

# Revision- and replica-specific live streaming
az containerapp replica list --resource-group $rg --name pdfforge-api --revision <revision-name> -o table
az containerapp logs show --resource-group $rg --name pdfforge-api --type console --container api --revision <revision-name> --replica <replica-name> --follow
```

Historical logs (retained 31 days in `law-pdfforge`, capped at `0.1` GB/day) can also be queried in the Azure Portal Log Analytics blade (`ContainerAppConsoleLogs_CL` and `ContainerAppSystemLogs_CL`).

#### Failed-startup recovery

1. Check `az containerapp revision show --resource-group $rg --name pdfforge-api --revision <revision-name>` and `--type system` logs for image pull errors, startup/readiness probe failures (`/health:8080`, `/ready:8080`, `/health:3000`), or Gotenberg sidecar startup failures.
2. Inspect active container images, environment variables, and secret names (values are redacted):
   ```powershell
   az containerapp show --resource-group $rg --name pdfforge-api --query "properties.template.containers[].{name:name, image:image, env:env}" -o json
   ```
3. Recover **in place** without creating duplicate infrastructure (note that `ManagedEnvironmentCount` quota is `1` per region): fix the `apiImage`, `corsAllowedOrigins`, or parameter value and re-run `az deployment group create` targeting the same `pdfforge-api` Container App and `cae-pdfforge` Managed Environment.

#### Rollback

Two distinct rollback paths exist depending on ACA revision mode and retention:

1. **Reusing an existing healthy revision (only if retained and traffic-shifting is supported):**
   - `containerapp.bicep` deploys with `activeRevisionsMode: 'Single'`, which automatically deactivates prior revisions on new deployment. Therefore, live traffic shifting to an older revision is **not** available unless `Multiple` revision mode is enabled and the prior revision is still retained and active. Always verify `activeRevisionsMode` and `az containerapp revision list` before assuming revision-level traffic shifting is possible.
2. **Re-deploying the known previous immutable API image digest (primary rollback path under `Single` mode):**
   - Re-run `az deployment group create` with the known-good immutable `apiImage` digest while preserving the pinned Gotenberg sidecar digest.
   - Historical unauthenticated baseline digests (pre-Firebase):
     - **API:** `ghcr.io/harshtomar001/pdf-forge-api@sha256:c7d4bc22aa14fae6973b049fefc2a24d7971a5316d520c33cfbd53e680c4c4ae`
     - **Gotenberg:** `gotenberg/gotenberg@sha256:688e1574bc4506aef9d4b9dafbbbbdee33f5e6e8b8684e212559675f67a38467`
   - Any rollback involving legacy compatibility must remain bounded by an owner-approved `legacyFallbackCutoffUtc` (never unlimited anonymous access).
3. Verify `/health` and `/ready` return `HTTP/1.1 200 OK` and confirm `healthState` in `az containerapp revision list`.
4. **If the very first deployment fails** (no prior working revision exists): diagnose via `--type system` / `--type console` logs and either re-deploy a corrected `apiImage`/parameter in place or delete the `pdfforge-api` Container App (`az containerapp delete`) while keeping `cae-pdfforge` intact.

### Step 7 — Image Build, Provenance & Legacy Migration Configuration

1. **Image Build & Provenance:**
   - Build the API image exclusively from a recorded commit on the `azure-backend` branch (never `render-backend`).
   - Publish an immutable image reference to GHCR (`ghcr.io/harshtomar001/pdf-forge-api:<commit-sha>`), record the resulting `@sha256:<digest>`, and verify image-to-commit provenance before deployment.
   - Distinguish the pre-Firebase live digest (`sha256:c7d4bc22aa14fae6973b049fefc2a24d7971a5316d520c33cfbd53e680c4c4ae`) from the new Firebase-authenticated digest.
2. **Legacy Migration Configuration (`Auth__*`):**
   - `allowLegacyDeviceIdFallback` defaults to `false`; `legacyFallbackStartedAtUtc` and `legacyFallbackCutoffUtc` both default to `""` (fail-closed).
   - Existing Android clients currently send `X-Device-ID` without a Firebase bearer token; strict mode (`false`) will reject those clients with `401` until Android token integration is completed.
   - Enabling `allowLegacyDeviceIdFallback=true` requires explicit owner approval and both owner-approved ISO-8601 UTC timestamps ending in `Z`: `legacyFallbackStartedAtUtc` and `legacyFallbackCutoffUtc`. The cutoff must be after the start and no more than **30 days** later; **14 days is recommended**. The application fails closed for missing or invalid timestamps, before the start, and at or after the cutoff. Restarting the application does not change either configured timestamp.
   - Disable legacy compatibility immediately by setting `allowLegacyDeviceIdFallback=false` (or `Auth__AllowLegacyDeviceIdFallback=false`) and applying the configuration through the normal authorized deployment process.
3. **Post-Deployment Staging Validation Plan (Execute only after authorized deployment):**
   - **Infrastructure:** New revision `Healthy`, `api` + `gotenberg` running, `GET /health` (`200`), `GET /ready` (`200`), cold-start readiness observed (~34s from `minReplicas: 0`), no OIDC startup errors.
   - **Firebase Auth:** Missing token fails (`401`) in strict mode; valid Firebase JWT succeeds (`200`); expired/wrong-project/invalid JWT + valid `X-Device-ID` returns `401`; anonymous Firebase token succeeds (`200`).
   - **Legacy Migration (if enabled):** Valid `X-Device-ID` succeeds (`200`) before cutoff and fails (`401`) at/after cutoff.
   - **Rate Limits:** `5/min` per UID (`429` + `Retry-After` on 6th), independent UID partitions, `2/min` per legacy device, `10/min` global legacy cap across rotating IDs, global concurrency (`PermitLimit=1, QueueLimit=2`).
   - **Conversion Regression & Android Compatibility:** Valid small DOCX/PPTX (`200` PDF), invalid DOCX/PPTX (`400`), oversized (`413`), cleanup verified, and existing Android behavior verified under the approved legacy config.

## 4. Template Parameters

### `managed-environment.bicep`

| Parameter | Default | Description |
|---|---|---|
| `location` | `resourceGroup().location` | Policy-allowed Azure region. |
| `managedEnvironmentName` | `cae-pdfforge` | ACA Managed Environment name. |
| `logAnalyticsWorkspaceName` | `law-pdfforge` | Log Analytics workspace name. |
| `retentionInDays` | `31` | Log retention in days (`30`–`730`). |
| `dailyQuotaGb` | `"0.1"` | Daily Log Analytics ingestion cap in GB (`"-1"` for unlimited). |

### `containerapp.bicep`

| Parameter | Default | Description |
|---|---|---|
| `managedEnvironmentId` | *(required)* | Output `managedEnvironmentId` from `managed-environment.bicep`. |
| `apiImage` | *(required)* | Immutable API container image reference. |
| `gotenbergImage` | `gotenberg/gotenberg@sha256:688e1574...` | Pinned Gotenberg `9.16.0` multi-platform OCI index digest. |
| `corsAllowedOrigins` | `[]` | Allowed browser CORS origins (`https://...`). |
| `allowLegacyDeviceIdFallback` | `false` | Fail-closed legacy `X-Device-ID` toggle (requires owner approval). |
| `legacyFallbackStartedAtUtc` | `""` | Owner-approved ISO-8601 UTC `Z` start timestamp. |
| `legacyFallbackCutoffUtc` | `""` | Owner-approved ISO-8601 UTC `Z` expiration timestamp, 1–30 days after start. |
| `registryServer` / `registryUsername` / `registryPassword` | `""` | Optional private registry credentials. |

## 5. Logging & Cost Controls

- Application logging (`appsettings.json`) is configured at `Default: Information` and `Microsoft.AspNetCore: Warning`, with no request-body or document-content logging.
- `managed-environment.bicep` sets Log Analytics `retentionInDays` to `31` and `dailyQuotaGb` to `"0.1"` (100 MB/day) by default.
- **Important**: A Log Analytics daily ingestion cap (`dailyQuotaGb`) stops further log ingestion for the remainder of the UTC day once reached; it is **not** a hard Azure billing or spending cap. Monitor Azure for Students credit consumption in the Azure Portal Cost Management blade.
