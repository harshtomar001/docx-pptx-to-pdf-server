# PDF Forge — P0 Azure Container Apps Remediation & Implementation Plan

**Date:** 2026-12-26  
**Target Platform:** Azure Container Apps (Consumption Plan)  
**Framework:** .NET 10 / ASP.NET Core  
**Conversion Engine:** Gotenberg + LibreOffice  

---

## 1. Current Repository State

Inspected via `git status --short --branch` and `git rev-parse HEAD`:

- **Branch:** `dev_phase-1` (tracking `origin/dev_phase-1`)
- **HEAD Commit:** `d2697e2c0a8dfe665d3ecac9753e1dee5463ec64` (`feat: implement the document endpoint and implement its test.`)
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
  - `?? deployment-readiness-report.md`

---

## 2. Exact P0 Blockers

1. **Invalid ACA Consumption Plan Resource Combination:** Proposed `0.5 vCPU / 512 MiB` (API) + `1.0 vCPU / 1.0 GiB` (Gotenberg) = `1.5 vCPU / 1.5 GiB` total, which is rejected by Azure Container Apps Consumption plan validation.
2. **Ingress Timeout Mismatch:** `Program.cs` sets `HttpClient.Timeout = TimeSpan.FromMinutes(5)` (`300s`), exceeding ACA's documented **240-second** HTTP ingress timeout, with no overall request deadline covering upload, queueing, conversion, and response streaming.
3. **Configuration Discrepancies:**
   - `compose.yaml` defaults `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` to `629145600` (600 MiB) vs `138412032` (132 MiB) in `appsettings.json` and `UploadLimitsOptions.cs`.
   - `compose.yaml` sets `Gotenberg__BaseUrl=http://gotenberg:3000` (Docker Compose DNS), whereas ACA multi-container pods share a network namespace and require `http://localhost:3000`.
   - `appsettings.json` omits `Gotenberg:BaseUrl`, causing startup failure in Production unless explicitly injected via environment variables.
4. **Unverified 130 MiB End-to-End Capacity:** No real 130 MiB upload + Gotenberg/LibreOffice conversion benchmarks exist for container memory and ephemeral storage (`~260 MiB+` API disk amplification per upload before Gotenberg).

---

## 3. Azure Resource Allocation Recommendation

### Azure Container Apps Consumption Rules
In ACA Consumption plans, the **sum** of CPU and memory across all containers in a replica must match an officially supported combination:
- `0.25 vCPU` / `0.5 GiB` (ephemeral storage: `1 GiB`)
- `0.5 vCPU` / `1.0 GiB` (ephemeral storage: `2 GiB`)
- `1.0 vCPU` / `2.0 GiB` (ephemeral storage: `4 GiB`)
- `2.0 vCPU` / `4.0 GiB` (ephemeral storage: `8 GiB`)
- `4.0 vCPU` / `8.0 GiB` (available in Consumption workload profiles; ephemeral storage: `8 GiB`)

### Option Comparison

| Option | Total Pod Allocation | Suggested Split (API / Gotenberg) | Ephemeral Storage | Assessment |
|---|---|---|---|---|
| **Option A** | `1.0 vCPU` / `2.0 GiB` | API: `0.25 vCPU / 0.5 GiB` (or `0.5 / 0.75`) <br> Gotenberg: `0.75 vCPU / 1.5 GiB` (or `0.5 / 1.25`) | `4 GiB` | Tight for 130 MiB files. `0.5 GiB` leaves minimal headroom for .NET 10 runtime + Kestrel + ZipArchive + 16 MiB XML validation; `1.25–1.5 GiB` for LibreOffice risks OOMKill on complex 130 MiB PPTX files. |
| **Option B** | `2.0 vCPU` / `4.0 GiB` | API: `0.5 vCPU / 1.0 GiB` <br> Gotenberg: `1.5 vCPU / 3.0 GiB` | `8 GiB` | **Recommended starting configuration.** Gives .NET API comfortable headroom (`1.0 GiB`) for concurrent uploads/validation, gives LibreOffice `3.0 GiB` RAM and `1.5 vCPU` for faster rendering (critical to stay under 240s), and doubles ephemeral storage to `8 GiB`. |

### Architectural Considerations & Limitations
- **.NET Runtime & Multipart Processing:** Kestrel + .NET 10 + `ZipArchive` + `XmlReader` (up to `16 MiB` XML) + streaming buffers require ~150–300 MiB under load; `1.0 GiB` prevents GC thrashing/OOM.
- **Gotenberg & LibreOffice vs. Chromium:** `GotenbergConversionService` posts exclusively to `/forms/libreoffice/convert`, so Chromium is not invoked for DOC/DOCX/PPT/PPTX, though the `gotenberg:9-libreoffice` image includes Chromium binaries on disk (Chromium can be disabled via Gotenberg flags if desired to reduce idle footprint). LibreOffice memory spikes sharply on 130 MiB PPTX files with high-resolution embedded media.
- **Concurrent Requests:** With `PermitLimit = 1` and `QueueLimit = 2`, only 1 conversion runs in Gotenberg at a time, while queued requests wait in `UseRateLimiter()` before `ReadFormAsync()`.
- **Benchmarking Caveat:** Even Option B (`2.0 vCPU / 4.0 GiB`) **cannot be assumed production-ready for 130 MiB files** until the Phase 4 benchmark plan confirms peak RSS, CPU, and latency remain within bounds.

---

## 4. Synchronous vs. Asynchronous Architecture Comparison

### Exact Current Timeout Behavior
- `Program.cs` configures `client.Timeout = TimeSpan.FromMinutes(5)` (`300s`) on `GotenbergConversionService`'s `HttpClient`.
- This 300s timeout covers **only** the outbound `HttpClient.SendAsync` + response stream read to Gotenberg; it does **not** bound client upload time, concurrency-queue wait time, validation, or response streaming to the client.
- `PDFStudioController` awaits `_conversionService.Convert*Async(..., cancellationToken)` synchronously, passing `HttpContext.RequestAborted` (`cancellationToken`).
- On client disconnect or cancellation, `SendAsync` aborts, `GotenbergConversionService`'s `catch` deletes any partial `outputPdfPath`, and `PDFStudioController`'s `catch`/`finally` deletes `inputPath` and releases `ActiveFileRegistry` ownership. However, LibreOffice inside Gotenberg may continue processing briefly until it finishes or hits Gotenberg's own internal timeout.
- Because ACA HTTP ingress terminates requests at **240 seconds**, a slow 130 MiB upload + conversion can hit `504 Gateway Timeout` at the ingress while the backend is still working.

### Comparison Table

| Dimension | Option A: Bounded Synchronous (`< 240s`) | Option B: Asynchronous Job Processing |
|---|---|---|
| **API Contract** | Preserves `POST /PDFStudio/docx-to-pdf` and `pptx-to-pdf` | Requires new endpoints (`POST /jobs`, `GET /jobs/{id}`, `GET /jobs/{id}/download`) + Android & Web client changes |
| **Ingress Timeout Risk** | Mitigated only up to ~180–200s total; requests > 240s still fail | Eliminated; HTTP submit returns `202 Accepted` in seconds |
| **Durable Job State & Restart Recovery** | None; container restart aborts in-flight request and wipes ephemeral storage | Requires external durable store (Redis/DB) + shared storage (Azure Blob/Files) to survive replica restarts |
| **Duplicate Submissions** | Client retry creates a new independent request (bounded by 5/min rate limit) | Requires idempotency keys / deduplication in job store |
| **File Ownership & Cleanup** | Existing `ActiveFileRegistry` + `Response.OnCompleted` + `TemporaryFileCleanupService` | Requires TTL-based blob/file expiration and worker crash-recovery leases |
| **Worker Concurrency & Queue** | Existing in-memory `ConcurrencyLimiter` (`PermitLimit=1`, `QueueLimit=2`) | Dedicated `BackgroundService` worker + external queue (Redis/Azure Storage Queue) |
| **Azure Cost** | Lowest — single ACA Consumption app, scales to zero (`minReplicas: 0`) | Higher — requires Azure Cache for Redis + Azure Storage Account + worker lifecycle |

---

## 5. Recommended Conversion Architecture

**Recommendation for First Public Release: Option A (Bounded Synchronous Conversion)**

- **Rationale:**
  1. Preserves existing Android and Web API contracts with zero client breaking changes.
  2. Avoids introducing Redis, Blob Storage, and distributed job-recovery complexity (already scoped for future Phase 5 in `README.md`) while keeping Azure Consumption costs minimal.
  3. By enforcing a **linked `CancellationTokenSource` deadline** (e.g., `180s`–`200s` total or `180s` conversion + bounded upload/response budget) well below ACA's `240s` ingress timeout, the API fails cleanly with HTTP `504 Gateway Timeout` / `ProblemDetails` and cleans up temporary files before ACA's Envoy proxy drops the connection.
- **Upgrade Trigger to Option B:** If Phase 4 benchmarking shows real-world 130 MiB PPTX conversions or mobile uploads regularly exceed ~180 seconds, migrate to Option B (Phase 5 roadmap).

---

## 6. Configuration Discrepancies

### Configuration Source Precedence (.NET 10)
1. `appsettings.json` (base)
2. `appsettings.{ASPNETCORE_ENVIRONMENT}.json` (`appsettings.Production.json` in container; `appsettings.Development.json` locally)
3. Environment variables (`__` maps to `:`, e.g., `UploadLimits__MaxRequestBodySizeBytes` overrides `UploadLimits:MaxRequestBodySizeBytes`)
4. Command-line arguments

### Configuration Consistency Table

| Setting | `appsettings.json` | `appsettings.Development.json` | `compose.yaml` | `UploadLimitsOptions.cs` | Correct ACA Value |
|---|---|---|---|---|---|
| `UploadLimits:MaxFileSizeBytes` | `136314880` (130 MiB) | *(inherits)* | *(not set — inherits 130 MiB)* | `136314880` | `136314880` |
| `UploadLimits:MaxRequestBodySizeBytes` | `138412032` (132 MiB) | *(inherits)* | **`629145600` (600 MiB — MISMATCH)** | `138412032` | `138412032` |
| `Gotenberg:BaseUrl` | *(missing — startup fails in Prod without env var)* | `http://localhost:3000` | `http://gotenberg:3000` (valid for Compose only) | N/A (`GotenbergOptions`) | **`http://localhost:3000`** |
| `ASPNETCORE_HTTP_PORTS` | N/A | `5291` (`launchSettings.json`) | `8080` | N/A | `8080` |

---

## 7. Large-File Capacity & Benchmark Plan

### Disk Amplification & Buffering Analysis
- `FormOptions.MemoryBufferThreshold` is default (`64 KiB`), so multipart uploads > 64 KiB buffer to `/tmp` (`Path.GetTempPath()`).
- Copying to `uploadPPT`/`uploadDOC` creates a second copy (`130 MiB` in `/tmp` + `130 MiB` in `upload*` = **`~260 MiB`** in the API container).
- Gotenberg receives the streamed `130 MiB` file, writes its own temp copy, runs LibreOffice (decompressed XML/media + output PDF), and streams up to `100 MiB` (`MaxGeneratedPdfSizeBytes`) back to `convertedPDF`.
- Peak pod ephemeral disk for one 130 MiB conversion is estimated at **`~600 MiB – 1.2 GiB`**, which fits comfortably within Option B's `8 GiB` ephemeral storage limit, but requires verification.

### Benchmark Matrix (10, 50, 100, 120, 130 MiB — DOCX & PPTX)

| File Size | Metrics to Capture | Cleanup Verification | Pass Criteria |
|---|---|---|---|
| **10 MiB** (baseline) | Upload ms, Gotenberg ms, total ms, API/Gotenberg peak RSS, peak CPU, `/tmp` + storage disk, PDF size | Confirm `upload*`, `convertedPDF`, `/tmp` empty post-response | HTTP 200 valid PDF; total `< 30s`; 0 leaked files |
| **50 MiB** | Same as above | Same as above | HTTP 200 valid PDF; total `< 60s`; 0 leaked files |
| **100 MiB** | Same as above | Same as above | HTTP 200 valid PDF; total `< 120s`; peak pod RAM `< 3.0 GiB` |
| **120 MiB** | Same as above | Same as above | HTTP 200 valid PDF; total `< 150s`; peak pod RAM `< 3.2 GiB` |
| **130 MiB** (max) | Same as above + failure behavior on `130 MiB + 1B` and client disconnect | Same as above + `ActiveFileRegistry` release | HTTP 200 valid PDF `< 180s`; `130 MiB + 1B` -> HTTP 413 with 0 bytes written; disconnect cleans up all temp files |

---

## 8. Health and Readiness Implementation Plan

- **Current State:** Only `GET /PDFStudio/hello` exists; no `/health` or `/ready` endpoints exist.
- **Liveness (`GET /health`):**
  - Lightweight endpoint returning `200 OK` when the ASP.NET Core process is responsive. Must **not** call Gotenberg (so a transient Gotenberg slowness/restart does not cause ACA to kill-loop the API container).
- **Readiness (`GET /ready`):**
  - Performs a lightweight HTTP `GET` to `{Gotenberg:BaseUrl}/health` with a short timeout (e.g., `2–3s`). Returns `200 OK` when Gotenberg is healthy, or `503 Service Unavailable` when Gotenberg is still starting or unreachable.
- **Suggested ACA Probe Configuration:**
  - **Startup Probe (API):** `GET /health` on `8080`, `initialDelaySeconds: 2`, `periodSeconds: 2`, `failureThreshold: 15`.
  - **Readiness Probe (API):** `GET /ready` on `8080`, `periodSeconds: 5`, `timeoutSeconds: 4`, `failureThreshold: 3` (prevents traffic routing until Gotenberg is ready).
  - **Liveness Probe (API):** `GET /health` on `8080`, `periodSeconds: 15`, `timeoutSeconds: 3`, `failureThreshold: 3`.
  - **Gotenberg Probes:** `GET /health` on `3000` (Startup/Readiness/Liveness).

---

## 9. Forwarded Headers and HTTPS Implementation Plan

- **Current State:** `Program.cs` calls `app.UseHttpsRedirection()` without `UseForwardedHeaders()`. Behind ACA's TLS-terminating Envoy ingress, Kestrel receives HTTP on port `8080` with `X-Forwarded-Proto: https` and `X-Forwarded-For`.
- **Implementation Plan (`Program.cs`):**
  1. Register `ForwardedHeadersOptions`:
     - `ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto`
     - `KnownNetworks.Clear()` and `KnownProxies.Clear()` (required in ACA because managed ingress proxy IPs are dynamic).
  2. Call `app.UseForwardedHeaders()` **at the very top** of the middleware pipeline (before `UseExceptionHandler` / `UseHttpsRedirection` / `UseRouting`).
  3. Because ACA ingress already terminates TLS and enforces HTTPS externally, conditionally skip or remove `UseHttpsRedirection()` when running behind HTTP-only port `8080` (or rely on `X-Forwarded-Proto: https` so `Request.Scheme` is `https` and no redirect loop/warning occurs).

---

## 10. CORS Implementation Plan

- **Current State:** No CORS policy is configured in `Program.cs`. Native Android clients (OkHttp/Retrofit) are unaffected by CORS, but browser-based web frontend requests will be blocked.
- **Implementation Plan (`Program.cs` & `appsettings.json`):**
  1. Add a `Cors:AllowedOrigins` string array configuration section (empty/restricted in `appsettings.json`, explicit web frontend origin(s) in production env vars, localhost origins only in `appsettings.Development.json`).
  2. Register `builder.Services.AddCors(...)` with a named policy (e.g., `"FrontendPolicy"`):
     - `.WithOrigins(allowedOrigins)` (no wildcard `*`)
     - `.WithMethods("GET", "POST", "OPTIONS")`
     - `.WithHeaders("Content-Type", "X-Device-ID")`
     - Do **not** call `.AllowCredentials()` (not needed; avoids credentialed CORS surface).
  3. Call `app.UseCors("FrontendPolicy")` after `UseRouting()` and before `UseRateLimiter()` / `MapControllers()` so preflight `OPTIONS` requests succeed without hitting device-ID or rate-limit middleware.

---

## 11. Multi-Replica Limitations

- **In-Memory State:**
  - `AddRateLimiter` (`5 requests / minute` per `X-Device-ID` and `ConcurrencyLimiter` with `PermitLimit = 1`, `QueueLimit = 2`) is stored in-process.
  - `ActiveFileRegistry` tracks active files in-process (safe per-pod since ephemeral storage is pod-scoped).
- **Implications of `replicas > 1`:** A client sending requests across $N$ replicas effectively receives $5 \times N$ requests/minute and $N$ concurrent conversions, bypassing intended abuse and load limits.
- **Recommendation:** Set **`minReplicas: 0` (or `1`), `maxReplicas: 1`** for initial public release. Distributed Redis rate limiting becomes necessary only when horizontal scaling (`maxReplicas > 1`) is required.

---

## 12. Exact Files Requiring Future Modifications

1. [compose.yaml](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/compose.yaml) — Fix `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` default (`138412032`) and benchmark resource limits (`2.0 vCPU / 4.0 GiB` total).
2. [appsettings.json](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/appsettings.json) / [appsettings.Development.json](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/appsettings.Development.json) — Add `Cors:AllowedOrigins`, timeout options, and health-check log filtering.
3. [Program.cs](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/Program.cs) — Add `UseForwardedHeaders()`, CORS policy, `/health` & `/ready` endpoints, and bounded request/conversion timeout configuration.
4. [Controllers/Pdf_ST_Controllers.cs](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/Controllers/Pdf_ST_Controllers.cs) & [ConversionService/GotenbergConversionService.cs](file:///D:/pdf_studio_backend/c_sharp/docx_pptx_pdf_server/ConversionService/GotenbergConversionService.cs) — Enforce bounded overall request deadline (`< 240s`) with clean `504`/`ProblemDetails` timeout handling.
5. *(New in Phase 5)* ACA Bicep / YAML deployment manifest + `Tests/PdfStudioApi.Tests/` tests for `/health`, `/ready`, CORS, forwarded headers, and timeout behavior.

---

## 13. Ordered Implementation Roadmap

### Phase 1 — Resource and Deployment Configuration Corrections
- **Files:** `compose.yaml`, `appsettings.json`, `appsettings.Development.json`.
- **Changes:** Update `compose.yaml` `UPLOAD_MAX_REQUEST_BODY_SIZE_BYTES` default to `138412032`; update Compose resource limits to `2.0 vCPU / 4.0 GiB` total (`0.5/1.0` API + `1.5/3.0` Gotenberg) for local parity.
- **Tests:** `dotnet test` + `docker compose config` validation.
- **Acceptance Criteria:** Zero configuration mismatches across `appsettings.json`, `UploadLimitsOptions`, and `compose.yaml`.
- **Dependencies:** None.

### Phase 2 — Conversion Timeout Architecture
- **Files:** `Program.cs`, `Controllers/Pdf_ST_Controllers.cs`, `ConversionService/GotenbergConversionService.cs`, new/updated options class if configured.
- **Changes:** Replace unbounded `300s` Gotenberg-only timeout with a linked overall request deadline (e.g., `180s`–`200s` total) below ACA's `240s` ingress timeout; return structured `504` `ProblemDetails` with `traceId` on timeout and ensure temp file cleanup.
- **Tests:** Integration test simulating slow Gotenberg response exceeding deadline -> verifies HTTP `504`, `traceId`, cancellation propagation, and zero orphaned files.
- **Acceptance Criteria:** All synchronous requests terminate cleanly `< 240s` with complete cleanup.
- **Dependencies:** Phase 1.

### Phase 3 — Health, Readiness, HTTPS, and CORS
- **Files:** `Program.cs`, `appsettings.json`, `appsettings.Development.json`.
- **Changes:** Add `/health` (liveness) and `/ready` (Gotenberg `/health` check); configure `ForwardedHeadersOptions` + `UseForwardedHeaders()`; configure explicit `Cors:AllowedOrigins` policy.
- **Tests:** Integration tests for `/health` (`200`), `/ready` (`200` when Gotenberg up, `503` when down), `X-Forwarded-Proto: https` handling, and CORS preflight/origin enforcement.
- **Acceptance Criteria:** Probes accurately reflect pod readiness; HTTPS scheme detection and web CORS work without breaking Android clients.
- **Dependencies:** Phase 1.

### Phase 4 — Large-File and Resource Benchmarking
- **Files:** Local Docker Compose + benchmark script/test harness (outside prod code).
- **Changes:** Execute the Section 7 benchmark matrix (`10, 50, 100, 120, 130 MiB` DOCX & PPTX, plus `130 MiB + 1B` and disconnect tests) against containerized API + Gotenberg.
- **Tests:** Measure upload/conversion latency, peak RSS, CPU, `/tmp` + storage disk usage, and cleanup.
- **Acceptance Criteria:** 130 MiB DOCX and PPTX complete `< 180s` within `2.0 vCPU / 4.0 GiB` and `8 GiB` ephemeral storage with zero OOMKills and zero leaked files.
- **Dependencies:** Phases 1–3.

### Phase 5 — Azure-Specific Deployment Preparation
- **Files:** New ACA Bicep/ARM or YAML manifest (e.g., `infra/containerapp.yaml`).
- **Changes:** Define two-container pod (`0.5/1.0` API + `1.5/3.0` Gotenberg), `Gotenberg__BaseUrl=http://localhost:3000`, external HTTPS ingress (`targetPort: 8080`), Startup/Readiness/Liveness probes, `minReplicas: 0`, `maxReplicas: 1`, Log Analytics cap, and Azure budget alerts.
- **Tests:** Staging ACA deployment, live TLS check, cold-start measurement, and Android/Web E2E conversion verification.
- **Acceptance Criteria:** Gate 3 (READY) criteria satisfied in staging environment.
- **Dependencies:** Phases 1–4.

---

## 14. Risks and Acceptance Criteria

- **Key Risks:**
  - Complex 130 MiB PPTX files may exceed `180s` conversion time or `3.0 GiB` Gotenberg RAM; if benchmarks show this, either cap max upload/conversion complexity or move to Phase 5 asynchronous Redis + Blob architecture.
  - Scale-to-zero (`minReplicas: 0`) introduces cold-start latency for both .NET and LibreOffice; first request after idle may need client retry/timeout tolerance.
- **Overall Acceptance Criteria:**
  - All 5 implementation phases complete, all existing + new automated tests pass, Phase 4 130 MiB container benchmarks pass without OOM/timeout/disk leaks, and staging ACA deployment passes live E2E checks.
