# PDF Forge — Document Conversion Backend

A document-processing backend designed to convert Microsoft Office documents into high-quality PDF files through a scalable, reliable, and secure conversion pipeline.

The project is part of **PDF Forge**, an Android PDF utility application. Its objective is to provide reliable document conversion while exploring production-grade backend engineering, asynchronous processing, concurrency management, fault tolerance, containerization, and distributed systems.

---

## 1. Project Overview

PDF Forge Backend provides HTTP APIs that allow the Android application to upload Office documents and receive converted PDF files.

The long-term goal is to develop a production-quality document processing service capable of handling multiple concurrent conversion requests while maintaining reliability, performance, and security.

### Supported Conversion Formats

| Input Format | Output Format | Status |
|---|---|---|
| PPT | PDF | Existing implementation |
| PPTX | PDF | Existing implementation |
| DOC | PDF | Planned |
| DOCX | PDF | Planned |
| XLS | PDF | Future scope |
| XLSX | PDF | Future scope |

**Current implementation note:** PPT/PPTX conversion uses LibreOffice directly. The DOCX endpoint exists but currently contains placeholder logic. Gotenberg integration has not yet been implemented.

---

## 2. Technology Stack

### Current Technology

| Component | Technology |
|---|---|
| Backend Framework | ASP.NET Core |
| Programming Language | C# |
| Runtime | .NET 10 |
| Document Conversion | LibreOffice |
| API Communication | HTTP REST API |
| File Upload | Multipart/Form-Data |
| Development Environment | Windows |
| API Documentation | ASP.NET Core OpenAPI |

### Planned Technology

| Component | Technology |
|---|---|
| Conversion API | Gotenberg |
| Rendering Engine | LibreOffice |
| Containerization | Docker |
| HTTP Client | IHttpClientFactory |
| Background Processing | .NET BackgroundService |
| Job Queue | Redis |
| Job State Management | Redis |
| Monitoring | OpenTelemetry |
| Metrics | Prometheus |
| Visualization | Grafana |
| Automated Testing | xUnit |

**Architectural decision:** Retain ASP.NET Core as the primary backend. Gotenberg will operate as an independent document conversion service.

---

## 3. System Architecture

### Current Architecture

Android PDF Forge
|
| HTTP Multipart Request
|
v
ASP.NET Core Web API
|
v
LibreOffice Conversion Service
|
v
Generated PDF
|
v
Android PDF Forge

### Target Architecture

Android PDF Forge
|
v
ASP.NET Core API (.NET 10)
|
v
Document Conversion Service
|
v
Gotenberg (Docker Container)
|
v
LibreOffice Rendering Engine
|
v
Generated PDF
|
v
Android PDF Forge

### Future Asynchronous Architecture

Android PDF Forge
|
v
ASP.NET Core API
|
v
Redis Job Queue
|
v
Background Workers
|
v
Gotenberg
|
v
LibreOffice
|
v
PDF Storage
|
v
Android PDF Forge

The Android application will continue communicating exclusively with the ASP.NET Core API. Gotenberg and Redis will remain internal backend components.

---

# 4. API Endpoints

Base route:

`/PDFStudio`

| Method | Endpoint | Description |
|---|---|---|
| GET | `/PDFStudio/hello` | API health confirmation |
| POST | `/PDFStudio/pptx-to-pdf` | Convert PPT/PPTX into PDF |
| POST | `/PDFStudio/docx-to-pdf` | Convert DOC/DOCX into PDF |

### Request Format

Content-Type:

`multipart/form-data`

Form field:

`file`

### Expected Response

Successful conversion:

- HTTP 200
- Content-Type: application/pdf
- Generated PDF returned as a downloadable file.

Invalid request:

- HTTP 400

Conversion failure:

- Appropriate HTTP 5xx response.

The existing Android API contracts should be preserved during the conversion-engine migration.

---

# 5. Development Roadmap

The project will be developed through eight engineering phases.

Each phase has defined objectives, implementation tasks, and completion criteria.

## PHASE 1 — Existing Backend Audit and Stabilization

**Priority: P0 — Critical**

Objective:

Refactor and stabilize the existing ASP.NET Core backend before introducing additional infrastructure.

### 1.1 Code Architecture Refactoring

- [ ] Audit all existing controllers and services.
- [ ] Introduce service interfaces.
- [ ] Implement dependency injection.
- [ ] Separate controllers from business logic.
- [ ] Introduce configuration classes.
- [ ] Organize services, interfaces, models, and infrastructure.
- [ ] Remove unnecessary object instantiation inside controllers.

Suggested structure:

    PdfStudioApi/
    |
    +-- Controllers/
    |
    +-- Interfaces/
    |
    +-- Services/
    |
    +-- Models/
    |
    +-- Configuration/
    |
    +-- Infrastructure/
    |
    +-- Middleware/
    |
    +-- Program.cs
    |
    +-- appsettings.json

### 1.2 LibreOffice Service Improvements

- [ ] Remove hardcoded Windows executable paths.
- [ ] Make executable paths configurable.
- [ ] Correct asynchronous stdout/stderr handling.
- [ ] Implement proper process cancellation.
- [ ] Improve timeout handling.
- [ ] Implement reliable process termination.
- [ ] Improve conversion exception handling.
- [ ] Add structured logging.

### 1.3 File Management

- [ ] Centralize temporary-file handling.
- [ ] Use unique filenames for every conversion.
- [ ] Prevent filename collisions.
- [ ] Implement reliable cleanup.
- [ ] Handle failures during file upload.
- [ ] Handle failures during PDF generation.

### 1.4 DOCX Conversion

- [ ] Implement the existing DOCX endpoint.
- [ ] Reuse the conversion abstraction.
- [ ] Support both DOC and DOCX where applicable.
- [ ] Preserve the existing Android API contract.

### 1.5 Configuration

- [ ] Remove hardcoded values.
- [ ] Introduce configurable timeouts.
- [ ] Introduce configurable file-size limits.
- [ ] Configure conversion concurrency.
- [ ] Separate development and production settings.

### Completion Criteria

- PPT/PPTX conversion works.
- DOC/DOCX conversion works.
- Existing API contracts remain unchanged.
- Temporary files are cleaned reliably.
- Process execution is stable.
- Backend builds successfully.
- Existing Android integration passes regression tests.

---

## PHASE 2 — Gotenberg Integration

**Priority: P0 — Critical**

Objective:

Replace direct LibreOffice process invocation with Gotenberg as the document conversion service.

Official resources:

- https://github.com/gotenberg/gotenberg
- https://gotenberg.dev/docs/

### 2.1 Docker Environment

- [ ] Install Docker Desktop.
- [ ] Configure Docker for development.
- [ ] Pull and run the official Gotenberg image.
- [ ] Verify Gotenberg health.
- [ ] Configure internal networking.
- [ ] Keep Gotenberg inaccessible to unrestricted public traffic.

### 2.2 Gotenberg HTTP Integration

- [ ] Introduce a dedicated Gotenberg client.
- [ ] Use IHttpClientFactory.
- [ ] Implement multipart document uploads.
- [ ] Handle PDF responses.
- [ ] Implement request timeouts.
- [ ] Support cancellation tokens.
- [ ] Handle HTTP errors.
- [ ] Handle invalid conversion responses.
- [ ] Avoid loading unnecessarily large documents entirely into memory.

### 2.3 Conversion Service Abstraction

Introduce a conversion interface that separates the API from the conversion engine.

For example:

`IDocumentConversionService`

The controller should not know whether the underlying engine is LibreOffice, Gotenberg, or another implementation.

### 2.4 Replace Existing Conversion Logic

- [ ] Integrate Gotenberg into the conversion service.
- [ ] Replace direct LibreOffice invocation.
- [ ] Preserve existing API routes.
- [ ] Preserve Android request and response compatibility.
- [ ] Remove obsolete conversion code only after successful verification.

### 2.5 Supported Formats

- [ ] PPT → PDF
- [ ] PPTX → PDF
- [ ] DOC → PDF
- [ ] DOCX → PDF

### Completion Criteria

All four conversion formats work through Gotenberg.

The Android application requires no unnecessary changes to its existing API integration.

---

## PHASE 3 — Conversion Quality and Reliability Testing

**Priority: P0 — Critical**

Objective:

Ensure that generated PDFs preserve the original document's layout and formatting as accurately as the rendering engine allows.

### 3.1 Build a Document Testing Dataset

PPT/PPTX:

- [ ] Simple presentations.
- [ ] Presentations containing images.
- [ ] Presentations containing charts.
- [ ] Presentations containing tables.
- [ ] Presentations containing SmartArt.
- [ ] Presentations with custom fonts.
- [ ] Large presentations containing 100+ slides.

DOC/DOCX:

- [ ] Simple paragraphs.
- [ ] Complex tables.
- [ ] Merged table cells.
- [ ] Headers and footers.
- [ ] Page numbers.
- [ ] Images.
- [ ] Different page orientations.
- [ ] Custom fonts.
- [ ] Multiple sections.
- [ ] Large documents.

### 3.2 Automated Conversion Testing

- [ ] Introduce xUnit.
- [ ] Implement API integration tests.
- [ ] Test valid document uploads.
- [ ] Test corrupted documents.
- [ ] Test unsupported formats.
- [ ] Test empty files.
- [ ] Test oversized files.
- [ ] Test conversion timeouts.
- [ ] Test Gotenberg unavailability.

### 3.3 PDF Validation

Verify:

- [ ] Generated PDF exists.
- [ ] PDF can be opened.
- [ ] PDF is structurally valid.
- [ ] Expected page count is generated.
- [ ] Output file size is reasonable.
- [ ] Output is not corrupted.
- [ ] Temporary files are removed.

### 3.4 Visual Regression Testing

- [ ] Render generated PDFs into images.
- [ ] Compare generated pages against approved reference outputs.
- [ ] Detect missing images and layout differences.
- [ ] Check tables and text alignment.
- [ ] Document known rendering limitations.

### Completion Criteria

A repeatable automated test suite validates conversion functionality and detects regressions.

---

## PHASE 4 — Performance Engineering

**Priority: P1 — High**

Objective:

Improve conversion throughput and resource utilization.

### 4.1 Concurrency Management

- [ ] Introduce bounded conversion concurrency.
- [ ] Prevent uncontrolled conversion process creation.
- [ ] Implement configurable concurrency limits.
- [ ] Handle requests when capacity is exhausted.
- [ ] Measure concurrent conversion performance.

### 4.2 Performance Benchmarking

Compare:

1. Direct LibreOffice conversion.
2. Gotenberg + LibreOffice conversion.

Measure:

- [ ] Average conversion latency.
- [ ] P50 latency.
- [ ] P95 latency.
- [ ] CPU utilization.
- [ ] Memory consumption.
- [ ] Throughput.
- [ ] Failure rate.
- [ ] Concurrent conversion capacity.

### 4.3 Resource Management

- [ ] Configure maximum upload size.
- [ ] Configure conversion timeout.
- [ ] Configure maximum concurrent conversions.
- [ ] Introduce temporary storage limits.
- [ ] Configure Docker CPU limits.
- [ ] Configure Docker memory limits.

### Completion Criteria

The system has documented performance benchmarks and behaves predictably under increasing workloads.

---

## PHASE 5 — Asynchronous Job Processing with Redis

**Priority: P2 — Future Enhancement**

Objective:

Transform synchronous conversion requests into an asynchronous background-processing architecture.

This phase introduces distributed processing concepts.

### 5.1 Redis Integration

- [ ] Install Redis.
- [ ] Configure Redis connection.
- [ ] Introduce a job queue.
- [ ] Define conversion job models.
- [ ] Implement job submission.
- [ ] Implement job status tracking.

### 5.2 Background Workers

- [ ] Introduce .NET BackgroundService workers.
- [ ] Implement job consumption.
- [ ] Integrate workers with Gotenberg.
- [ ] Configure worker concurrency.
- [ ] Implement graceful shutdown.
- [ ] Handle worker failures.

### 5.3 Job Lifecycle

Introduce these states:

| Status | Description |
|---|---|
| QUEUED | Waiting for processing |
| PROCESSING | Conversion in progress |
| COMPLETED | Conversion successful |
| FAILED | Conversion unsuccessful |

### 5.4 New API Endpoints

Potential endpoints:

| Method | Endpoint | Description |
|---|---|---|
| POST | `/PDFStudio/conversions` | Submit conversion job |
| GET | `/PDFStudio/conversion-status/{jobId}` | Retrieve job status |
| GET | `/PDFStudio/conversions/{jobId}/download` | Download generated PDF |

### 5.5 Reliability

- [ ] Implement retry policies.
- [ ] Handle interrupted jobs.
- [ ] Implement idempotent job processing.
- [ ] Prevent duplicate job execution where required.
- [ ] Handle Redis unavailability.
- [ ] Define job expiration.
- [ ] Clean up expired results.
- [ ] Handle server restarts.

### Completion Criteria

Users can submit conversion jobs, receive job IDs, monitor progress, and download completed PDFs.

---

## PHASE 6 — Security Engineering

**Priority: P1 — High**

Objective:

Protect the conversion service against malicious uploads, resource exhaustion, and unauthorized access.

### 6.1 File Validation

- [ ] Validate file extensions.
- [ ] Validate MIME types.
- [ ] Validate file signatures.
- [ ] Reject empty files.
- [ ] Reject malformed documents.
- [ ] Implement configurable file-size limits.

### 6.2 API Protection

- [ ] Implement request rate limiting.
- [ ] Introduce authentication where required.
- [ ] Protect internal conversion endpoints.
- [ ] Prevent unauthorized access to generated PDFs.
- [ ] Validate job IDs and ownership.

### 6.3 Container Security

- [ ] Restrict Gotenberg network access.
- [ ] Apply Docker resource limits.
- [ ] Use restricted container permissions.
- [ ] Avoid privileged container execution.
- [ ] Restrict unnecessary outbound network access.
- [ ] Keep container images updated.

### 6.4 Storage Security

- [ ] Prevent path traversal.
- [ ] Use generated filenames.
- [ ] Restrict temporary directory access.
- [ ] Clean up abandoned files.
- [ ] Prevent unauthorized file downloads.

### Completion Criteria

The service has documented security boundaries and tested protections against common upload and processing risks.

---

## PHASE 7 — Observability and Monitoring

**Priority: P1 — High**

Objective:

Make the backend measurable and easier to debug.

### 7.1 Structured Logging

Record:

- [ ] Request ID.
- [ ] Conversion job ID.
- [ ] Input document type.
- [ ] Input file size.
- [ ] Conversion duration.
- [ ] Output file size.
- [ ] Success/failure status.
- [ ] Error category.

Avoid logging document contents or sensitive user data.

### 7.2 Metrics

Track:

- [ ] Total conversions.
- [ ] Successful conversions.
- [ ] Failed conversions.
- [ ] Average conversion time.
- [ ] P95 conversion latency.
- [ ] Active conversion workers.
- [ ] Queue length.
- [ ] CPU usage.
- [ ] Memory usage.

### 7.3 Monitoring Stack

Planned technologies:

- OpenTelemetry
- Prometheus
- Grafana

### Completion Criteria

You can inspect conversion performance, identify failures, and monitor the health of the conversion pipeline.

---

## PHASE 8 — Deployment and Production Readiness

**Priority: P1 — High**

Objective:

Prepare the complete application for deployment in a production-like environment.

### 8.1 Dockerization

- [ ] Create a Dockerfile for ASP.NET Core.
- [ ] Configure Gotenberg container.
- [ ] Configure Redis container.
- [ ] Introduce Docker Compose.
- [ ] Configure internal networking.
- [ ] Configure environment variables.
- [ ] Configure storage volumes where necessary.

### 8.2 Deployment Configuration

- [ ] Separate development and production configurations.
- [ ] Configure secrets securely.
- [ ] Configure HTTPS.
- [ ] Configure health checks.
- [ ] Configure logging.
- [ ] Configure resource limits.

### 8.3 Production Testing

- [ ] Test backend restarts.
- [ ] Test Gotenberg unavailability.
- [ ] Test Redis unavailability.
- [ ] Test worker crashes.
- [ ] Test concurrent uploads.
- [ ] Test large documents.
- [ ] Test temporary-file cleanup.
- [ ] Test complete Android-to-backend conversion workflow.

### 8.4 Documentation

- [ ] Document architecture.
- [ ] Document API endpoints.
- [ ] Document environment variables.
- [ ] Document Docker deployment.
- [ ] Document testing procedures.
- [ ] Document known limitations.

### Completion Criteria

The backend can be deployed using documented instructions and can recover gracefully from expected service failures.

---

# 6. Final Technology Architecture

The intended technology stack after completing the roadmap:

| Layer | Technology |
|---|---|
| Mobile Application | Android Java/XML |
| Backend API | ASP.NET Core / .NET 10 |
| Backend Language | C# |
| Conversion API | Gotenberg |
| Rendering Engine | LibreOffice |
| Containerization | Docker |
| Background Processing | .NET BackgroundService |
| Job Queue | Redis |
| Monitoring | OpenTelemetry |
| Metrics | Prometheus |
| Dashboard | Grafana |
| Testing | xUnit |

---

# 7. Engineering Concepts Demonstrated

The project is intended to demonstrate practical engineering knowledge beyond basic CRUD development.

| Engineering Domain | Concepts |
|---|---|
| Backend Engineering | REST APIs, dependency injection, middleware |
| Operating Systems | Process management, resource management |
| Concurrency | Bounded parallel processing, synchronization |
| Distributed Systems | Job queues, workers, retries |
| Reliability Engineering | Timeouts, cancellation, failure recovery |
| Performance Engineering | Benchmarking, throughput, latency |
| Security Engineering | File validation, isolation, rate limiting |
| DevOps | Docker, container networking |
| Observability | Logging, metrics, monitoring |
| Software Architecture | Separation of concerns, service abstraction |

---

# 8. Development Rules and Engineering Standards

The following rules should be followed throughout development.

1. Audit existing code before modifying it.
2. Never rewrite working functionality without a technical justification.
3. Preserve existing Android API contracts unless a change is explicitly approved.
4. Avoid unnecessary dependencies.
5. Use dependency injection for application services.
6. Keep configuration outside source code.
7. Use asynchronous programming appropriately.
8. Propagate cancellation tokens.
9. Implement structured error handling.
10. Write automated tests for critical functionality.
11. Validate performance claims through actual benchmarks.
12. Review every Git diff before committing.
13. Keep changes limited to the approved phase.
14. Never push changes without explicit approval.

### Phase Completion Policy

A phase is not considered complete merely because its code has been written.

It must pass:

- Build verification.
- Automated tests.
- Relevant integration tests.
- Regression testing.
- Code review.
- Git diff review.

Only then should it be committed.

---

# 9. Project Milestones

| Milestone | Description | Phase |
|---|---|---|
| M1 | Existing backend stabilized | Phase 1 |
| M2 | Gotenberg successfully integrated | Phase 2 |
| M3 | Conversion testing completed | Phase 3 |
| M4 | Performance benchmarks completed | Phase 4 |
| M5 | Redis job processing implemented | Phase 5 |
| M6 | Security improvements completed | Phase 6 |
| M7 | Monitoring and observability implemented | Phase 7 |
| M8 | Production deployment completed | Phase 8 |

---

# 10. Current Development Status

**Current phase: Phase 1 — Existing Backend Audit and Stabilization**

Based on the current repository snapshot:

| Component | Status |
|---|---|
| ASP.NET Core API | Implemented |
| .NET 10 configuration | Implemented |
| PPT/PPTX endpoint | Implemented |
| Direct LibreOffice invocation | Implemented |
| DOC/DOCX endpoint | Placeholder |
| Dependency injection for conversion | Pending |
| Robust process output handling | Pending |
| Configurable conversion settings | Pending |
| Automated tests | Pending |
| Gotenberg integration | Pending |
| Docker deployment | Pending |
| Redis job processing | Pending |
| Monitoring | Pending |

---

## 11. Project Objective

The ultimate goal is to transform PDF Forge Backend from a basic document conversion API into a reliable, scalable, observable, and secure document-processing platform.

The emphasis is not simply on integrating open-source tools.

The emphasis is on understanding and engineering:

- How document conversion engines work.
- How backend services communicate.
- How concurrent workloads are managed.
- How failures are detected and recovered.
- How processing systems are benchmarked.
- How untrusted documents are handled safely.
- How services are deployed and monitored.

**The final deliverable should be a fully tested, documented, production-oriented document conversion backend integrated with the PDF Forge Android application.**

