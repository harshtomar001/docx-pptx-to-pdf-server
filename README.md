# PDF Forge — Render Backend (.NET 10 + Direct LibreOffice)

Standalone Render-focused ASP.NET Core (.NET 10) backend for converting `.doc`/`.docx` and `.ppt`/`.pptx` files to PDF using headless LibreOffice (`soffice`).

## Architecture

```text
Android Client ──► Render HTTPS ──► .NET 10 API (PDFStudioController)
                                       │
                                       ▼
                             LibreOfficeConversionService
                                       │
                                       ▼
                          soffice --headless (per-request profile)
                                       │
                                       ▼
                             PDF Stream Response
```

## API Endpoints

- `POST /PDFStudio/docx-to-pdf` — Multipart form field `file` (`.doc`/`.docx`), requires `X-Device-ID` (UUID `"D"` format). Returns `application/pdf`.
- `POST /PDFStudio/pptx-to-pdf` — Multipart form field `file` (`.ppt`/`.pptx`), requires `X-Device-ID` (UUID `"D"` format). Returns `application/pdf`.
- `GET /health` — Process liveness check (`200 OK`).
- `GET /ready` — Verifies `soffice` executable availability and writable storage/profile directories (`200 OK` or `503 Service Unavailable`).

### Limits & Protections

- Max uploaded file size: `130 MiB` (`136314880` bytes)
- Max HTTP request body size: `132 MiB` (`138412032` bytes)
- Max generated PDF size: `100 MiB` (`104857600` bytes)
- Request & LibreOffice deadline: `180` seconds (`504 Gateway Timeout`)
- Rate limit: `5` conversion requests per minute per `X-Device-ID` (`429 Too Many Requests` with `Retry-After`)
- Conversion concurrency: `PermitLimit = 1`, `QueueLimit = 2`

## Required Render Environment Variables

Configured in [`render.yaml`](render.yaml) and [`Dockerfile.render`](Dockerfile.render):

- `PORT` — Injected by Render (defaults to `10000`; mapped to `ASPNETCORE_HTTP_PORTS`).
- `ASPNETCORE_ENVIRONMENT=Production`
- `LibreOffice__ExecutablePath=soffice`
- `LibreOffice__TimeoutSeconds=180`
- `LibreOffice__ProfileRootDirectory=/tmp/PdfStudioLibreOffice`
- `UploadLimits__MaxFileSizeBytes=136314880`
- `UploadLimits__MaxRequestBodySizeBytes=138412032`
- `ConversionLimits__MaxGeneratedPdfSizeBytes=104857600`
- `Concurrency__PermitLimit=1`
- `Concurrency__QueueLimit=2`
- `ConversionTimeout__RequestDeadlineSeconds=180`

## Local Docker Testing

Build the Render image:

```powershell
docker build -f Dockerfile.render -t pdfforge-render:local .
```

Run locally with Render Free-equivalent resource constraints (`512 MB` RAM, `0.1` CPU, `PORT=10000`):

```powershell
docker run --rm -p 10000:10000 --memory=512m --cpus=0.1 -e PORT=10000 pdfforge-render:local
```

Verify health & readiness:

```powershell
curl.exe -i http://localhost:10000/health
curl.exe -i http://localhost:10000/ready
```

## Resource & Conversion Limitations

- **Render Free Tier (512 MB RAM / 0.1 CPU):** Suitable for small text-based `.docx` and `.pptx` files. Large or image-heavy documents can exceed 512 MB RAM (causing an OS OOM kill of `soffice.bin` or the container) or exceed the 180-second deadline on 0.1 CPU (`504 Gateway Timeout`).
- **Ephemeral Filesystem:** Render Free uses an ephemeral filesystem; temporary uploads, converted PDFs, and LibreOffice profiles are cleaned up per request and on periodic sweeps (`TemporaryFileCleanupService`).
- **Font Rendering:** The Render image includes `fonts-liberation`, `fonts-dejavu-core`, and `fonts-noto-core`. Proprietary Microsoft fonts (e.g., Calibri, Arial) fall back to metric-compatible substitutes.
