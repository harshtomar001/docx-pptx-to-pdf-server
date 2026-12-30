# Azure Office Conversion API — Firebase JWT Authentication & Abuse-Protection Architecture

## 1. Firebase Identity Configuration
- **Firebase Project ID:** `pdfstudio-e6658` (`Auth:FirebaseProjectId`)
- **Expected Issuer (`iss`):** `https://securetoken.google.com/pdfstudio-e6658`
- **Expected Audience (`aud`):** `pdfstudio-e6658`
- **OIDC Discovery Endpoint:** `https://securetoken.google.com/pdfstudio-e6658/.well-known/openid-configuration`

## 2. Signing-Key Caching, Rotation & Token Validation
- `Microsoft.AspNetCore.Authentication.JwtBearer` (`10.0.5`) uses automatic OIDC metadata discovery (`Authority`) to retrieve the Google JWKS endpoint (`https://www.googleapis.com/service_accounts/v1/jwk/securetoken@system.gserviceaccount.com`).
- ASP.NET Core `ConfigurationManager<OpenIdConnectConfiguration>` caches signing keys in memory and automatically refreshes on `kid` changes (key rotation) or cache expiry, avoiding per-request outbound calls to Google.
- **Validation Rules:**
  - Cryptographic signature validation (`ValidateIssuerSigningKey = true`)
  - **RS256-only enforcement** (`ValidAlgorithms = [SecurityAlgorithms.RsaSha256]`)
  - Exact `iss` and `aud` match
  - Lifetime and expiration required (`ValidateLifetime = true`, `RequireExpirationTime = true`), **2-minute max `ClockSkew`**
  - Non-empty `sub` claim (used exclusively as the verified Firebase UID)
  - `iat` and `auth_time` validated against future timestamps beyond the 2-minute skew window
  - If metadata discovery fails, validation remains active and rejects requests with `401 Unauthorized`.

## 3. Revocation & Guest-User Policy Limitations
- Stateless `JwtBearer` validation does **not** invoke Firebase Admin SDK revocation checks on every request and does **not** use Firebase service-account credentials.
- **Known Limitation:** A disabled, deleted, or refresh-token-revoked Firebase account may retain access through an already-issued ID token until its 1-hour `exp` expires.
- In this phase, any cryptographically valid Firebase ID token (including `firebase.sign_in_provider == "anonymous"`) is accepted without imposing a separate guest policy.

## 4. Bounded Legacy Compatibility & Migration Window
- **Configuration Keys:**
  - `Auth__AllowLegacyDeviceIdFallback` (default: `false`; only an explicit `"true"` enables legacy mode)
  - `Auth__LegacyFallbackStartedAtUtc` (default: `""`; owner-approved ISO-8601 UTC timestamp ending in `Z`)
  - `Auth__LegacyFallbackCutoffUtc` (default: `""`; owner-approved ISO-8601 UTC expiration timestamp ending in `Z`)
- **Fail-Closed Rules:**
  - Missing, `false`, or non-boolean `AllowLegacyDeviceIdFallback` disables legacy mode.
  - Missing, malformed, or non-UTC start or cutoff timestamps disable legacy mode. Timestamps must use UTC `Z` format, cutoff must be after start, and the window may last at most 30 days.
  - Before `LegacyFallbackStartedAtUtc`, and at or after `LegacyFallbackCutoffUtc`, legacy requests receive `401 Unauthorized` even if the toggle remains `true`.
  - Requests with an `Authorization` header that fail JWT validation **always** return `401 Unauthorized` and never fall back to legacy `X-Device-ID`.
- **Migration Window:** The feature is disabled by default. Enabling it requires explicit owner approval of both start and expiration timestamps. Recommended duration is **14 days**, with a **30-day absolute maximum** from the approved start. Restarting the app does not extend the configured window. Set `Auth__AllowLegacyDeviceIdFallback=false` to disable legacy compatibility immediately. No production migration timestamps are set in repository config.

## 5. Layered Rate Limiting & Partition Keys
- **Middleware Order:** `UseExceptionHandler` -> `UseForwardedHeaders` -> `UseHttpsRedirection` (Dev only) -> `UseRouting` -> `UseCors` -> Pre-Auth IP Flood Guard -> `UseAuthentication` -> `UseAuthorization` -> Auth/Legacy Gate -> `UseRateLimiter` -> Multipart Parsing -> `MapControllers`.
- **Authenticated Requests (`firebase_jwt`):** Partitioned by verified `sub` (`uid`), **5 requests/minute** (`Auth:AuthenticatedPermitLimitPerMinute`). Untrusted `X-Device-ID` or custom UID headers cannot alter the partition.
- **Legacy Requests (`legacy_device_id`):** Partitioned by validated GUID `X-Device-ID` at **2 requests/minute** (`Auth:LegacyDevicePermitLimitPerMinute`), chained with a **global legacy cap of 10 requests/minute** (`Auth:LegacyGlobalPermitLimitPerMinute`) so rotating device IDs cannot bypass legacy capacity.
- **Secondary Pre-Auth IP Flood Guard:** **30 requests/minute** per connecting IP (`Auth:PreAuthIpPermitLimitPerMinute`) before JWT parsing.
- **Existing Protections Preserved:** Global conversion concurrency (`PermitLimit = 1`, `QueueLimit = 2`), upload limits (`130 MiB` file / `138,412,032` bytes body), and `180s` request deadline remain intact.

## 6. Azure Container Apps Forwarded-Header Trust Model
- `pdfforge-api` runs in `cae-pdfforge-std` (`vnet: null`, `external: true`, `targetPort: 8080`).
- ACA Envoy ingress appends the connecting client IP as the **rightmost** entry in `X-Forwarded-For` and overwrites `X-Forwarded-Proto`.
- `ForwardedHeadersOptions` sets `ForwardLimit = 1` with `KnownIPNetworks.Clear()` and `KnownProxies.Clear()` (because ACA Consumption proxies have dynamic IPs and container port `8080` is isolated behind ACA ingress). `ForwardLimit = 1` ensures only the rightmost Envoy-appended IP is read, ignoring spoofed left-hand `X-Forwarded-For` entries.
- IP limiting remains a secondary flood guard; Firebase `uid` is the primary rate-limit identity.

## 7. Health Checks & Observability
- `/health` and `/ready` remain unauthenticated for Azure Container Apps probes.
- `AuthTelemetry` records aggregate `pdfstudio.auth.outcomes` counts (`firebase_jwt`, `legacy_device_id`, `authentication_rejected`) without logging raw JWTs, `Authorization` headers, `X-Device-ID` values, filenames, or UIDs.

## 8. Android Integration Prerequisites & Render Fallback Security
- Android (`OfficeConversionClient.java`) must attach `Authorization: Bearer <idToken>` only after backend staging validation.
- **Critical Render Fallback Rule:** Never forward Firebase bearer tokens to `pdfforge-render-api.onrender.com` unless Render independently validates the same Firebase JWTs; never fall back to Render on `401`/`403`; and on `401` from Azure, refresh once via `getIdToken(true)` and retry Azure only.

## 9. Staging Verification & Strict-Mode Activation Prerequisites
- **Staging Verification:** Deploy `azure-backend` with owner-approved `Auth__AllowLegacyDeviceIdFallback`, `Auth__LegacyFallbackStartedAtUtc`, and `Auth__LegacyFallbackCutoffUtc`, verify `/health` & `/ready` (`200`), verify unauthenticated requests return `401` when legacy is disabled, verify valid Firebase JWT conversion (`200`), and verify `429` + `Retry-After` on >5 req/min per UID.
- **Strict-Mode Activation:** Android sends Firebase tokens reliably with `getIdToken(true)` refresh verified, Render fallback cannot leak tokens, telemetry shows >=95% `firebase_jwt` traffic for 7 consecutive days, and the approved migration cutoff has not been exceeded.
