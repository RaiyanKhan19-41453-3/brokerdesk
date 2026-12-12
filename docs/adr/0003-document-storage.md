# ADR-003: Document storage on a private volume behind an interface

**Status:** Accepted (2026-12-12)

**Context.** Agencies store ID copies, signed proposals, policies, receipts and claim evidence. Files must be private, authorized per download, and auditable. A single-node Docker deployment is the v1 target.

**Decision.** `IDocumentStorage` (Application) with a filesystem implementation (`LocalDocumentStorage`, Infrastructure) rooted at `DocumentStorage:RootPath` (a Docker volume, `/data/documents` in containers) — outside the web root. Uploads are validated (extension allow-list, 10 MB cap), hashed (SHA-256 stored), and downloads are authorized (staff tenant-wide; customers only their own Customer/Policy/Claim/Quotation documents) and audit-logged.

**Consequences.** MinIO/S3 can replace the implementation without touching `DocumentService` or controllers. Path traversal is guarded (resolved path must stay under the root). Multi-replica deployments would need shared/object storage — noted in known-limitations.
