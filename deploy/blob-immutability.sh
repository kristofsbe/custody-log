#!/usr/bin/env bash
# Demo only, run by hand after `aspire deploy` (docs/deploy.md); nothing in verify or CI runs it.
# Adds an UNLOCKED time-based retention policy to the checkpoint container: blobs cannot be changed or
# deleted for RETENTION_DAYS, but the policy itself can still be removed, so teardown can delete the
# storage account. Production locks the policy instead (docs/decisions.md); a locked policy cannot be
# removed or shortened.
#
# Needs: a signed-in Azure CLI with rights on the storage account.
#   RESOURCE_GROUP   resource group of the deployment
#   STORAGE_ACCOUNT  storage account name (the `storage` resource)
#   RETENTION_DAYS   optional, default 1
set -euo pipefail

: "${RESOURCE_GROUP:?set RESOURCE_GROUP}"
: "${STORAGE_ACCOUNT:?set STORAGE_ACCOUNT}"
retention_days="${RETENTION_DAYS:-1}"
container="checkpoints"

az storage container immutability-policy create \
  --resource-group "$RESOURCE_GROUP" \
  --account-name "$STORAGE_ACCOUNT" \
  --container-name "$container" \
  --period "$retention_days" \
  --allow-protected-append-writes false \
  --output none

# Show the state: it must read "Unlocked" for the demo.
az storage container immutability-policy show \
  --resource-group "$RESOURCE_GROUP" \
  --account-name "$STORAGE_ACCOUNT" \
  --container-name "$container" \
  --query "{state: state, days: immutabilityPeriodSinceCreationInDays}" \
  --output table
