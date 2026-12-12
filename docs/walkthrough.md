# Hand a laptop to the evidence room

This exercise uses the local API and synthetic data. You’ll need Linux x86-64, Docker, [mise](https://mise.jdx.dev), Bash and curl. Run the commands from the repository root.

## 1. Prepare the local identities

In one terminal, install the pinned tools. Create development tokens before starting the API so it loads the local signing key.

```bash
mise install
custody_token() {
  mise exec -- dotnet user-jwts create --project app/CustodyLog.Api \
    --audience custody-log --output token --valid-for 1h "$@"
}
ANA=$(custody_token --name officer-ana)
BEN=$(custody_token --name clerk-ben --claim unit=evidence-room)
JO=$(custody_token --name clerk-jo --claim unit=evidence-room)
AUDITOR=$(custody_token --name auditor-ann --claim role=auditor)
```

In a second terminal, start the stack and leave it running.

```bash
mise run aspire:run
```

Open the dashboard URL printed by Aspire. Wait for `provisioner` to finish and for `api` and `worker` to start. In the first terminal, enter the local HTTP endpoint shown for `api`.

```bash
read -r -p 'API URL: ' API
API=${API%/}
curl -fsS "$API/health"
```

## 2. Register the item and request a transfer

Ana sends the request to a unit. Either clerk in that unit can accept it.

```bash
ITEM=$(curl -fsS "$API/items" -H "Authorization: Bearer $ANA" \
  -H 'Content-Type: application/json' \
  -d '{"description":"Laptop, grey, serial SYN-0001","caseRef":"CASE-2026-0042"}' \
  | mise exec -- jq -er .id)
HANDOVER=$(curl -fsS "$API/items/$ITEM/handovers" -H "Authorization: Bearer $ANA" \
  -H 'Content-Type: application/json' \
  -d '{"to":{"kind":"unit","id":"evidence-room"},"expiresInSeconds":3600}' \
  | mise exec -- jq -er .id)
curl -fsS "$API/items/$ITEM" -H "Authorization: Bearer $ANA" \
  | mise exec -- jq '{holder, activeHandover}'
```

The holder is still `officer-ana`. The open request names `evidence-room` and expires in one hour.

## 3. Accept the handover and check a second submission

Ben accepts. Jo submits the same request from a screen that was already open.

```bash
curl -sS -X POST "$API/handovers/$HANDOVER/accept" \
  -H "Authorization: Bearer $BEN" -w '\nHTTP %{http_code}\n'
curl -sS -X POST "$API/handovers/$HANDOVER/accept" \
  -H "Authorization: Bearer $JO" -w '\nHTTP %{http_code}\n'
```

Ben gets `200` with `"status":"accepted"`. Jo gets `409` with `"resolution":"accepted"`. To exercise simultaneous submissions instead, run [double-accept](../proof/scenarios/DoubleAccept.cs) with `mise run proof double-accept --seed 1`.

## 4. Read the history

```bash
curl -fsS "$API/items/$ITEM/history" -H "Authorization: Bearer $BEN" \
  | mise exec -- jq '{periods, events: [.entries[] | {seq, kind, actor}]}'
curl -fsS "$API/ledger/head" -H "Authorization: Bearer $AUDITOR" | mise exec -- jq .
```

There are two custody periods and three events for the laptop. On an empty database, this is the whole ledger.

| Sequence | Event | Actor |
| --- | --- | --- |
| 1 | `ItemRegistered` | `officer-ana` |
| 2 | `HandoverRequested` | `officer-ana` |
| 3 | `HandoverAccepted` | `clerk-ben` |

## 5. Verify the ledger independently

In the Aspire dashboard, open the worker’s environment variables. Copy the read-only SQL connection from `ConnectionStrings__Verifier` and the Azurite connection from `CHECKPOINTS_CONNECTIONSTRING` into the hidden prompts below. Keep these values private.

```bash
read -rs -p 'Verifier SQL connection: ' CUSTODY_SQL
echo
read -rs -p 'Azurite connection: ' CUSTODY_BLOB
echo
export CUSTODY_SQL CUSTODY_BLOB
mise exec -- dotnet run --project app/CustodyLog.Cli -- verify --container checkpoints \
  --public-key app/CustodyLog.AppHost/.keys/local-dev-1.pub.pem
```

The local worker checks for new entries every 30 seconds. An intact ledger prints `ok`. If you also see `unanchored: seq 1..3` or another range, those entries are internally consistent but have no matching signed checkpoint yet. Repeat the verification command after the next checkpoint. See [verifier output and exit codes](ledger-encoding.md#output) for other results.

When finished, run `unset ANA BEN JO AUDITOR CUSTODY_SQL CUSTODY_BLOB` and stop Aspire with Ctrl+C in the second terminal.
