<!-- draft: needs Gemini pass -->

# Ledger encoding v1 (normative)

This document defines the bytes that are hashed for every ledger entry, the chain built from those hashes, the canonical JSON form of stored payloads, the checkpoint format, and the verifier outcomes. The key words MUST, MUST NOT and MAY are used as in RFC 2119.

What the verifier claims: it locates the first damaged row, gap or broken link; it detects truncation or a consistent rewrite when it conflicts with a signed checkpoint; entries after the last checkpoint are shown as unanchored. It does not claim to locate every edit or deletion: it stops at the first damage, and a truncation or consistent rewrite is detected, not located.

- Reference implementation (independent oracle, Python 3 standard library): `contracts/reference/ledger_ref.py`
- Test vectors: `contracts/ledger-vectors.json`, regenerated and compared with `python3 -I contracts/reference/ledger_ref.py --check`

Any implementation MUST reproduce every vector byte for byte: `encodingHex`, `entryHash`, `canonicalPayloadJson`, `signedBytesHex`, the error code of every `invalidDecode` and `invalidEncode` case, and the `findings` and `exitCode` of every `verifier` case.

## 1. Primitives

| Name | Bytes |
|---|---|
| `u8` | 1 byte, unsigned |
| `u32be` | 4 bytes, unsigned, big-endian |
| `u64be` | 8 bytes, unsigned, big-endian |
| `i64be` | 8 bytes, two's complement, big-endian |
| `str` | `u32be byteLength` followed by `byteLength` bytes of UTF-8 |
| `hash` | 32 raw bytes (a SHA-256 digest). Text form: 64 lowercase hex characters |

`str` content MUST be well-formed UTF-8 (RFC 3629): no overlong forms, no encoded surrogates (U+D800..U+DFFF), nothing above U+10FFFF. No Unicode normalization is performed; NFC is not required. Strings are compared and sorted by their UTF-8 bytes. The vectors `description-nfc` (U+00E9) and `description-nfd` (U+0065 U+0301) show the same visible text with different bytes and different entry hashes.

### Identity comparisons

Person ids (the JWT `sub`, `actor`, `toId` of a person), unit ids (`unit` claims, `toId` of a unit, the `unit` payload value) and roles are compared with ordinal, case-sensitive equality everywhere: in the API, in the codec and in SQL. `Clerk-Ben` and `clerk-ben` are different people. In SQL Server the columns that hold these values use the binary collation `Latin1_General_100_BIN2` (or every comparison on them uses an explicit `COLLATE Latin1_General_100_BIN2`); the default case-insensitive collation MUST NOT decide eligibility or identity.

### Timestamps

A timestamp is an `i64be` count of microseconds since 1970-01-01T00:00:00Z (UTC, proleptic Gregorian, no leap seconds). The valid range is `-62135596800000000` (0001-01-01T00:00:00.000000Z) to `253402300799999999` (9999-12-31T23:59:59.999999Z); the vectors `min-timestamp` and `max-timestamp` use both ends. Values with sub-microsecond precision MUST be truncated toward negative infinity before they are stored or encoded, so the stored value and the encoded value are the same.

The canonical text form of a timestamp is exactly `YYYY-MM-DDTHH:MM:SS.ffffffZ`: four-digit year, always six fractional digits, uppercase `T` and `Z`, no offset. This form is used for `expiresAt` in payloads, `signedAt` in checkpoints, and every date-time in the API.

## 2. Constants

| Name | Value |
|---|---|
| Entry magic | ASCII `CLE1` (`434c4531`) |
| Checkpoint magic | ASCII `CLC1` (`434c4331`) |
| `formatVersion` | `1` |
| `GENESIS` | `SHA-256(ASCII "custody-log/genesis/v1")` = `1d5303fe4696d4ebbd04b477c3cc3a4bbfaab0acae246f470ef6e59a2104a8f1` |

| Field | Limit (bytes of UTF-8) | Empty allowed |
|---|---|---|
| `kind` | 64 | no |
| `itemId` | 36 | no |
| `actor` | 128 | no |
| payload key | 64 | no |
| payload value | 1024 | yes |
| payload pair count | 64 pairs | yes (0 pairs) |
| checkpoint `keyId` | 256 | no |

## 3. `encode(entry)`

The encoding of one entry is the concatenation of:

| # | Field | Encoding |
|---|---|---|
| 1 | magic | 4 bytes `CLE1` |
| 2 | `formatVersion` | `u8`, value `1` |
| 3 | `seq` | `u64be`, `1 <= seq` |
| 4 | `prevHash` | `hash` (32 raw bytes) |
| 5 | `kind` | `str` |
| 6 | `itemId` | `str`, lowercase canonical UUID `8-4-4-4-12`, regex `^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$` |
| 7 | `actor` | `str` |
| 8 | `occurredAt` | `i64be` timestamp |
| 9 | payload | `u32be count`, then `count` pairs of `str key`, `str value` |

Payload keys MUST be unique and MUST appear in ascending ordinal order of their UTF-8 bytes. (This is not the same as ordinal UTF-16 order for characters above U+FFFF; a C# implementation must not use `string.CompareOrdinal` here. All keys defined in v1 are ASCII, where both orders agree.)

The encoder MUST reject an entry that violates any rule in this document, using the error codes of section 5. It MUST NOT truncate, normalize or repair input.

`entryHash = SHA-256(encode(entry))`. `prevHash` is part of the encoding, so each hash commits to the whole history before it.

### Kinds and payload keys

The codec knows the v1 kinds and the exact key set of each. All values are strings.

| `kind` | Payload keys (in encoding order) | Value rules (enforced by the application, not the codec) |
|---|---|---|
| `ItemRegistered` | `caseRef`, `description` | as accepted by the API |
| `HandoverRequested` | `expiresAt`, `handoverId`, `toId`, `toKind` | `expiresAt` canonical timestamp text; `handoverId` lowercase UUID; `toKind` is `person` or `unit` |
| `HandoverAccepted` | `handoverId`, `unit` | `unit` is the unit id when the request was to a unit, the empty string when it was to a person |
| `HandoverDeclined` | `handoverId` | |
| `HandoverExpired` | `handoverId` | `actor` is `system:expiry` |

The actor of `ItemRegistered` and `HandoverRequested` is the holder; of `HandoverAccepted` and `HandoverDeclined` the person who resolved the request (the JWT `sub`); of `HandoverExpired` the fixed actor `system:expiry`. Person ids never contain `:`, so `system:` actors cannot be impersonated through a token.

A new kind or a new payload key requires a new `formatVersion` (and a new magic, `CLE2`).

## 4. Chain

- There is one global chain for all items. The golden chain in the vectors interleaves two items from seq 6 on, with a checkpoint at seq 8 (`crossoverCheckpoint`) whose head covers both.
- `seq` starts at 1 and increases by 1 with no gaps.
- `prevHash(seq = 1) = GENESIS`; `prevHash(seq = n) = entryHash(seq = n - 1)`.
- The head of an empty ledger is `seq = 0`, `entryHash = GENESIS`.

## 5. `decode(bytes)` and error codes

`decode(encode(e)) == e` for every valid entry. Decoding reads the fields in order and stops at the first failing check; the error code is that check's code. Length prefixes are compared with the limit before the bytes are read, so an over-long field is `too-long` even if the input is also short.

Order of checks:

1. fewer than 4 bytes left for the magic: `truncated`; magic is not `CLE1`: `bad-magic`
2. `formatVersion` is not 1: `unknown-version`
3. `seq` is 0: `bad-seq`
4. `prevHash` (any 32 bytes are accepted)
5. `kind`: length > 64: `too-long`; bytes missing: `truncated`; invalid UTF-8: `invalid-utf8`; empty: `empty-field`; not a v1 kind: `unknown-kind`
6. `itemId`: `too-long`, `truncated`, `invalid-utf8`, `empty-field` as above; not a lowercase canonical UUID: `bad-item-id`
7. `actor`: `too-long`, `truncated`, `invalid-utf8`, `empty-field`
8. `occurredAt`: outside the valid range: `bad-timestamp`
9. pair count > 64: `too-many-pairs`
10. for each pair: key (`too-long`, `truncated`, `invalid-utf8`, `empty-field`); key bytes equal to the previous key: `duplicate-key`; key bytes lower than the previous key: `unsorted-keys`; value (`too-long`, `truncated`, `invalid-utf8`)
11. key set differs from the kind's key set: `payload-schema`
12. bytes left after the payload: `trailing-bytes`

Any read past the end of the input is `truncated`. The encoder uses the same codes in the same order, plus `bad-timestamp` for a timestamp text that is not in canonical form and `payload-schema` for a non-string value. Each vector in `invalidDecode` and `invalidEncode` contains exactly one fault.

## 6. Stored payload and its canonical JSON form

The database stores the payload as JSON text next to the other columns. The text MUST be the canonical JSON form of the payload:

- a single JSON object; every value is a JSON string;
- members in ascending ordinal order of the UTF-8 bytes of their keys, keys unique;
- no whitespace between JSON tokens (no spaces or newlines around `{`, `}`, `:`, `,`, and no trailing newline); whitespace inside a string is data and is written as itself (U+0009, U+000A and U+000D are escaped as below);
- strings are written as `"` + escaped content + `"`, where only these characters are escaped:
  - `"` as `\"`
  - `\` as `\\`
  - U+0000..U+001F as `\u` followed by four **lowercase** hex digits (for example U+000A is `\u000a`, U+001F is `\u001f`);
- every other character, including `/`, U+007F, U+2028, U+2029 and all non-ASCII characters, is written as itself (UTF-8 when the text is stored or transmitted as bytes). Short escapes such as `\n`, `\t`, `\/` are never used.

An empty payload is `{}`. Text is compared as a sequence of Unicode code points.

This rule matches no built-in `System.Text.Json` encoder (`JavaScriptEncoder.UnsafeRelaxedJsonEscaping` still emits `\n` and escapes some non-ASCII characters), so the C# implementation writes the form with its own small writer and tests it against `canonicalPayloadJson` and `nonCanonicalPayloadJson` in the vectors.

A stored payload is canonical if and only if it parses as a JSON object with unique keys and string values, and writing that object in canonical form gives exactly the stored text. Anything else is reported as `non-canonical payload at seq N`.

## 7. Ledger row and API representation

A ledger row has the columns `seq`, `format_version`, `kind`, `item_id`, `actor`, `occurred_at` (microsecond precision), `payload_json`, `prev_hash` and `entry_hash` (32 bytes each). Text columns that hold identities (`actor`, and person or unit ids in other tables) use the binary collation of section 1. The API `LedgerEntry` schema (`contracts/openapi.yaml`) has the same fields in camelCase: hashes as lowercase hex, `occurredAt` in canonical timestamp text, `payload` as a JSON object.

## 8. Checkpoints

A checkpoint commits to the head of the chain at some `seq` and is signed with a key that the database administrator does not control. It is written by a worker to blob storage as `checkpoints/{seq:D20}.json` (seq zero-padded to 20 digits, for example `checkpoints/00000000000000000003.json`). Checkpoints are only written for `seq >= 1`.

A checkpoint is published only after the ledger transaction that appended entry `seq` has committed, and only for a committed head (read back from the database after commit, never taken from an open transaction). Otherwise a checkpoint can name a head that a rollback removed, or a head that a concurrent verifier cannot see yet, and a healthy ledger would be reported as truncated.

Before it signs, the checkpoint job verifies like the verifier (section 9, same read boundaries, the existing checkpoints checked against the trusted keys) and signs only when the report holds nothing but `unanchored`; `seq` and `headHash` are the recomputed head of that same snapshot. A ledger with any other finding is never signed over.

Document (written with the members in this order and no whitespace; readers MUST NOT depend on member order):

```json
{"formatVersion":1,"seq":3,"headHash":"<64 lowercase hex>","keyId":"local-dev-1","signedAt":"2026-03-14T10:42:00.000000Z","alg":"ES256","signature":"<base64url>"}
```

- `headHash` is `entryHash(seq)`.
- `keyId` is an opaque string (1..256 bytes) that selects a trusted public key in the verifier's configuration. It names a key, not a location; it does not contain a URL.
- `signedAt` is in canonical timestamp text.
- `alg` is `ES256`: ECDSA over P-256 with SHA-256 (RFC 7518 section 3.4).
- `signature` is base64url (RFC 4648 section 5) without padding of the 64-byte IEEE P1363 form `r || s` (each 32 bytes, big-endian).

Signed bytes (`signature = ES256(signedBytes)`, that is ECDSA-P256 over `SHA-256(signedBytes)`; a signer that takes a digest, such as Key Vault `sign`, is given `SHA-256(signedBytes)`):

| # | Field | Encoding |
|---|---|---|
| 1 | magic | 4 bytes `CLC1` |
| 2 | `formatVersion` | `u8`, value `1` |
| 3 | `seq` | `u64be` |
| 4 | `headHash` | `hash` (32 raw bytes) |
| 5 | `keyId` | `str` (max 256 bytes, not empty) |
| 6 | `signedAt` | `i64be` timestamp |

`alg` is not part of the signed bytes; v1 allows only `ES256`.

A checkpoint is **valid** when the blob name matches its `seq`, all members are present with the right types, `formatVersion` is 1, `alg` is `ES256`, `keyId` is a trusted key and the signature verifies over the signed bytes rebuilt from the document. A checkpoint that is not valid is reported as `bad-signature checkpoint seq M`, where M is the seq from the blob name.

## 9. Verifier

The verifier reads the ledger rows (ordered by `seq`) from the database and the checkpoints from blob storage. It lists the checkpoints itself; it does not take checkpoint locations from the database.

### Read boundaries

1. List and read the checkpoints first, and keep that list for the whole run.
2. Then read the ledger rows from one consistent snapshot: a single `SELECT`, or several statements in one transaction under `SNAPSHOT` isolation.

Every listed checkpoint names a head that was committed before it was published (section 8), and the ledger is append-only, so a snapshot taken after the listing contains every listed head. In the other order, or with rows read across several unrelated statements, a checkpoint published during the run can name a seq beyond the rows that were read, and a healthy concurrent append looks like truncation.

### Chain walk

The verifier recomputes every entry hash from the columns and walks the chain. Let `expectedSeq = 1` and `expectedPrev = GENESIS`. For each row in `seq` order, run these checks in order and stop the chain walk at the first failure:

1. `row.seq > expectedSeq`: `missing seq {expectedSeq}` (a gap; the first missing seq is reported). `row.seq < expectedSeq` (a duplicate seq, only possible when constraints were dropped): `link-broken at seq {row.seq}`.
2. `payload_json` is not canonical (section 6): `non-canonical payload at seq N`.
3. The columns cannot be encoded (encoder rejects them, for example an unknown kind or a missing payload key, or `format_version` is not 1): `content-changed at seq N`.
4. `row.prev_hash != expectedPrev`: `link-broken at seq N`.
5. `SHA-256(encode(row)) != row.entry_hash`: `content-changed at seq N`.

Then `expectedSeq = N + 1`, `expectedPrev = SHA-256(encode(row))` (equal to `row.entry_hash` at this point).

The seq named by the chain finding is the **first damage** `D` (for `missing seq`, the missing seq). The rows with `seq < D` are the **verified prefix**; for each of them the verifier keeps the recomputed hash, the **recomputed head** at that seq. Without a chain finding, the whole ledger is the verified prefix.

`content-changed at seq N` locates an edit that left the stored hash in place. An edit that also recomputed the row's own `entry_hash` shows up as `link-broken at seq N+1` (the edit is at N or N+1). Deleting or truncating the tail, or rewriting the whole chain consistently, passes the chain walk; only checkpoints detect it.

### Checkpoint checks

Checkpoint checks run on every verification, also when the chain walk found something. Checkpoints are compared with the recomputed head of the verified prefix, never with a stored `entry_hash` alone. Let `H` be the highest `seq` in the database (0 if empty). For each checkpoint in ascending seq `M`:

1. Not valid (section 8): `bad-signature checkpoint seq M`. Reported for every invalid checkpoint; an invalid checkpoint anchors nothing.
2. Valid, and there is a first damage `D` with `M >= D`: `unverifiable: checkpoint seq M (first damage at seq D)`. The chain is broken at or before M, so there is no verified head at M to compare with. Only the lowest such M is reported.
3. Valid, no damage at or before M, and either no row with `seq = M` exists (truncation) or the recomputed head at M differs from `headHash` (history rewritten): `checkpoint-mismatch at seq M`. Only the lowest mismatching M is reported.
4. Otherwise the checkpoint matches and anchors seq 1..M.

Let `A` be the highest seq of a matching checkpoint (0 if none). If `H > A`: `unanchored: seq {A+1}..{H}` (always written as a range, also for a single entry).

Example (vector `actor-edited-hashes-untouched`): the actor of seq 2 is edited and no stored hash is touched. The stored `entry_hash` of seq 3 still equals the checkpoint at 3, but the chain is broken at 2, so the result is `content-changed at seq 2`, `unverifiable: checkpoint seq 3 (first damage at seq 2)` and `unanchored: seq 1..10`, not `ok`.

### Output

One finding per line, in this order:

1. the chain finding (at most one);
2. `bad-signature` lines, ascending seq;
3. the `checkpoint-mismatch` line (at most one);
4. the `unverifiable` line (at most one);
5. the `unanchored` line (at most one).

When there is no chain finding, no `bad-signature`, no `checkpoint-mismatch` and no `unverifiable` line, the first line is `ok`. The exact line texts are:

```
ok
content-changed at seq N
link-broken at seq N
missing seq N
non-canonical payload at seq N
bad-signature checkpoint seq M
checkpoint-mismatch at seq M
unverifiable: checkpoint seq M (first damage at seq D)
unanchored: seq A..H
```

### Exit codes

| Exit code | When |
|---|---|
| `0` | The first line is `ok`. An `unanchored` line is a warning, not a failure. |
| `1` | Tampering reported: any chain finding, `bad-signature`, `checkpoint-mismatch` or `unverifiable` line. |
| `2` | Verification could not run (database or storage unreachable, no trusted keys configured). |
