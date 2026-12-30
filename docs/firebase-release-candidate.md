# Firebase-authenticated Azure release candidate

This guide prepares an auditable API image and matching staging parameters. The publishing workflow does not deploy to Azure.

## Release source manifest

Review and include these files in the explicitly authorized release commit:

- Application: `PdfStudioApi.csproj`, `Program.cs`, `Configuration/AuthOptions.cs`, `Security/AuthTelemetry.cs`, `appsettings.json`.
- Tests: `Tests/PdfStudioApi.Tests/FirebaseJwtAuthIntegrationTests.cs`, `ConversionConcurrencyIntegrationTests.cs`, `DeviceRateLimitIntegrationTests.cs`, `HealthCorsForwardedHeadersIntegrationTests.cs`, `RequestDeadlineIntegrationTests.cs`, and `UploadLimitIntegrationTests.cs`.
- Container build: `Dockerfile`, `packages.lock.json`.
- Test dependency lock: `Tests/PdfStudioApi.Tests/packages.lock.json`.
- Azure configuration: `deploy/azure/containerapp.bicep`, `deploy/azure/containerapp.parameters.example.json`.
- Automation and documentation: `.github/workflows/publish-api.yml`, `docs/firebase-auth-architecture.md`, and this file.

`deploy/azure/README.md` is excluded from this proposed file-level manifest because its existing worktree diff combines Firebase migration guidance with separate rollback edits. Review and separate those changes before including that file in a release commit. Do not include unrelated worktree changes merely because they are present locally.

## Build and publish controls

The `Publish PDF Forge API image` workflow runs only from `workflow_dispatch` on `azure-backend`. The validation job restores locked dependencies, builds, and tests. Its separate publish job requires validation to pass, the `publish` input to be `true`, and approval through the `ghcr-release` GitHub environment. Configure that environment with required reviewers and restrict its deployment branch to `azure-backend` before using the workflow.

The workflow restores locked NuGet dependencies, builds the API, runs the complete integration test project, then builds and publishes the API image to GHCR with the source commit SHA tag. It uses `GITHUB_TOKEN` with `packages: write`; it requires no registry password or Azure credential. BuildKit `mode=max` provenance is enabled. The publish job records source SHA, workflow run, image digest, and Bicep template SHA-256 in the run summary. There is no Azure deployment step.

Before dispatching a release, ensure GitHub Actions are enabled and the GHCR package grants this repository’s workflow access. A repository administrator must configure the `ghcr-release` environment and reviewer rules; the workflow does not assume those settings already exist. Publishing from pull requests or other branches is not configured.

## Verify the artifact

After an approved workflow run succeeds:

1. Record the source commit SHA and workflow run URL from the run summary.
2. Copy the full `sha256:` digest from the immutable image reference in the summary.
3. Inspect `ghcr.io/harshtomar001/pdf-forge-api@sha256:<digest>` with Docker Buildx and confirm the reported digest is identical. Check the image revision label and the BuildKit provenance against the workflow commit and run.
4. Record the Bicep template SHA-256 from that same run. Do not deploy a mutable tag such as `latest`; pass the full `@sha256:` reference to Azure.

No image is considered published or verified until a successful workflow run provides this evidence.

## Firebase staging parameters

For strict Firebase-authenticated staging, use the following values in `deploy/azure/containerapp.parameters.example.json` or the corresponding deployment parameters:

| Bicep parameter | Strict-mode value |
|---|---|
| `apiImage` | `ghcr.io/harshtomar001/pdf-forge-api@sha256:<verified-build-digest>` |
| `firebaseProjectId` | `pdfstudio-e6658` |
| `allowLegacyDeviceIdFallback` | `false` |
| `legacyFallbackStartedAtUtc` | `""` |
| `legacyFallbackCutoffUtc` | `""` |
| `authenticatedPermitLimitPerMinute` | `5` |
| `legacyDevicePermitLimitPerMinute` | `2` |
| `legacyGlobalPermitLimitPerMinute` | `10` |
| `preAuthIpPermitLimitPerMinute` | `30` |

Legacy compatibility is disabled in this configuration. Enabling it requires owner approval and both fixed UTC `Z` timestamps. The cutoff must be after the start and at most 30 days later; 14 days is recommended. No production migration timestamps belong in the template or example parameters.

The Bicep parameter defaults preserve the existing API/Gotenberg sidecar, resource allocations, ingress, probes, and scaling. This file describes parameters only; it does not authorize or perform deployment.
