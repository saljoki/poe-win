# C32 — Approved External Tool Connectors and Integration Catalog

Issue: `#128` (parent `#105`, master `#32`)

## 1. Scope and Default-Off Boundary

`Poe.Connectors` provides an opt-in, fail-closed connector catalog and gateway for owner-approved external integrations:

- **Default off:** `ConnectorFeatureOptions.Enabled` defaults to `false` and `AllowLiveConnectors` defaults to `false`. While disabled, `ListCatalog()` returns empty and every registration, entitlement, grant, query, and export entrypoint fails closed with `connector.disabled` and makes zero policy, vault, or transport calls.
- **Initial approved integration:** Only one read-only connector (`github.metadata.readonly`, targeting `https://api.github.com/repos/...` with least-privilege read scopes `metadata:read`, `issues:read`, `pull_requests:read`, `releases:read` and empty `AllowedExportDestinationIds`) is seeded in `DefaultConnectorCatalog`.
- **Additional connectors require owner confirmation:** `RegisterConnector` requires an authenticated owner principal (`ConnectorPrincipalPolicy`), `ReadOnlyOnly == true`, a canonical external HTTPS host (no loopback, IP literals, punycode `xn--`, private suffixes, userinfo, `myAko`, or `saljoki` variants), per-`Kind` invariants, `:read`-only least-privilege scopes (no write/admin/shell/email/repo/org scopes), non-`Restricted` max classification, and a valid `OwnerConnectorConfirmation`.
- **Forbidden targets (initial scope):** Production credentials, `saljoki/poe` (including `.git` suffix), `myAko` (including separator variants), arbitrary shell execution, email sending, and unapproved writes are unconditionally denied.

## 2. Security Architecture

1. **Authenticated principals (`ConnectorPrincipalPolicy`):**
   - Management operations (`RegisterConnector`, `RecordEntitlement`, `RevokeEntitlement`, `IssueGrant`, `RevokeGrant`) authenticate callers against host-populated `PrincipalBinding`s and `OwnerActorIds`.
   - `QueryAsync` and `ExportAsync` authenticate the caller before probing grants (preventing unauthenticated grant-existence oracles).
2. **Trusted-gateway secret isolation (`ISecretVaultGateway`):**
   - Official auth credentials live exclusively inside `ISecretVaultGateway` and are attached to outbound transport headers only after verifying an absolute `https` URI on default port `443`, exact `AllowedHost`, and empty `UserInfo`.
   - `ConnectorSanitizer` and `ISecretVaultGateway.ContainsVaultSecret` screen outbound filters/cursors/references, inbound raw & sanitized payloads, JSON-unescaped string values, URL-decoded values, Base64/URL-encoded vault sentinels, error codes, export bodies, and export receipts; any detected secret fails closed.
3. **Entitlement/consent + per-project & per-provider grants:**
   - `RecordEntitlement` records owner consent, terms reference, approved scopes, expiry, and deterministic `ConsentDigest`.
   - `IssueGrant` binds a grant to `(ConnectorId, ProjectId, ProviderId, AgentId, AllowedRepositories, Scopes, MaxClassification, ExpiresUtc)` under an active backing entitlement.
   - `RevokeGrant` and `RevokeEntitlement` take effect immediately; both `QueryAsync` and `ExportAsync` re-check grant and entitlement liveness before and after transport returns (TOCTOU guard).
4. **C28 Policy Engine integration (`IPolicyEngine`):**
   - `QueryAsync` enforces BOTH `AuthorizeTool` (including `ExtraFilters` in `ToolRequest.Arguments`, `InitiatedByUntrustedText`, tool-call budgets) AND `AuthorizeEgress` (with `FromProviderProcess` derived from caller role/request and matching `GrantRevision` across both checks).
   - `ExportAsync` requires explicit descriptor `AllowedExportDestinationIds` binding, a live `ConnectorGrant` + entitlement, `AuthorizeExport` (requiring an explicit digest-bound operator `ApprovalRecord`), atomic single-use consumption of `ApprovalRecord.DecisionId`, SHA-256 payload match, secret screening, linked timeout, and post-transport destination + receipt verification.
5. **Provenance, bounds, and prompt-injection defense:**
   - Pagination (`PageSize <= MaxPageSize`, strict `PageCursor`, failing closed on malformed upstream cursors) and byte ceilings (`MaxRawTransportBytes`, `MaxOutputBytes` >= `2048`) are enforced; oversized payloads either reject (`connector.payload_too_large`) or safely truncate on valid UTF-16 rune/surrogate boundaries with `Truncated = true`.
   - Inbound text is sanitized first (stripping `\r`, control chars, `UnicodeCategory.Format` bidi/zero-width chars, and Unicode Tag runes `U+E0000..U+E007F`), scanned for prompt-injection signals across raw, sanitized, and JSON-unescaped views, and wrapped in an explicit `trust: "untrusted"` JSON provenance envelope.

## 3. C27 Integration Notes and Limitations

- **C27 host mounting:** C27 mounts `ConnectorGateway` behind an explicit host feature flag, supplies the live `IPolicyEngine`, protected `ConnectorPrincipalPolicy`, real vault implementation, and owner-confirmed official transport only after owner approval.
- **Offline CI only:** All automated tests in `tests/Poe.Connectors.Tests` run exclusively against `FixtureGitHubMetadataTransport` and `FixtureSecretVaultGateway` with zero live sockets or real credentials.
- **Owner gates before live enablement:** Selecting additional connectors beyond GitHub read-only metadata, binding any export destination, enrolling official app credentials, or enabling `AllowLiveConnectors` requires explicit owner approval.
