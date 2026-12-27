# PDF Forge — Azure Container Apps Deployment Guide (Preparation Only)

## Architecture Summary

- **Plan:** Azure Container Apps — Consumption (no dedicated workload profile)
- **Pod Topology:** One Container App (`pdfforge-api`) with two containers sharing a network namespace:
  - `api`: `0.5 vCPU` / `1 GiB` RAM, port `8080`
  - `gotenberg` (`gotenberg/gotenberg:9-libreoffice`): `1.5 vCPU` / `3 GiB` RAM, port `3000` (internal only)
- **Total Replica Allocation:** `2.0 vCPU` / `4.0 GiB` RAM (`8 GiB` ephemeral storage)
- **Scaling:** `minReplicas: 0` (scale-to-zero enabled), `maxReplicas: 1` (required because device rate limiting and `ActiveFileRegistry` are in-memory)
- **Ingress:** External HTTPS (`allowInsecure: false`, `targetPort: 8080`), 240-second ACA HTTP ingress timeout vs. 180-second API application deadline.

## Required Parameters Before Deployment

1. `managedEnvironmentId`: Resource ID of a Consumption-only Azure Container Apps Managed Environment.
2. `apiImage`: Built and pushed API container image (e.g., GHCR to avoid ACR Basic daily charges, or ACR if private registry is required).
3. `corsAllowedOrigins`: Explicit production web frontend origin(s), e.g. `["https://<actual-frontend-domain>"]` (no wildcard `*`).
4. `registryServer` / `registryUsername` / `registryPassword` (if using a private registry; supply password via secure parameter/secret at deploy time—never commit).
5. `forwardedHeadersKnownNetworks` (optional): Trusted VNet ingress CIDR if deployed in a VNet-integrated ACA environment.

## Pre-Deployment Cost & Budget Gate

- **Do not provision** until the Azure for Students credit balance and budget alerts are verified.
- Scale-to-zero (`minReplicas: 0`) keeps light educational testing within the ACA Consumption monthly free grant (`180,000` vCPU-s, `360,000` GiB-s, `2M` requests), **except** Azure Container Registry Basic (`~$5/month` / `~₹425/month`) if used instead of GHCR.
- Continuous `24/7` operation (`minReplicas >= 1`) at `2 vCPU / 4 GiB` would cost `~$47/month` (`~₹4,030/month`) and must **not** be enabled.
  Phase 7 Final Report: Azure Deployment Preparation Corrections

(Strictly read-only. Zero files were modified, zero tools were installed, and zero Azure resources were created or deployed.)

1. Initial and Final Git Status
   Branch & HEAD: dev_phase-1...origin/dev_phase-1 at d2697e2c0a8dfe665d3ecac9753e1dee5463ec64
   Modified & Untracked Files: Identical before and after (git status --short --branch unchanged).
2. Exact Files Inspected
   containerapp.bicep
   containerapp.parameters.example.json
   README.md
   Program.cs
   appsettings.json
   appsettings.Development.json
3. Bicep Static Review
   Verified in containerapp.bicep and containerapp.parameters.example.json:
   Resource Microsoft.App/containerApps@2024-03-01, single Container App (pdfforge-api) with api (0.5 CPU / 1Gi) and gotenberg (1.5 CPU / 3Gi), total 2 CPU / 4Gi.
   Gotenberg__BaseUrl=http://localhost:3000; external ingress on targetPort: 8080, allowInsecure: false; Gotenberg port 3000 internal-only.
   minReplicas: 0, maxReplicas: 1, no dedicated workload profile.
   Probes: api Startup (/health:8080), Readiness (/ready:8080), Liveness (/health:8080); gotenberg Startup/Readiness/Liveness (/health:3000).
   Env vars: ASPNETCORE_ENVIRONMENT=Production, ASPNETCORE_HTTP_PORTS=8080, UploadLimits__MaxFileSizeBytes=136314880, UploadLimits__MaxRequestBodySizeBytes=138412032, ConversionTimeout__RequestDeadlineSeconds=180.
   @secure() param registryPassword string = '', no hardcoded secrets, no mandatory ACR dependency.
4. CLI / Bicep Installation Status
   Get-Command az -ErrorAction SilentlyContinue -> Not installed
   Get-Command bicep -ErrorAction SilentlyContinue -> Not installed
   Manual Windows Installation (Official Microsoft Docs):
   Install Azure CLI via WinGet: winget install --exact --id Microsoft.AzureCLI (or 64-bit MSI from https://aka.ms/installazurecliwindows)
   Reopen PowerShell, then install Bicep via Azure CLI: az bicep install
   Verify: az bicep version
5. Compilation Status
   Not yet compiled (pending manual installation of Azure CLI + Bicep).
   Once installed, run only local compilation: az bicep build --file deploy/azure/containerapp.bicep
6. Forwarded-Header Investigation
   In Program.cs, ForwardedHeadersOptions preserves ASP.NET Core's loopback-only defaults (127.0.0.1 / ::1) and reads optional CIDRs from ForwardedHeaders:KnownNetworks.
   Finding: In non-VNet ACA Consumption, Envoy's internal proxy IP is dynamic and not loopback, so X-Forwarded-Proto and X-Forwarded-For are ignored. Clearing KnownProxies/KnownIPNetworks or trusting 0.0.0.0/0 is unsafe and not recommended.
   Safe options:
   VNet-integrated ACA: Supply the known ACA ingress subnet CIDR via forwardedHeadersKnownNetworks.
   Non-VNet ACA Consumption: Rely on ACA edge allowInsecure: false for HTTPS enforcement; optionally remove app.UseHttpsRedirection() in Program.cs when running behind an HTTP-only container port so Kestrel does not log a missing-HTTPS-port warning (note: Request.Scheme remains http and RemoteIpAddress remains Envoy's IP without VNet integration—this remains an explicit staging limitation).
   Optional manual edit to Program.cs (only if choosing Option 2 for non-VNet):
   In Program.cs around app.UseHttpsRedirection();, guard it with if (app.Environment.IsDevelopment()) { app.UseHttpsRedirection(); } so edge HTTPS is handled by ACA allowInsecure: false without missing-port warnings in Production.
7. Exact Manual Corrections Required for deploy/azure/README.md

Replace the contents of README.md manually with the complete documentation covering all 7 required sections:

markdown
PDF Forge — Azure Container Apps Deployment Guide (Preparation Only)
Architecture
Plan: Azure Container Apps — Consumption (no dedicated workload profile).
Pod Topology: Single Container App (pdfforge-api) with two containers sharing a network namespace:
api (.NET 10): 0.5 vCPU / 1 GiB RAM, port 8080.
gotenberg (gotenberg/gotenberg:9-libreoffice): 1.5 vCPU / 3 GiB RAM, port 3000 (internal only).
Total Replica Allocation: 2.0 vCPU / 4.0 GiB RAM (8 GiB ephemeral storage).
Internal Communication: api calls Gotenberg at http://localhost:3000.
Public Ingress: External HTTPS only (targetPort: 8080, allowInsecure: false). Gotenberg is never publicly exposed.
Prerequisites
Azure CLI (winget install --exact --id Microsoft.AzureCLI) and Bicep (az bicep install).
An existing Consumption-only Azure Container Apps Managed Environment (managedEnvironmentId).
Published api container image (apiImage).
Required parameters: managedEnvironmentId, apiImage, and corsAllowedOrigins (explicit web origin(s) before public web use).
Image Publishing
GHCR (Recommended for ₹100 budget): Public GHCR images require no registry credentials and incur $0 registry hosting cost. Private GHCR images require a read-only PAT passed via @secure() param registryPassword (never committed).
Azure Container Registry (Optional): ACR Basic costs ~$0.167–$0.252/day (~$5–$7.56/month) even when the app is scaled to zero; not required if using GHCR.
Validation (Local Compilation Only)

Run only local Bicep compilation before any deployment review:

powershell
az bicep build --file deploy/azure/containerapp.bicep

(Do not run provisioning or deployment commands without explicit cost-gate approval.)

Runtime Behavior
Scale-to-Zero & Cold Starts: minReplicas: 0 eliminates idle compute billing but introduces cold-start latency (.NET + Gotenberg/LibreOffice startup) on the first request after idle.
Single-Replica Cap: maxReplicas: 1 is required because the per-device rate limiter (5 req/min per X-Device-ID) and ActiveFileRegistry are in-memory.
Timeouts & Cancellation: ACA HTTP ingress times out at 240s; the API enforces a 180s overall request deadline (504 ProblemDetails). Cancelling the API's HTTP call to Gotenberg cleans up API temp files, though LibreOffice inside Gotenberg may finish its current operation briefly before exiting.
Networking and Security
HTTPS Ingress: External HTTPS enforced by ACA (allowInsecure: false).
Gotenberg Isolation: Port 3000 has no ingress and is reachable only on localhost inside the pod.
CORS: corsAllowedOrigins defaults to [] (no wildcard *, no credentials). Supply explicit https:// frontend origins before public web use.
Forwarded Headers Limitation: ASP.NET Core trusts loopback proxies by default. In non-VNet ACA Consumption, Envoy's dynamic IP is not trusted (X-Forwarded-Proto/X-Forwarded-For are ignored). Never set forwardedHeadersKnownNetworks to 0.0.0.0/0 or clear KnownProxies/KnownIPNetworks; use a VNet ingress subnet CIDR if trusted forwarding is required.
Cost (East US, 1 USD = ₹85 INR, Estimates Only)
ACA Consumption Rates: Active vCPU $0.000024/vCPU-s, Idle vCPU $0.000003/vCPU-s, Memory $0.000003/GiB-s, Requests $0.40/M.
Subscription-Wide Free Grants: 180,000 vCPU-s, 360,000 GiB-s, 2M requests/month (shared across the entire subscription).
Log Analytics & Egress: 5 GB/month ingestion free (31 days retention free), then $2.30/GB; 100 GB/month internet egress free.
GHCR vs. ACR: Use GHCR ($0) rather than ACR Basic (~$5–$7.56/month) to avoid idle daily charges.
Financial Safety: Azure for Students promotional credits are temporary, and budget alerts are notifications only—not hard spending caps. Do not enable minReplicas >= 1 (~$45.68–$47.42/month) or provision billable resources without explicit approval.
8. Cost Audit Corrections
   Verified Phase 6 calculations (East US, 1 USD = ₹85 INR, subscription-wide free grants):
   Scenario 1 (Scale-to-zero, 0 reqs): $0 (GHCR) / ~$5.00–$7.56/mo (₹425–₹643/mo if ACR Basic is used—idle charge outside the Container App).
   Scenario 2 (Light testing, ~10 active hrs/mo): $0 with unused subscription free grant (72k vCPU-s + 144k GiB-s < 180k/360k grant); $2.16/mo (₹184/mo) gross if free grant is exhausted elsewhere.
   Scenario 3 (100 active hrs/mo): $21.60/mo gross; $16.20/mo (₹1,377/mo) net after free grant.
   Scenario 4 (Continuous 1 replica, 100% idle, 730 hrs): $47.30/mo gross ($15.77 idle vCPU + $31.54 memory); $45.68/mo (₹3,883/mo) net after free grant.
   Scenario 5 (Continuous 1 replica, 5% active / 95% idle, 730 hrs): $52.82/mo gross ($6.31 active vCPU + $14.98 idle vCPU + $31.54 memory); $47.42/mo (₹4,031/mo) net after free grant.
9. Build and Test Results
   dotnet build: Build succeeded. 0 Warning(s), 0 Error(s)
   dotnet test .\Tests\PdfStudioApi.Tests\PdfStudioApi.Tests.csproj: Passed! - Failed: 0, Passed: 138, Skipped: 0, Total: 138, Duration: 4 s
10. Remaining Blockers
    az and bicep CLI not installed locally; az bicep build has not been executed.
    README.md requires manual documentation updates (Section 7 above).
    Non-VNet ForwardedHeaders proxy trust in ACA Consumption remains unresolved without VNet integration.
11. Classification & Exact Manual Next Steps
    Classification: NOT READY — TECHNICAL BLOCKERS REMAIN
    Manual Next Steps:
    Install Azure CLI (winget install --exact --id Microsoft.AzureCLI) and Bicep (az bicep install).
    Run az bicep build --file deploy/azure/containerapp.bicep locally to verify compilation.
    Apply the manual README.md updates (and optional UseHttpsRedirection guard in Program.cs if deploying non-VNet).
    Review cost gate and student credit balance before any staging provisioning.