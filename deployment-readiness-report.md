# PDF Forge — Azure Container Apps Deployment Readiness Audit Report

**Audit Date:** 2026-12-26  
**Target Platform:** Azure Container Apps (Consumption Plan)  
**Target Framework:** .NET 10 / ASP.NET Core  
**Conversion Engine:** Gotenberg + LibreOffice  

---

## 1. Executive Summary

### Overall Readiness Verdict
**NOT READY FOR PRODUCTION DEPLOYMENT (GATE 1 — BLOCKED)**

While the local codebase has strong foundational protections (validated upload limits, GUID-isolated storage, active-file ownership tracking, OOXML/OLE structural validation, device rate limiting, and 120 passing automated unit/integration tests), the repository has **critical P0 blockers** that prevent safe deployment to Azure Container Apps (Consumption Plan).

### Current Deployment Gate
**Gate 1 — BLOCKED**

### Most Important Blockers
1. **Invalid Azure Container Apps Consumption Plan Resource Combination (P0):** The proposed allocation (`0.5 vCPU / 512 MiB` API + `1.0 vCPU / 1.0 GiB` Gotenberg = `1.5 vCPU / 1.5 GiB` total) is **not a valid Consumption plan replica size** (Azure requires total replica resources to match supported pairs such as `1.0 vCPU / 2.0 GiB` or `2.0 vCPU / 4.0 GiB`).
2. **Ingress Timeout Mismatch (P0):** `Program.cs` configures a 5-minute (`300s`) `HttpClient` timeout to Gotenberg, which exceeds Azure Container Apps' documented **240-second** HTTP ingress timeout. Synchronous large-file conversions can time out at the ingress layer (`504`) while the server is still processing.
3. **Missing Health/Readiness Endpoints & Container Startup Coordination (P0/P1):** Neither `/health` nor `/ready` exists in the API (only `/PDFStudio/hello`), and readiness does not verify Gotenberg availability.
4. **Configuration & Compose Discrepancies (P0):**
   - `compose.yaml` defaults `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` to `629145600` (600 MiB), overriding `appsettings.json` (`138412032` / 132 MiB) if reused.
   - `compose.yaml` sets `Gotenberg__BaseUrl=http://gotenberg:3000` (Docker Compose DNS), whereas Azure Container Apps multi-container pods share a network namespace and require `http://localhost:3000`.
   - `appsettings.json` omits `Gotenberg:BaseUrl`, causing startup failure in Production unless explicitly injected via environment variable.
5. **Missing Forwarded Headers & CORS for Web Frontend (P1):** `Program.cs` calls `app.UseHttpsRedirection()` without `UseForwardedHeaders()`, and defines no CORS policy for the web frontend.
6. **Large-File Capacity Unverified (P0):** No real 130 MiB end-to-end benchmarks exist against Gotenberg + LibreOffice under container memory/ephemeral-storage constraints.

### Recommended Next Action
Remain at **Gate 1 (BLOCKED)** and execute the remediation plan in Section 12 (fixing resource sizing, ingress/timeout alignment, health/readiness probes, forwarded headers, CORS, and `compose.yaml` defaults) before provisioning Azure resources or running controlled large-file benchmarks.

---

## 2. Repository State

Inspected via `git status --short --branch` and `git log -1 --oneline`:

- **Current Branch:** `dev_phase-1` (tracking `origin/dev_phase-1`)
- **Current HEAD Commit:** `d2697e2` — `feat: implement the document endpoint and implement its test.`
- **Existing Modified Files (uncommitted, preserved):**
  - `M Configuration/UploadLimitsOptions.cs`
  - `M Controllers/Pdf_ST_Controllers.cs`
  - `M Program.cs`
  - `M Tests/PdfStudioApi.Tests/ConversionConcurrencyIntegrationTests.cs`
  - `AM Tests/PdfStudioApi.Tests/DeviceRateLimitIntegrationTests.cs`
  - `M Tests/PdfStudioApi.Tests/PDFStudioControllerTests.cs`
  - `M appsettings.json`
- **Existing Untracked Files (preserved):**
  - `?? Tests/PdfStudioApi.Tests/UploadLimitIntegrationTests.cs`

---

## 3. PASS / FAIL / NOT VERIFIED Matrix

| ID | Category | Item | Status | Evidence & File Paths | Explanation | Required Action |
|---|---|---|---|---|---|---|
| **P0-1** | Upload Limits | 130 MiB file / 132 MiB request limits in code & config | **PASS (Code & Local Tests)** | `Configuration/UploadLimitsOptions.cs`, `appsettings.json`, `Program.cs`, `Controllers/Pdf_ST_Controllers.cs`, `Tests/PdfStudioApi.Tests/UploadLimitIntegrationTests.cs` | `136314880` / `138412032` configured, validated at startup, enforced by Kestrel, `FormOptions`, and controller. Verified by 120 passing tests (including real Kestrel 413 test). | Align `compose.yaml` default env var (currently `629145600`). |
| **P0-2** | Upload Limits | `compose.yaml` consistency with 132 MiB limit | **FAIL** | `compose.yaml` (L14) | `compose.yaml` defaults `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` to `629145600` (600 MiB), silently overriding `appsettings.json` when Compose is used. | Update `compose.yaml` default to `138412032`. |
| **P0-3** | Ingress Timeout | 240s ACA ingress vs 300s Gotenberg timeout | **FAIL** | `Program.cs` (L152: `client.Timeout = TimeSpan.FromMinutes(5)`), Microsoft ACA docs | Synchronous endpoint has 300s Gotenberg timeout > 240s ACA HTTP ingress timeout, with no overall request deadline covering upload + conversion + response. | Enforce overall deadline `< 240s` (Option A) or move to async jobs (Option B). |
| **P0-4** | Large-File Upload | 130 MiB / 132 MiB end-to-end capacity & resource safety | **NOT VERIFIED** | `Program.cs`, `Controllers/Pdf_ST_Controllers.cs`, `ConversionService/GotenbergConversionService.cs` | Streaming I/O avoids full in-memory buffering in API, but real 130 MiB upload + Gotenberg/LibreOffice conversion has not been benchmarked; `/tmp` + `upload*` causes ~2x disk amplification (~260 MiB+ per request). | Execute Section 9 large-file benchmark suite in containerized environment. |
| **P0-5** | ACA Architecture | Multi-container CPU/RAM allocation (`0.5/512Mi` + `1.0/1Gi`) | **FAIL** | `compose.yaml`, Microsoft ACA Consumption docs | Total `1.5 vCPU / 1.5 GiB` is not a valid ACA Consumption plan combination (must be `1.0 vCPU / 2.0 GiB` or `2.0 vCPU / 4.0 GiB`). `512 MiB` is tight for .NET + 130 MiB concurrent requests. | Resize replica to valid ACA Consumption tier (recommended `2.0 vCPU / 4.0 GiB` total: e.g., `0.5 vCPU / 1.0 GiB` API + `1.5 vCPU / 3.0 GiB` Gotenberg, or `1.0/1.5` + `1.0/2.5`). |
| **P0-6** | ACA Architecture | Internal Gotenberg URL & non-public ingress | **FAIL (Config) / PASS (Design)** | `appsettings.json`, `appsettings.Development.json`, `compose.yaml`, `Configuration/GotenbergOptions.cs` | `appsettings.json` has no `Gotenberg:BaseUrl`; `compose.yaml` uses `http://gotenberg:3000`. In ACA pod, containers share `localhost`, so ACA requires `http://localhost:3000`. | Set `Gotenberg__BaseUrl=http://localhost:3000` in ACA deployment config; keep Gotenberg internal-only. |
| **P0-7** | Storage & Cleanup | Writable container storage & temp file cleanup | **PASS (Code & Local Tests)** | `Dockerfile` (L28), `StoragePaths.cs`, `ActiveFileRegistry.cs`, `TemporaryFileCleanupService.cs`, `Controllers/Pdf_ST_Controllers.cs` | `Dockerfile` creates `uploadPPT`, `uploadDOC`, `convertedPDF` owned by `$APP_UID`. GUID filenames, `Response.OnCompleted` + `catch` cleanup, and background cleanup service verified by unit tests. | Verify `/tmp` (ASP.NET multipart temp files) + storage directories fit within ACA ephemeral storage ceiling (4 GiB at 1 vCPU, 8 GiB at 2 vCPU). |
| **P0-8** | Security | File validation, no secrets, safe error handling & logging | **PASS (Code & Local Tests)** | `DocumentFileValidator.cs`, `PresentationFileValidator.cs`, `Program.cs`, `appsettings.json` | Strong OOXML/OLE validation (DTD prohibited, `XmlResolver = null`, entry/size caps). No committed secrets. `ProblemDetails` hides internal exceptions and preserves `traceId`. | Add non-empty CORS restriction for web frontend; monitor Log Analytics ingestion. |
| **P1-1** | Hardening | CORS configuration for web frontend | **FAIL** | `Program.cs` | No CORS policy is configured. Native Android clients are unaffected, but browser web frontend cross-origin requests will fail. | Add explicit `AddCors` / `UseCors` policy with allowed production origins (no wildcard `*` with credentials). |
| **P1-2** | Hardening | Rate limiting & concurrency limiting | **PASS (Single Replica) / NOT VERIFIED (Multi-Replica)** | `Program.cs` (L68-140), `DeviceRateLimitIntegrationTests.cs`, `ConversionConcurrencyIntegrationTests.cs` | Fixed-window per-`X-Device-ID` (5/min, `Retry-After`) + concurrency limiter (`PermitLimit=1`, `QueueLimit=2`) verified by integration tests. In-memory only: per-replica if scaled > 1, and `X-Device-ID` is client-supplied. | Keep `MaxReplicas = 1` initially or add Redis-backed distributed rate limiting before scaling out. |
| **P1-3** | Hardening | Health (`/health`) and readiness (`/ready`) probes | **FAIL** | `Program.cs`, `Controllers/Pdf_ST_Controllers.cs` | Only `/PDFStudio/hello` exists. No `/health` or `/ready` endpoints, and no Gotenberg readiness check (`/health` on port 3000). | Add `/health` (liveness) and `/ready` (checks Gotenberg `/health`), and configure ACA Startup/Liveness/Readiness probes. |
| **P1-4** | Hardening | HTTPS redirection & forwarded headers behind ACA ingress | **FAIL** | `Program.cs` (L232), `Dockerfile` (L30) | `app.UseHttpsRedirection()` is enabled without `UseForwardedHeaders()`. Container listens on HTTP 8080 behind ACA TLS-terminating Envoy proxy. | Add `UseForwardedHeaders()` (`XForwardedFor \| XForwardedProto`) and avoid unnecessary HTTPS redirect inside container behind ACA ingress. |
| **P1-5** | Hardening | Logging, trace IDs, and Log Analytics cost control | **PASS (Code)** | `Program.cs`, `appsettings.json`, `GotenbergConversionService.cs` | Structured logging with `RequestId`/traceId; no file contents or secrets logged; `Microsoft.AspNetCore` at `Warning`. | Exclude `/health` and `/ready` from verbose request logging; set Log Analytics daily cap/retention. |
| **P1-6** | Hardening | Graceful shutdown (`SIGTERM`) & restart recovery | **PASS (Code) / NOT VERIFIED (Azure)** | `Controllers/Pdf_ST_Controllers.cs`, `TemporaryFileCleanupService.cs`, `ActiveFileRegistry.cs` | `CancellationToken` cancels Gotenberg HTTP call and triggers `catch` file cleanup; ephemeral storage resets on replica restart. | Verify `terminationGracePeriodSeconds` in ACA and test container restart mid-conversion. |
| **P2-1** | Operational | Cold starts, Android-to-Azure E2E, TLS, Azure budget/alerts | **NOT VERIFIED** | N/A (requires Azure environment) | Scale-to-zero cold start (ASP.NET + Gotenberg/LibreOffice), live TLS, Android client E2E, and student/subscription budget alerts cannot be verified offline. | Execute controlled deployment test after Gate 1 blockers are resolved. |

---

## 4. Azure Architecture Assessment

### Proposed Architecture
- **Plan:** Azure Container Apps — Consumption
- **Pod Topology:** Single Container App with two containers:
  1. `.NET API` (proposed `0.5 vCPU`, `512 MiB` RAM, port `8080`)
  2. `Gotenberg` (`gotenberg/gotenberg:9-libreoffice`, proposed `1.0 vCPU`, `1.0 GiB` RAM, port `3000`)
- **Ingress:** External HTTPS ingress targeting `.NET API` port `8080`; Gotenberg has no public ingress.

### Platform Verification (Microsoft Azure Container Apps Documentation)
1. **Multi-container & Localhost Communication:** Supported. Containers in the same Container App replica share a network namespace and communicate over `localhost` (`http://localhost:3000`). Ports must be unique across containers in the pod (`8080` and `3000` do not conflict).
2. **Invalid CPU/Memory Combination (Blocker):** In the ACA Consumption plan, the **sum** of vCPU and memory across all containers in a replica must equal an officially supported combination:
   - `0.25 vCPU / 0.5 GiB`
   - `0.5 vCPU / 1.0 GiB`
   - `1.0 vCPU / 2.0 GiB`
   - `2.0 vCPU / 4.0 GiB`
   - (`4.0 vCPU / 8.0 GiB` in Consumption workload profiles)
   The proposed total (`1.5 vCPU / 1.5 GiB`) is **invalid** and will be rejected by Azure.
3. **Ephemeral Storage Limits:** Determined by total replica vCPU:
   - `<= 0.5 vCPU`: `2 GiB`
   - `<= 1.0 vCPU`: `4 GiB`
   - `> 1.0 vCPU` (e.g., `2.0 vCPU`): `8 GiB`
   Data is wiped on restart/scale-down.
4. **Ingress & Target Port:** ACA external HTTPS ingress terminates TLS at Envoy and forwards HTTP to `targetPort: 8080`. ACA ingress does not impose a low fixed body-size cap like App Gateway WAF (unless Dapr is enabled, which defaults to 4 MB—Dapr is not used here).
5. **Startup Ordering:** ACA does not guarantee container startup ordering (no `depends_on: condition: service_healthy` equivalent like Docker Compose). The `.NET API` may start accepting traffic before Gotenberg/LibreOffice is ready unless a `/ready` probe checks Gotenberg's `/health` endpoint.
6. **Scale-to-Zero & Billing:** Consumption plan bills per active vCPU-second and GiB-second (plus HTTP requests). `minReplicas: 0` minimizes idle cost (critical for student/limited budgets) at the expense of cold-start latency (Gotenberg + LibreOffice + .NET startup).

---

## 5. Timeout Architecture Assessment

### Current Implementation Findings
- `Program.cs` (L152) sets `client.Timeout = TimeSpan.FromMinutes(5)` (300 seconds) on the `GotenbergConversionService` `HttpClient`.
- This timeout applies **only** to the outbound Gotenberg HTTP call (`SendAsync` + reading response), **not** to client upload time, queueing in the concurrency limiter, validation, or response streaming.
- `PDFStudioController` awaits `_conversionService.Convert*Async(..., cancellationToken)` synchronously.
- `cancellationToken` (`HttpContext.RequestAborted`) is passed to `SendAsync` and stream reads. If the client disconnects, `SendAsync` aborts and `catch` blocks delete `inputPath` and any partial `outputPath`. However, Gotenberg/LibreOffice may continue rendering briefly server-side after the HTTP connection closes.
- **Conflict:** ACA Consumption HTTP ingress has a documented **240-second** request timeout. A 300-second conversion (or `upload + queue + conversion + download > 240s`) will be terminated by ACA ingress with HTTP `504` before `HttpClient.Timeout` fires.

### Comparison: Option A (Synchronous with Bounded Deadline) vs. Option B (Asynchronous Job Processing)

| Dimension | Option A: Synchronous (Bounded `< 240s`) | Option B: Asynchronous Job Queue |
|---|---|---|
| **Complexity** | Low — preserves existing Android/Web API contracts. | High — requires Redis/Queue, Blob/Azure Files storage, worker service, polling endpoints, and client updates. |
| **Reliability** | Moderate — any request > 240s total (slow mobile upload + large PPTX) still fails at ingress. | High — immune to 240s HTTP ingress timeout; supports retries and restart recovery. |
| **Resource Usage & Cost** | Lower — single pod, no external Redis/Storage account cost. | Higher — requires external state store (Redis) + shared storage + always-on or worker replicas. |
| **Max Practical Duration** | ~150–180s conversion (leaving 60–90s for 130 MiB mobile upload + response download within 240s). | Unlimited (minutes). |

### Recommendation
- **Short-term (Phase 1 / MVP on ACA Consumption):** Adopt **Option A** with a strict overall request cancellation budget (e.g., 180–200s total or 180s Gotenberg timeout) so the API fails fast and cleans up before ACA's 240s ingress cutoff, preserving existing Android/Web contracts and minimizing Azure cost.
- **Long-term (if 130 MiB complex PPTX conversions regularly exceed ~150s):** Adopt **Option B** (already outlined in `README.md` Phase 5) using Redis + Azure Files/Blob + background worker.

---

## 6. Large-File Capacity Assessment

### Streaming & Buffering Behavior
- **Kestrel:** `MaxRequestBodySize = 138412032` (132 MiB).
- **Multipart FormOptions:** `MultipartBodyLengthLimit = 138412032` (132 MiB). `MemoryBufferThreshold` is default (`64 KiB`), meaning uploaded parts > 64 KiB spill to `/tmp` (`Path.GetTempPath()`).
- **Controller:** Checks `file.Length > MaxFileSizeBytes` (`136314880` / 130 MiB) *before* creating `inputPath` or registering active-file ownership. Copies via `81920`-byte buffer to `uploadPPT`/`uploadDOC`.
- **Validators:** Stream ZIP entries with `81920`-byte buffer; XML entries capped at `16 MiB`; expanded size capped at `512 MiB` (DOCX) / `1024 MiB` (PPTX).
- **Gotenberg Client:** Streams input file via `StreamContent` and streams PDF response via `81920`-byte buffer (capped at `100 MiB`).

### Resource Pressure Estimates (Single & Concurrent)
1. **Single 130 MiB DOCX/PPTX Upload:**
   - **Disk:** ~130 MiB in `/tmp` (ASP.NET multipart buffer) + ~130 MiB in `uploadPPT`/`uploadDOC` = **~260 MiB** in API container, plus Gotenberg's internal `/tmp` copy + LibreOffice decompressed/rendered output (~200–500 MiB+) + up to `100 MiB` in `convertedPDF`. Total pod ephemeral disk peak: **~600 MiB – 1.0+ GiB**.
   - **Memory:** API stays relatively lean (~120–250 MiB RSS + Kestrel/GC/ZipArchive overhead), **but** Gotenberg + LibreOffice rendering a 130 MiB PPTX with high-res images/charts can easily spike **> 1.0 GiB RAM** (risking OOMKill at `1 GiB`).
2. **Two Simultaneous Requests (`PermitLimit = 1`, `QueueLimit = 2`):**
   - Queued requests wait in `UseRateLimiter()` **before** `ReadFormAsync()` and disk writes, preventing concurrent disk/Gotenberg amplification in the API. However, queued requests still hold open HTTP sockets against the 240s ingress timeout.

---

## 7. Azure Configuration Requirements

| Requirement | Required Configuration |
|---|---|
| **Container Registry** | Azure Container Registry (ACR) or GHCR holding `PdfStudioApi` image; Gotenberg from `gotenberg/gotenberg:9-libreoffice` (pin digest/tag). |
| **Pod Resource Allocation** | Valid ACA Consumption combination: recommend **`2.0 vCPU / 4.0 GiB`** total (e.g., API `0.5 vCPU / 1.0 GiB`, Gotenberg `1.5 vCPU / 3.0 GiB`) yielding `8 GiB` ephemeral storage. |
| **Ingress** | External HTTPS ingress, `targetPort: 8080`, `transport: auto` (HTTP/1.1 & HTTP/2). No ingress on Gotenberg (`3000`). |
| **Environment Variables (API)** | `ASPNETCORE_ENVIRONMENT=Production`, `ASPNETCORE_HTTP_PORTS=8080`, `Gotenberg__BaseUrl=http://localhost:3000`, `UploadLimits__MaxFileSizeBytes=136314880`, `UploadLimits__MaxRequestBodySizeBytes=138412032`. |
| **Probes (API)** | Startup/Liveness: HTTP `GET /health` on `8080`. Readiness: HTTP `GET /ready` on `8080` (verifies Gotenberg `http://localhost:3000/health`). |
| **Probes (Gotenberg)** | Startup/Liveness/Readiness: HTTP `GET /health` on `3000`. |
| **Scaling** | `minReplicas: 0` (cost control) or `1` (avoid cold starts); **`maxReplicas: 1`** initially (because rate limiter and `ActiveFileRegistry` are in-memory). |
| **Logging & Budget** | Log Analytics workspace with daily cap / 30-day retention; Azure Cost Management budget alerts. |

---

## 8. Security Assessment

1. **Strengths:**
   - Strict extension, OLE signature, OOXML required-part, ZIP entry count (`10,000`), expanded-size (`512 MiB`/`1024 MiB`), and XML safety (`DtdProcessing.Prohibit`, `XmlResolver = null`, `16 MiB` limit) protections are intact.
   - GUID filenames prevent path traversal; `TemporaryFileCleanupService` skips reparse points/symlinks.
   - No secrets committed; `ProblemDetails` strips exception details and includes `traceId`.
2. **Remaining Risks:**
   - **No CORS policy:** Web frontend cannot call the API cross-origin; must be restricted to explicit production origins.
   - **Client-controlled `X-Device-ID`:** Rate limiting relies on a client-supplied GUID header, which can be rotated by malicious clients; per-IP or authenticated rate limiting is not present.
   - **No Authentication:** Endpoints are public (intended for app clients, but exposed to internet traffic without API key/app attestation).
   - **In-memory Rate/Concurrency Limiters:** Scaling beyond 1 replica dilutes the 5 req/min limit per replica.

---

## 9. Testing Plan (Large-File & Operational Verification)

*Note: No large buffers were allocated during this read-only audit.*

| Scenario | Expected Result | Metrics / Logs to Capture | Cleanup & Pass Criteria |
|---|---|---|---|
| **10, 50, 100, 120, 130 MiB valid DOCX & PPTX** | HTTP 200 `application/pdf` | End-to-end latency, API & Gotenberg peak RSS, `/tmp` + `upload*` disk usage, HTTP status | `uploadPPT`/`uploadDOC`/`convertedPDF` & `/tmp` empty after response; all complete `< 200s`. |
| **130 MiB + 1 byte (136,314,881 bytes)** | HTTP 413 `ProblemDetails` | Response status, `traceId`, controller log | Zero bytes written to `upload*`; Gotenberg not called. |
| **Malformed multipart upload** | HTTP 400 (not 413) | Response status, exception/modelstate logs | No orphaned files; not misclassified as 413. |
| **Client disconnect during upload** | Aborted request, no 500 leak | Kestrel/controller cancellation log | `/tmp` multipart buffer and partial `upload*` file deleted. |
| **Client disconnect during conversion** | Request cancelled | `OperationCanceledException` log with `RequestId` | `inputPath` and partial `outputPath` deleted; semaphore permit released. |
| **Container restart mid-conversion** | Replica restarts cleanly | ACA container logs, startup/readiness probe timing | Ephemeral storage wiped; subsequent requests succeed. |

---

## 10. Exact Files Requiring Future Changes

1. [Program.cs](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/Program.cs):
   - Add `UseForwardedHeaders()` for `X-Forwarded-Proto` / `X-Forwarded-For` behind ACA ingress and adjust `UseHttpsRedirection()` behavior.
   - Add explicit CORS policy for the web frontend.
   - Add `/health` (liveness) and `/ready` (Gotenberg health check) endpoints.
   - Align conversion timeout / overall request deadline below ACA's 240s ingress timeout.
2. [compose.yaml](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/compose.yaml):
   - Change `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` default from `629145600` to `138412032`.
   - Align `mem_limit` / `cpus` with realistic benchmarks.
3. [appsettings.json](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/appsettings.json):
   - Consider adding a safe default or documented placeholder for `Gotenberg:BaseUrl` / `AllowedOrigins` and health-check log filtering.
4. *(New deployment artifact in future phase)*: Bicep / ARM / ACA YAML manifest defining the two-container pod, valid Consumption CPU/RAM (`2.0 vCPU / 4.0 GiB`), probes, `minReplicas`/`maxReplicas`, and environment variables.

---

## 11. Deployment Gate

### Current Gate: **Gate 1 — BLOCKED**

**Justification:**
- The proposed ACA Consumption resource allocation (`1.5 vCPU / 1.5 GiB`) is platform-invalid.
- The 5-minute Gotenberg timeout (`300s`) exceeds ACA's 240-second HTTP ingress timeout.
- `/health` and `/ready` endpoints, forwarded headers, and CORS are missing.
- `compose.yaml` retains a conflicting 600 MiB default (`629145600`).
- 130 MiB end-to-end conversion capacity against Gotenberg + LibreOffice is unverified.

---

## 12. Recommended Next Phase (Ordered Implementation Plan)

1. **Fix Configuration & Compose Discrepancies:** Update `compose.yaml` default `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` to `138412032`.
2. **Add Production Hardening in `Program.cs`:**
   - Configure `ForwardedHeadersOptions` and `UseForwardedHeaders()`.
   - Add `/health` and `/ready` (checking Gotenberg `/health`).
   - Add restricted CORS policy for the web frontend.
3. **Resolve Timeout Architecture (Option A):** Enforce a bounded overall conversion/request deadline (`<= 180–200s`) below ACA's 240s ingress timeout.
4. **Local Container Benchmarking:** Run the Section 9 large-file test plan (10 MiB to 130 MiB) using Docker Compose with `2.0 vCPU / 4.0 GiB` total limits to measure real LibreOffice/Gotenberg memory, disk, and latency.
5. **Create ACA Deployment Manifest & Deploy to Staging:** Provision ACA Consumption environment (`maxReplicas: 1`), verify HTTPS/TLS, probes, cold starts, and Android/Web E2E tests before lifting to Gate 3 (READY).
