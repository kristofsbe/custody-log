# Azure deployment plan

**This plan has not been deployed.** The AppHost builds and `aspire publish` generates Bicep locally. Provisioning resources incurs charges. Neither CI nor `mise run verify` deploys anything. To try the API without an Azure account, use the [local walkthrough](walkthrough.md).

Managed identities cover service access to infrastructure. The [Azure model](../app/CustodyLog.AppHost/AzurePublish.cs) does not configure a token issuer for people using the API. Before exposing the API, configure a trusted issuer, audience and signature verification for bearer tokens, map the `sub`, `unit` and `role` claims, and restrict item reads by case. Local development tokens are only for the Aspire demo.

## What gets deployed

| Resource | Purpose |
|---|---|
| Container Apps environment (`env`) and registry | Hosts the API, the worker and the provisioner job. |
| `api` container app | HTTP API, external ingress. Identity `api-identity`. |
| `worker` container app | Expiry dispatcher, consumer, recovery pass, checkpoint scheduler. Identity `worker-identity`. |
| `provisioner` container app job (manual) | Migrations and database users. Identity `provisioner-identity`, the only `db_owner`. |
| Azure SQL server and database `custody` | Ledger. Directory sign-in only. |
| Service Bus namespace, queue `handover-expiry` | Scheduled expiry messages (duplicate detection 5 min, lock 1 min, max delivery 10). |
| Storage account, container `checkpoints` | Signed checkpoints. |
| Key vault, key `checkpoint-1` (EC P-256, not exportable) | Checkpoint signing. |
| `verifier-identity` | For a verification run: blob read and `SELECT` on the ledger. |

Role assignments:

| Identity | Roles |
|---|---|
| `worker-identity` | Azure Service Bus Data Sender, Azure Service Bus Data Receiver, Storage Blob Data Contributor, Key Vault Crypto User; database role `custody_app` |
| `api-identity` | database role `custody_app` |
| `verifier-identity` | Storage Blob Data Reader; database role `custody_verifier` |
| `provisioner-identity` | `db_owner` (Aspire deployment script) |

## Before the first deploy

1. A signed-in Azure CLI on the deploying machine, with rights to create a resource group and role assignments.
2. Check the generated Bicep without deploying:
   `aspire publish --apphost app/CustodyLog.AppHost/CustodyLog.AppHost.csproj -o <dir>` (outside the repo).
3. The Azure SQL server must be able to resolve directory names for `CREATE USER ... FROM EXTERNAL PROVIDER` (a server identity with directory read rights). If it cannot, the provisioner job fails at the first `CREATE USER`; see "Open points".

## Deploy

1. `aspire deploy` from the repository root. It asks for the parameter `checkpoint-public-key`: leave it empty on the first run (the key does not exist yet). The worker then fails to start, by design: it never signs without a trusted public key.
2. Export the public key of `checkpoint-1` as PEM (`PUBLIC KEY`), for example with the key vault download command of the Azure CLI. Check it is a P-256 key.
3. `aspire deploy` again with that PEM as `checkpoint-public-key`.
4. Start the `provisioner` job once. It applies the migrations and creates the users for `api-identity`, `worker-identity` (`custody_app`) and `verifier-identity` (`custody_verifier`). To review the statements first, run the provisioner locally with `PROVISION_MODE=script` and the same principal names in `PROVISION_APP_PRINCIPALS` and `PROVISION_VERIFIER_PRINCIPALS`; it connects to nothing.
5. Restart the `api` and `worker` revisions if they started before the job finished.
6. Check database connectivity with `/health`. Confirm that a request without a token to a protected endpoint returns `401`, then test the handover with identities from the configured issuer.

## Blob immutability (demo)

After the first checkpoint exists, run `deploy/blob-immutability.sh` with `RESOURCE_GROUP` and `STORAGE_ACCOUNT` set. It adds an unlocked time-based retention policy (default 1 day) to `checkpoints`: blobs cannot be changed or deleted, but the policy can still be removed for teardown. Production locks the policy; a locked policy cannot be removed or shortened.

## Verify from a workstation

`custody verify` accepts a blob endpoint instead of a connection string and signs in with the default Azure credential:

```
custody verify \
  --sql "Server=tcp:<server>.database.windows.net,1433;Database=custody;Authentication=Active Directory Default;Encrypt=True" \
  --blob "https://<account>.blob.core.windows.net/" --container checkpoints \
  --public-key checkpoint-1=./checkpoint-1.pub.pem
```

The signed-in person needs Storage Blob Data Reader on the account and membership in `custody_verifier` (add the name to `PROVISION_VERIFIER_PRINCIPALS`).

## Teardown

Run `deploy/teardown.sh` with `RESOURCE_GROUP`, `STORAGE_ACCOUNT` and `KEY_VAULT` set. Order:

1. Remove the unlocked immutability policy on `checkpoints` (the script stops if the policy is locked).
2. Delete the resource group.
3. Purge the soft-deleted key vault (purge protection is off for the demo vault).
4. Leftover check: the resource group is gone and no soft-deleted vault of that name remains.

## Open points (need a real deploy)

- `FROM EXTERNAL PROVIDER` needs directory lookups by the SQL server. The alternative is `CREATE USER [name] WITH SID = <client id>, TYPE = E`, as Aspire's own deployment script does; not implemented.
- The API and the worker wait for the provisioner locally; in Azure the job is started by hand, so the first revisions can fail until it has run.
- The worker's checkpoint job reads the ledger with its own identity (`custody_app` has `SELECT` on the ledger); it has no separate verifier connection in Azure.
- The Service Bus duplicate detection window stays at 5 minutes (the emulator limit); Azure allows a longer window.
