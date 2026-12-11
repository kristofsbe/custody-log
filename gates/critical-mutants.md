# Critical mutants: core

Stryker.NET 5.2.0 on `core/CustodyLog.Core` (config `core/stryker-config.json`, MTP runner). Each mutant below must be **killed**. A survivor here fails the gate, whatever the overall score.

The gate itself reads `gates/critical-mutants.json`: the score floor (90 %) and each row below as one or more concrete Stryker mutants (file, mutator name, original and replacement code; the `row` member points to this table; `sites` is the number of places the same check must be found, default 1). A matched mutant must have status `Killed` exactly; Timeout fails. `scripts/check-critical-mutants.sh` runs it on the Stryker JSON report in the release workflow and the manual `mutation` workflow. Change both files together.

How it was run (properties run fewer iterations per seed under mutation, on a fixed seed):

```
cd core
MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false \
CUSTODY_PROPERTY_MAX_RUNS=300 CUSTODY_PROPERTY_SEED=42 \
flock /tmp/engineer-portfolio-heavy.lock dotnet stryker --config-file stryker-config.json
```

| # | File | Method | Mutation | Why it matters | Killed by |
|---|---|---|---|---|---|
| 1 | `Verification/ChainVerifier.cs` | `ChainWalk.Check` | `row.Seq > expectedSeq` to `>=` / negated | gap check: a deleted row must be `missing seq N` | `DeletionSwapAndDuplicateAreLocated`, vector `gap` |
| 2 | `Verification/ChainVerifier.cs` | `ChainWalk.Check` | `row.Seq < expectedSeq` to `<=` / negated | duplicate seq must be `link-broken` | vectors `duplicate-seq*` |
| 3 | `Verification/ChainVerifier.cs` | `ChainWalk.Check` | `prevHash != expectedPrev` to `==` | the prevHash comparison is the chain link | `AnySingleColumnEditIsLocated`, vector `reordered` |
| 4 | `Verification/ChainVerifier.cs` | `ChainWalk.Check` | `stored != recomputed` to `==` | an edit with the stored hash left in place is `content-changed` | vector `actor-edited-hashes-untouched` |
| 5 | `Verification/ChainVerifier.cs` | `CapturedCheckpoints.IsAtOrAfter` | `checkpointSeq >= damageSeq` to `>` | a checkpoint at the first damage must be `unverifiable`, never compared | `AnySingleColumnEditIsLocated`, smoke proof |
| 6 | `Verification/ChainVerifier.cs` | `CapturedCheckpoints.Verify` | `RecomputedHead(M) == headHash` to `!=` | a checkpoint anchors only when the recomputed head matches | `RecomputeFromKIsCaughtByTheLowestAffectedCheckpoint` |
| 7 | `Verification/ChainVerifier.cs` | `CapturedCheckpoints.Verify` | `lowestMismatch ??=` / `lowestUnverifiable ??=` to `=` | only the lowest mismatch / unverifiable checkpoint is reported | `TruncatedTailIsCaughtOnlyByACheckpointBeyondIt` |
| 8 | `Ledger/EntryCodec.cs` | `Reader.TryText` and `TryWriteString` | `length > maxBytes` to `>=` | field limits are exact (64, 36, 128, 64, 1024 bytes) | `FieldLimitsAreExactOnBothSides`, vector `max-lengths` |
| 9 | `Ledger/EntryCodec.cs` | `Decode` | `count > MaxPairs` to `>=` | 64 pairs pass the count check | `FieldLimitsAreExactOnBothSides` |
| 10 | `Ledger/EntryCodec.cs` | `Decode` | `order == 0` to `!=` | duplicate vs unsorted keys (key sort order) | vectors `duplicate-key`, `unsorted-keys` |
| 11 | `Utf8Ordinal.cs` | `Compare` | `a != b` to `==` | keys sort by UTF-8 bytes, not UTF-16 | `Utf8OrderIsUtf8ByteOrder`, `Utf8OrderEdgeCases` |
| 12 | `Ledger/CanonicalPayloadJson.cs` | `TryWriteString` | `c <= '\u001f'` to `<`; `"x4"` to `""` | control characters escaped as `\u00xx` with lowercase hex | vector `item-registered-json-escaping`, `CanonicalExamples` |
| 13 | `Handovers/HandoverRules.cs` | `Resolve` | `dbNow >= ExpiresAt` to `>` | an accept at exactly `expiresAt` is overdue | `OverdueIsNeverAcceptedOrDeclined`, `ResolveChecksRunInOrderAndBuildTheEntry` |
| 14 | `Handovers/HandoverRules.cs` | `Expire` | `dbNow < ExpiresAt` to `<=` | expiry fires at exactly `expiresAt` | `ResolveChecksRunInOrderAndBuildTheEntry` |
| 15 | `Handovers/HandoverRules.cs` | `IsEligible` | sender check negated | the sender is never eligible | `SenderIsNeverEligible` |
| 16 | `Handovers/HandoverRules.cs` | `Resolve` | `Status != Pending` to `==` | exactly one of N accepts wins | `ExactlyOneOfNEligibleAttemptsWins` |

Not Stryker mutants, covered elsewhere: the u32 length-prefix width and the field order (Stryker.NET has no numeric-literal mutator; any change breaks every encoding vector byte for byte).

## Result (2026-12-11)

Mutation score **93.41 %**: 833 killed, 3 timeouts, 59 survived, 0 no coverage, 160 compile errors (not counted), 235 ignored by filters. All 16 critical mutants killed.

Accepted survivors:
- 39 string mutations of diagnostic text: codec error details, checkpoint rejection reasons, validation messages. The spec fixes the error codes and report lines, which are tested; detail text is for logs.
- Equivalent mutants: `a < b ? -1 : 1` to `<=` and `order < 0` to `<=` (equality is handled just before); `damageSeq <= 0` to `< 0` and `highest > 0` to `>= 0` (the other operand decides at 0); `position + 4 > length` to `>=` and parser `return false` at end of input (the next check fails at end of input anyway); the overflow guard bound in `Timestamp.TryAddSeconds`; the base64url decode status check (the character filter, length check and re-encode comparison already reject the same inputs); `[]` to `[default]` for values only used on a failure path (`out` arrays) and for the empty unit list of `Caller.Person` (a null unit never equals a target id).
- `Payload.GetHashCode` dropping the key term: killed by a test added after this run (`PayloadBasics`).
- Defensive code with a second line of defence: `throw` statements in `CheckpointIssuer` and `Es256SignatureVerifier` whose removal leads to the same `ArgumentException` one call later; `key.Dispose()` calls (not observable in a test).

## Gate run (2026-12-11, proof lane)

Same command, after the worker and proof changes: score **93.46 %** (843 detected, 59 undetected); `scripts/check-critical-mutants.sh` matched all 21 entries of `gates/critical-mutants.json` (row 16 matches twice: the same check in `Resolve` and `Expire`), all killed. With the status of entry 1 set to `Survived` in a copy of that report, the script exits 1.
