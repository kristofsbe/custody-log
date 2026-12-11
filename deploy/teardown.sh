#!/usr/bin/env bash
# Demo teardown, run by hand after the recording (docs/deploy.md); nothing in verify or CI runs it.
# Order matters:
#   1. remove the unlocked immutability policy on the checkpoint container (else the account cannot go),
#   2. delete the resource group,
#   3. purge the soft-deleted key vault (purge protection is off for the demo vault),
#   4. check that nothing is left.
#
# Needs: a signed-in Azure CLI with rights on the resource group.
#   RESOURCE_GROUP   resource group of the deployment
#   STORAGE_ACCOUNT  storage account name (the `storage` resource)
#   KEY_VAULT        key vault name (the `vault` resource)
set -euo pipefail

: "${RESOURCE_GROUP:?set RESOURCE_GROUP}"
: "${STORAGE_ACCOUNT:?set STORAGE_ACCOUNT}"
: "${KEY_VAULT:?set KEY_VAULT}"
container="checkpoints"

echo "1/4 remove the immutability policy on $container"
etag=$(az storage container immutability-policy show \
  --resource-group "$RESOURCE_GROUP" \
  --account-name "$STORAGE_ACCOUNT" \
  --container-name "$container" \
  --query etag --output tsv)
state=$(az storage container immutability-policy show \
  --resource-group "$RESOURCE_GROUP" \
  --account-name "$STORAGE_ACCOUNT" \
  --container-name "$container" \
  --query state --output tsv)
if [ "$state" = "Locked" ]; then
  echo "the policy is locked: it cannot be removed; stop and delete nothing" >&2
  exit 1
fi
if [ -n "$etag" ]; then
  az storage container immutability-policy delete \
    --resource-group "$RESOURCE_GROUP" \
    --account-name "$STORAGE_ACCOUNT" \
    --container-name "$container" \
    --if-match "$etag" \
    --output none
fi

echo "2/4 delete the resource group"
az group delete --name "$RESOURCE_GROUP" --yes

echo "3/4 purge the soft-deleted key vault"
az keyvault purge --name "$KEY_VAULT"

echo "4/4 leftover check"
if [ "$(az group exists --name "$RESOURCE_GROUP")" = "true" ]; then
  echo "resource group still exists" >&2
  exit 1
fi
deleted=$(az keyvault list-deleted --resource-type vault --query "[?name=='$KEY_VAULT'] | length(@)" --output tsv)
if [ "$deleted" != "0" ]; then
  echo "key vault is still soft-deleted" >&2
  exit 1
fi
echo "nothing left"
