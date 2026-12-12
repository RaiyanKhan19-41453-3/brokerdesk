# Production Provisioning — first platform administrator

BrokerDesk ships **no default accounts and no demo data** in production. A fresh production database is empty until an operator provisions the first platform administrator with the bundled CLI, which runs inside the production image (no new host tooling, no unauthenticated web endpoint):

```bash
# 1) Build/start the production stack (DB must be reachable; migrations apply at web startup,
#    and the provisioning CLI also migrates before creating the admin).
docker compose -f docker-compose.prod.yml up --build -d

# 2) Provision the first platform administrator (one-time only).
#    The CLI refuses to run again once any platform administrator exists (exit code 2).
docker run --rm --network brokerdesk-prod_backend --entrypoint dotnet \
  -e "ConnectionStrings__DefaultConnection=Host=postgres;Port=5432;Database=<db>;Username=<user>;Password=<secret>" \
  -e "PROVISION_ADMIN_EMAIL=admin@your-agency.example" \
  -e "PROVISION_ADMIN_PASSWORD=<strong-secret>" \
  -e "PROVISION_ADMIN_NAME=Platform Administrator" \
  brokerdesk-prod-web \
  /app/provisioning/BrokerDesk.Provisioning.dll

# 3) Sign in with that email/password, then rotate the password
#    (Profile → sign out → Forgot password, or ask the CLI-provisioned admin to reset it).
```

Notes:

- Supply credentials only via environment secrets (CI secret store / orchestrator secret). The CLI never prints the password and there is **no fallback/default password**: missing/weak credentials fail with exit code 3/4, and Identity's password policy applies (≥8 chars, upper/lower/digit).
- Duplicate bootstrap is refused: the second run exits `2` with “already exists” and creates nothing. Provisioning is audit-logged (`Auth.ProvisionPlatformAdmin`, tenant-less/platform record visible only to platform administrators).
- Roles are created by the same step (idempotent), so subsequent agency/user administration works normally.
- Demo seeding is hard-off in the production compose (`Seed__DemoData=false`); verified: a fresh production database starts with 0 tenants and 0 users until provisioning.
- To create additional platform administrators later, an existing platform administrator uses Team administration (server-side role matrix); the CLI bootstrap cannot be reused for that.
