#!/usr/bin/env python3
"""Reference implementation of the custody-log ledger encoding v1.

Independent oracle for docs/ledger-encoding.md. Python 3 standard library only.

Usage (run from anywhere, isolated mode):
    python3 -I contracts/reference/ledger_ref.py            # write contracts/ledger-vectors.json
    python3 -I contracts/reference/ledger_ref.py --check    # regenerate and compare, exit 1 on drift
"""

from __future__ import annotations

import argparse
import difflib
import hashlib
import json
import re
import struct
import sys
import unicodedata
from pathlib import Path

# --------------------------------------------------------------------------------------
# Constants (docs/ledger-encoding.md section 2)
# --------------------------------------------------------------------------------------

ENTRY_MAGIC = b"CLE1"
CHECKPOINT_MAGIC = b"CLC1"
FORMAT_VERSION = 1
GENESIS_INPUT = b"custody-log/genesis/v1"
GENESIS = hashlib.sha256(GENESIS_INPUT).digest()

MAX_KIND = 64
MAX_ITEM_ID = 36
MAX_ACTOR = 128
MAX_KEY = 64
MAX_VALUE = 1024
MAX_PAIRS = 64
MAX_KEY_ID = 256

MIN_MICROS = -62135596800000000  # 0001-01-01T00:00:00.000000Z
MAX_MICROS = 253402300799999999  # 9999-12-31T23:59:59.999999Z
U64_MAX = 2**64 - 1

PAYLOAD_KEYS = {
    "ItemRegistered": ("caseRef", "description"),
    "HandoverRequested": ("expiresAt", "handoverId", "toId", "toKind"),
    "HandoverAccepted": ("handoverId", "unit"),
    "HandoverDeclined": ("handoverId",),
    "HandoverExpired": ("handoverId",),
}

UUID_RE = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
HEX64_RE = re.compile(r"[0-9a-f]{64}")


class CodecError(Exception):
    """Raised by encode/decode. `code` is one of the error codes in section 5."""

    def __init__(self, code: str, detail: str = "") -> None:
        super().__init__(f"{code}: {detail}" if detail else code)
        self.code = code


# --------------------------------------------------------------------------------------
# Timestamps: i64 microseconds since the Unix epoch, UTC
# --------------------------------------------------------------------------------------


def _days_to_civil(z: int) -> tuple[int, int, int]:
    # Howard Hinnant's days_from_civil inverse; exact for the proleptic Gregorian calendar.
    z += 719468
    era = (z if z >= 0 else z - 146096) // 146097
    doe = z - era * 146097
    yoe = (doe - doe // 1460 + doe // 36524 - doe // 146096) // 365
    y = yoe + era * 400
    doy = doe - (365 * yoe + yoe // 4 - yoe // 100)
    mp = (5 * doy + 2) // 153
    d = doy - (153 * mp + 2) // 5 + 1
    m = mp + 3 if mp < 10 else mp - 9
    return (y + 1 if m <= 2 else y), m, d


def _civil_to_days(y: int, m: int, d: int) -> int:
    y -= 1 if m <= 2 else 0
    era = (y if y >= 0 else y - 399) // 400
    yoe = y - era * 400
    doy = (153 * (m + (-3 if m > 2 else 9)) + 2) // 5 + d - 1
    doe = yoe * 365 + yoe // 4 - yoe // 100 + doy
    return era * 146097 + doe - 719468


def format_timestamp(micros: int) -> str:
    """Canonical text form: YYYY-MM-DDTHH:MM:SS.ffffffZ (always six fractional digits)."""
    if not MIN_MICROS <= micros <= MAX_MICROS:
        raise CodecError("bad-timestamp", str(micros))
    days, rem = divmod(micros, 86400 * 1_000_000)
    y, mo, d = _days_to_civil(days)
    secs, frac = divmod(rem, 1_000_000)
    hh, rest = divmod(secs, 3600)
    mm, ss = divmod(rest, 60)
    return f"{y:04d}-{mo:02d}-{d:02d}T{hh:02d}:{mm:02d}:{ss:02d}.{frac:06d}Z"


_TS_RE = re.compile(r"(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})\.(\d{6})Z")


def parse_timestamp(text: str) -> int:
    """Inverse of format_timestamp. Accepts only the canonical text form."""
    m = _TS_RE.fullmatch(text)
    if not m:
        raise CodecError("bad-timestamp", text)
    y, mo, d, hh, mi, ss, frac = (int(g) for g in m.groups())
    micros = ((_civil_to_days(y, mo, d) * 86400 + hh * 3600 + mi * 60 + ss) * 1_000_000) + frac
    if not MIN_MICROS <= micros <= MAX_MICROS or format_timestamp(micros) != text:
        raise CodecError("bad-timestamp", text)
    return micros


# --------------------------------------------------------------------------------------
# Entry codec (section 3 and 5)
# --------------------------------------------------------------------------------------


def _utf8(value: str) -> bytes:
    try:
        return value.encode("utf-8")
    except UnicodeEncodeError as e:  # lone surrogates
        raise CodecError("invalid-utf8", repr(value)) from e


def _str(value: str, max_len: int, *, allow_empty: bool = True) -> bytes:
    raw = _utf8(value)
    if len(raw) > max_len:
        raise CodecError("too-long", f"{len(raw)} > {max_len}")
    if not raw and not allow_empty:
        raise CodecError("empty-field")
    return struct.pack(">I", len(raw)) + raw


def sort_keys(keys) -> list[str]:
    """Ordinal UTF-8 byte order (not UTF-16 code unit order)."""
    return sorted(keys, key=lambda k: k.encode("utf-8", "surrogatepass"))


def encode(entry: dict) -> bytes:
    """encode(entry) per section 3. `entry` uses the field names of the LedgerEntry schema;
    occurredAt is the canonical timestamp text, prevHash lowercase hex. entryHash is ignored."""
    if entry["formatVersion"] != FORMAT_VERSION:
        raise CodecError("unknown-version", str(entry["formatVersion"]))
    seq = entry["seq"]
    if not 1 <= seq <= U64_MAX:
        raise CodecError("bad-seq", str(seq))
    prev = entry["prevHash"]
    if not HEX64_RE.fullmatch(prev):
        raise CodecError("bad-hash", prev)
    payload = entry["payload"]
    keys = sort_keys(payload.keys())

    # Checks run in the same order as decode(), so a single fault yields the same error code.
    out = bytearray()
    out += ENTRY_MAGIC
    out += struct.pack(">B", FORMAT_VERSION)
    out += struct.pack(">Q", seq)
    out += bytes.fromhex(prev)
    out += _str(entry["kind"], MAX_KIND, allow_empty=False)
    if entry["kind"] not in PAYLOAD_KEYS:
        raise CodecError("unknown-kind", entry["kind"])
    out += _str(entry["itemId"], MAX_ITEM_ID, allow_empty=False)
    if not UUID_RE.fullmatch(entry["itemId"]):
        raise CodecError("bad-item-id", entry["itemId"])
    out += _str(entry["actor"], MAX_ACTOR, allow_empty=False)
    out += struct.pack(">q", parse_timestamp(entry["occurredAt"]))
    if len(keys) > MAX_PAIRS:
        raise CodecError("too-many-pairs", str(len(keys)))
    out += struct.pack(">I", len(keys))
    for k in keys:
        v = payload[k]
        if not isinstance(v, str):
            raise CodecError("payload-schema", f"value of {k} is not a string")
        out += _str(k, MAX_KEY, allow_empty=False)
        out += _str(v, MAX_VALUE)
    if tuple(keys) != PAYLOAD_KEYS[entry["kind"]]:
        raise CodecError("payload-schema", f"{entry['kind']}: {keys}")
    return bytes(out)


class _Reader:
    def __init__(self, data: bytes) -> None:
        self.data = data
        self.pos = 0

    def take(self, n: int) -> bytes:
        if self.pos + n > len(self.data):
            raise CodecError("truncated", f"need {n} bytes at offset {self.pos}")
        chunk = self.data[self.pos : self.pos + n]
        self.pos += n
        return chunk

    def u8(self) -> int:
        return self.take(1)[0]

    def u32(self) -> int:
        return struct.unpack(">I", self.take(4))[0]

    def u64(self) -> int:
        return struct.unpack(">Q", self.take(8))[0]

    def i64(self) -> int:
        return struct.unpack(">q", self.take(8))[0]

    def text(self, max_len: int, *, allow_empty: bool = True) -> str:
        n = self.u32()
        if n > max_len:  # checked before reading the bytes
            raise CodecError("too-long", f"{n} > {max_len}")
        raw = self.take(n)
        try:
            text = raw.decode("utf-8", "strict")
        except UnicodeDecodeError as e:
            raise CodecError("invalid-utf8", raw.hex()) from e
        if not text and not allow_empty:
            raise CodecError("empty-field")
        return text


def decode(data: bytes) -> dict:
    """Inverse of encode. Checks run in byte order; the first failing check names the error."""
    r = _Reader(data)
    if r.take(4) != ENTRY_MAGIC:
        raise CodecError("bad-magic")
    version = r.u8()
    if version != FORMAT_VERSION:
        raise CodecError("unknown-version", str(version))
    seq = r.u64()
    if seq == 0:
        raise CodecError("bad-seq", "0")
    prev = r.take(32).hex()
    kind = r.text(MAX_KIND, allow_empty=False)
    if kind not in PAYLOAD_KEYS:
        raise CodecError("unknown-kind", kind)
    item_id = r.text(MAX_ITEM_ID, allow_empty=False)
    if not UUID_RE.fullmatch(item_id):
        raise CodecError("bad-item-id", item_id)
    actor = r.text(MAX_ACTOR, allow_empty=False)
    micros = r.i64()
    if not MIN_MICROS <= micros <= MAX_MICROS:
        raise CodecError("bad-timestamp", str(micros))
    count = r.u32()
    if count > MAX_PAIRS:
        raise CodecError("too-many-pairs", str(count))
    payload: dict[str, str] = {}
    last: bytes | None = None
    for _ in range(count):
        key = r.text(MAX_KEY, allow_empty=False)
        kb = key.encode("utf-8")
        if last is not None:
            if kb == last:
                raise CodecError("duplicate-key", key)
            if kb < last:
                raise CodecError("unsorted-keys", key)
        last = kb
        payload[key] = r.text(MAX_VALUE)
    if tuple(payload.keys()) != PAYLOAD_KEYS[kind]:
        raise CodecError("payload-schema", f"{kind}: {list(payload.keys())}")
    if r.pos != len(data):
        raise CodecError("trailing-bytes", str(len(data) - r.pos))
    return {
        "seq": seq,
        "formatVersion": version,
        "kind": kind,
        "itemId": item_id,
        "actor": actor,
        "occurredAt": format_timestamp(micros),
        "payload": payload,
        "prevHash": prev,
    }


def entry_hash(entry: dict) -> str:
    return hashlib.sha256(encode(entry)).hexdigest()


def build_chain(drafts: list[dict]) -> list[dict]:
    """Assign seq 1..n and link prevHash from GENESIS. Each draft has kind, itemId, actor,
    occurredAt, payload. Returns full LedgerEntry dicts including entryHash."""
    chain: list[dict] = []
    prev = GENESIS.hex()
    for i, d in enumerate(drafts, start=1):
        e = {
            "seq": i,
            "formatVersion": FORMAT_VERSION,
            "kind": d["kind"],
            "itemId": d["itemId"],
            "actor": d["actor"],
            "occurredAt": d["occurredAt"],
            "payload": d["payload"],
            "prevHash": prev,
        }
        e["entryHash"] = entry_hash(e)
        prev = e["entryHash"]
        chain.append(e)
    return chain


# --------------------------------------------------------------------------------------
# Canonical payload JSON (section 6)
# --------------------------------------------------------------------------------------


def _json_string(s: str) -> str:
    out = ['"']
    for ch in s:
        cp = ord(ch)
        if 0xD800 <= cp <= 0xDFFF:
            raise CodecError("invalid-utf8", "lone surrogate")
        if ch == '"':
            out.append('\\"')
        elif ch == "\\":
            out.append("\\\\")
        elif cp <= 0x1F:
            out.append(f"\\u{cp:04x}")
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


def canonical_payload_json(payload: dict) -> str:
    keys = sort_keys(payload.keys())
    return "{" + ",".join(f"{_json_string(k)}:{_json_string(payload[k])}" for k in keys) + "}"


def is_canonical_payload_json(text: str) -> bool:
    """True iff `text` is exactly canonical_payload_json of a string-to-string object."""

    def no_dupes(pairs):
        obj = {}
        for k, v in pairs:
            if k in obj:
                raise ValueError("duplicate key")
            obj[k] = v
        return obj

    try:
        obj = json.loads(text, object_pairs_hook=no_dupes)
    except ValueError:
        return False
    if not isinstance(obj, dict) or not all(isinstance(v, str) for v in obj.values()):
        return False
    try:
        return canonical_payload_json(obj) == text
    except CodecError:
        return False


# --------------------------------------------------------------------------------------
# Checkpoints (section 8)
# --------------------------------------------------------------------------------------


def checkpoint_signed_bytes(seq: int, head_hash: str, key_id: str, signed_at: str) -> bytes:
    if not 1 <= seq <= U64_MAX:
        raise CodecError("bad-seq", str(seq))
    if not HEX64_RE.fullmatch(head_hash):
        raise CodecError("bad-hash", head_hash)
    return (
        CHECKPOINT_MAGIC
        + struct.pack(">B", FORMAT_VERSION)
        + struct.pack(">Q", seq)
        + bytes.fromhex(head_hash)
        + _str(key_id, MAX_KEY_ID, allow_empty=False)
        + struct.pack(">q", parse_timestamp(signed_at))
    )


def checkpoint_blob_name(seq: int) -> str:
    return f"checkpoints/{seq:020d}.json"


# --------------------------------------------------------------------------------------
# Verifier (section 9)
# --------------------------------------------------------------------------------------


def _row_entry(row: dict) -> dict:
    """LedgerEntry fields from a stored row; payload parsed from the canonical payload text."""
    return {
        "seq": row["seq"],
        "formatVersion": row["formatVersion"],
        "kind": row["kind"],
        "itemId": row["itemId"],
        "actor": row["actor"],
        "occurredAt": row["occurredAt"],
        "payload": json.loads(row["payloadJson"]),
        "prevHash": row["prevHash"],
    }


def verify(rows: list[dict], checkpoints: list[dict]) -> list[str]:
    """Verifier findings per section 9.

    rows: stored ledger rows in seq order (one consistent snapshot), with the columns of section 7
    in camelCase (`payloadJson` is the stored text). checkpoints: {"seq", "headHash", "valid"}, where
    `valid` is the result of the section 8 validity check (signature, key, blob name, members).
    """
    chain_finding: str | None = None
    damage: int | None = None  # seq of the first damage; rows before it form the verified prefix
    recomputed: dict[int, str] = {}  # seq -> recomputed entry hash, verified prefix only
    expected_seq, expected_prev = 1, GENESIS.hex()
    for row in rows:
        seq = row["seq"]
        if seq > expected_seq:
            chain_finding, damage = f"missing seq {expected_seq}", expected_seq
            break
        if seq < expected_seq:
            chain_finding, damage = f"link-broken at seq {seq}", seq
            break
        if not is_canonical_payload_json(row["payloadJson"]):
            chain_finding, damage = f"non-canonical payload at seq {seq}", seq
            break
        try:
            h = entry_hash(_row_entry(row))
        except CodecError:
            chain_finding, damage = f"content-changed at seq {seq}", seq
            break
        if row["prevHash"] != expected_prev:
            chain_finding, damage = f"link-broken at seq {seq}", seq
            break
        if h != row["entryHash"]:
            chain_finding, damage = f"content-changed at seq {seq}", seq
            break
        recomputed[seq] = h
        expected_seq, expected_prev = seq + 1, h

    head = max((r["seq"] for r in rows), default=0)
    bad: list[str] = []
    mismatch: str | None = None
    unverifiable: str | None = None
    anchored = 0
    for cp in sorted(checkpoints, key=lambda c: c["seq"]):
        m = cp["seq"]
        if not cp["valid"]:
            bad.append(f"bad-signature checkpoint seq {m}")
        elif damage is not None and m >= damage:
            if unverifiable is None:
                unverifiable = f"unverifiable: checkpoint seq {m} (first damage at seq {damage})"
        elif recomputed.get(m) != cp["headHash"]:  # seq m missing (truncated) or a different head
            if mismatch is None:
                mismatch = f"checkpoint-mismatch at seq {m}"
        else:
            anchored = max(anchored, m)

    failures = [f for f in [chain_finding, *bad, mismatch, unverifiable] if f is not None]
    findings = failures if failures else ["ok"]
    if head > anchored:
        findings.append(f"unanchored: seq {anchored + 1}..{head}")
    return findings


def exit_code(findings: list[str]) -> int:
    return 0 if findings[0] == "ok" else 1


# --------------------------------------------------------------------------------------
# Test vectors
# --------------------------------------------------------------------------------------

ITEM_A = "0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d"
ITEM_B = "7d1e9f30-2a4b-4c5d-8e6f-708192a3b4c5"
HO_1 = "4f3e2d1c-0b9a-4877-8665-544332211000"
HO_2 = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"
HO_3 = "c0ffee00-1234-4abc-8def-0123456789ab"
HO_4 = "5e6f7a8b-9c0d-4e1f-a2b3-c4d5e6f70819"
HO_5 = "d2e3f4a5-b6c7-4d8e-9f0a-1b2c3d4e5f60"


def _fake_prev(name: str) -> str:
    return hashlib.sha256(f"custody-log/test-vector-prev/{name}".encode()).hexdigest()


def _entry(name, seq, kind, item, actor, at, payload) -> dict:
    return {
        "seq": seq,
        "formatVersion": FORMAT_VERSION,
        "kind": kind,
        "itemId": item,
        "actor": actor,
        "occurredAt": at,
        "payload": payload,
        "prevHash": _fake_prev(name),
    }


def _single_vectors() -> list[tuple[str, str, dict]]:
    # 512 x U+00E9 = 1024 UTF-8 bytes (512 characters): the value byte limit, not a char limit.
    max_value = "é" * 512
    max_actor = "officer-" + "x" * 120  # 128 bytes
    return [
        (
            "item-registered",
            "ItemRegistered, ASCII only.",
            _entry("item-registered", 1, "ItemRegistered", ITEM_A, "officer-ana",
                   "2026-03-14T09:26:53.589793Z",
                   {"description": "Laptop, grey, serial SYN-0001", "caseRef": "CASE-2026-0042"}),
        ),
        (
            "item-registered-non-ascii",
            "Non-ASCII description: U+00E9 (2 bytes) and U+1F512 (4 bytes, a surrogate pair in UTF-16).",
            _entry("item-registered-non-ascii", 2, "ItemRegistered", ITEM_B, "officer-ana",
                   "2026-03-14T09:30:00.000001Z",
                   {"description": "Clé USB \U0001F512 scellée", "caseRef": "CASE-2026-0043"}),
        ),
        (
            "item-registered-json-escaping",
            "Characters with special canonical JSON handling: quote, backslash, LF, U+001F, U+007F, U+2028, slash.",
            _entry("item-registered-json-escaping", 3, "ItemRegistered", ITEM_A, "officer-ana",
                   "2026-03-14T09:31:00.000000Z",
                   {"description": "say \"hi\" \\ line1\nline2 \u001f\u007f\u2028 a/b", "caseRef": "CASE-1"}),
        ),
        (
            "handover-requested-person",
            "HandoverRequested to a person.",
            _entry("handover-requested-person", 4, "HandoverRequested", ITEM_A, "officer-ana",
                   "2026-03-14T10:00:00.250000Z",
                   {"handoverId": HO_1, "toKind": "person", "toId": "clerk-ben",
                    "expiresAt": "2026-03-15T10:00:00.250000Z"}),
        ),
        (
            "handover-requested-unit",
            "HandoverRequested to a unit.",
            _entry("handover-requested-unit", 5, "HandoverRequested", ITEM_B, "officer-ana",
                   "2026-03-14T10:05:00.000000Z",
                   {"handoverId": HO_2, "toKind": "unit", "toId": "evidence-room",
                    "expiresAt": "2026-03-14T10:05:30.000000Z"}),
        ),
        (
            "handover-accepted-person",
            "HandoverAccepted of a request to a person: unit is the empty string.",
            _entry("handover-accepted-person", 6, "HandoverAccepted", ITEM_A, "clerk-ben",
                   "2026-03-14T10:12:45.123456Z", {"handoverId": HO_1, "unit": ""}),
        ),
        (
            "handover-accepted-unit",
            "HandoverAccepted of a request to a unit: unit names it.",
            _entry("handover-accepted-unit", 7, "HandoverAccepted", ITEM_B, "clerk-cas",
                   "2026-03-14T10:05:10.000000Z", {"handoverId": HO_2, "unit": "evidence-room"}),
        ),
        (
            "handover-declined",
            "HandoverDeclined.",
            _entry("handover-declined", 8, "HandoverDeclined", ITEM_A, "clerk-ben",
                   "2026-03-14T11:00:00.000000Z", {"handoverId": HO_3}),
        ),
        (
            "handover-expired",
            "HandoverExpired by the expiry worker.",
            _entry("handover-expired", 9, "HandoverExpired", ITEM_A, "system:expiry",
                   "2026-03-15T11:00:00.000007Z", {"handoverId": HO_3}),
        ),
        (
            "max-lengths",
            "actor at 128 bytes, description at 1024 bytes (512 x U+00E9), caseRef at 50, seq near 2^63.",
            _entry("max-lengths", 9_223_372_036_854_775_000, "ItemRegistered", ITEM_B, max_actor,
                   "9999-12-31T23:59:59.999999Z",
                   {"description": max_value, "caseRef": "C" * 50}),
        ),
        (
            "pre-epoch-timestamp",
            "occurredAt one microsecond before the epoch encodes as i64 -1 (two's complement).",
            _entry("pre-epoch-timestamp", 10, "HandoverDeclined", ITEM_B, "clerk-ben",
                   "1969-12-31T23:59:59.999999Z", {"handoverId": HO_3}),
        ),
        (
            "description-nfc",
            "U+00E9 precomposed (NFC). Same text as description-nfd after normalization; bytes and hash differ.",
            _entry("description-nfc", 11, "ItemRegistered", ITEM_A, "officer-ana",
                   "2026-03-14T09:40:00.000000Z", {"description": "Caf\u00e9", "caseRef": "CASE-1"}),
        ),
        (
            "description-nfd",
            "U+0065 followed by U+0301 (NFD). Must encode and hash differently from description-nfc.",
            _entry("description-nfd", 11, "ItemRegistered", ITEM_A, "officer-ana",
                   "2026-03-14T09:40:00.000000Z", {"description": "Cafe\u0301", "caseRef": "CASE-1"}),
        ),
        (
            "min-timestamp",
            "occurredAt at the minimum, 0001-01-01T00:00:00.000000Z (i64 -62135596800000000).",
            _entry("min-timestamp", 12, "HandoverDeclined", ITEM_B, "clerk-ben",
                   "0001-01-01T00:00:00.000000Z", {"handoverId": HO_3}),
        ),
        (
            "max-timestamp",
            "occurredAt at the maximum, 9999-12-31T23:59:59.999999Z (i64 253402300799999999).",
            _entry("max-timestamp", 13, "HandoverDeclined", ITEM_B, "clerk-ben",
                   "9999-12-31T23:59:59.999999Z", {"handoverId": HO_3}),
        ),
    ]


def _chain_drafts() -> list[dict]:
    return [
        {"kind": "ItemRegistered", "itemId": ITEM_A, "actor": "officer-ana",
         "occurredAt": "2026-03-14T09:00:00.000000Z",
         "payload": {"caseRef": "CASE-2026-0042", "description": "Laptop, grey, serial SYN-0001"}},
        {"kind": "HandoverRequested", "itemId": ITEM_A, "actor": "officer-ana",
         "occurredAt": "2026-03-14T09:05:00.000000Z",
         "payload": {"handoverId": HO_1, "toKind": "unit", "toId": "evidence-room",
                     "expiresAt": "2026-03-15T09:05:00.000000Z"}},
        {"kind": "HandoverAccepted", "itemId": ITEM_A, "actor": "clerk-ben",
         "occurredAt": "2026-03-14T09:20:13.402117Z",
         "payload": {"handoverId": HO_1, "unit": "evidence-room"}},
        {"kind": "HandoverRequested", "itemId": ITEM_A, "actor": "clerk-ben",
         "occurredAt": "2026-03-14T14:00:00.000000Z",
         "payload": {"handoverId": HO_2, "toKind": "person", "toId": "analyst-dee",
                     "expiresAt": "2026-03-14T14:00:30.000000Z"}},
        {"kind": "HandoverExpired", "itemId": ITEM_A, "actor": "system:expiry",
         "occurredAt": "2026-03-14T14:00:30.000412Z",
         "payload": {"handoverId": HO_2}},
        # A second item interleaved with the first from seq 6 on: one global chain across items.
        {"kind": "ItemRegistered", "itemId": ITEM_B, "actor": "officer-cas",
         "occurredAt": "2026-03-14T15:10:00.000000Z",
         "payload": {"caseRef": "CASE-2026-0043", "description": "Phone, black, serial SYN-0002"}},
        {"kind": "HandoverRequested", "itemId": ITEM_A, "actor": "clerk-ben",
         "occurredAt": "2026-03-14T15:12:00.000000Z",
         "payload": {"handoverId": HO_4, "toKind": "unit", "toId": "forensic-lab",
                     "expiresAt": "2026-03-15T15:12:00.000000Z"}},
        {"kind": "HandoverRequested", "itemId": ITEM_B, "actor": "officer-cas",
         "occurredAt": "2026-03-14T15:13:30.500000Z",
         "payload": {"handoverId": HO_5, "toKind": "unit", "toId": "evidence-room",
                     "expiresAt": "2026-03-15T15:13:30.500000Z"}},
        {"kind": "HandoverAccepted", "itemId": ITEM_A, "actor": "analyst-dee",
         "occurredAt": "2026-03-14T15:40:02.000001Z",
         "payload": {"handoverId": HO_4, "unit": "forensic-lab"}},
        {"kind": "HandoverAccepted", "itemId": ITEM_B, "actor": "clerk-ben",
         "occurredAt": "2026-03-14T15:41:00.000000Z",
         "payload": {"handoverId": HO_5, "unit": "evidence-room"}},
    ]


def _raw(magic=ENTRY_MAGIC, version=1, seq=1, prev=None, parts=None, tail=b"") -> bytes:
    """Unchecked builder for invalid vectors. parts: list of bytes already framed."""
    prev = prev if prev is not None else GENESIS
    return magic + bytes([version]) + struct.pack(">Q", seq) + prev + b"".join(parts or []) + tail


def _s(b: bytes, declared: int | None = None) -> bytes:
    return struct.pack(">I", len(b) if declared is None else declared) + b


def _i64(v: int) -> bytes:
    return struct.pack(">q", v)


def _u32(v: int) -> bytes:
    return struct.pack(">I", v)


def _invalid_vectors() -> list[dict]:
    t = _i64(1773480000000000)  # 2026-03-14T09:20:00Z
    declined = [_s(b"HandoverDeclined"), _s(ITEM_A.encode()), _s(b"clerk-ben"), t,
                _u32(1), _s(b"handoverId"), _s(HO_3.encode())]
    valid = _raw(parts=declined)
    assert decode(valid)["kind"] == "HandoverDeclined"

    def with_parts(**repl) -> bytes:
        p = list(declined)
        for idx, val in repl.items():
            p[int(idx[1:])] = val
        return _raw(parts=p)

    accepted_head = [_s(b"HandoverAccepted"), _s(ITEM_A.encode()), _s(b"clerk-ben"), t, _u32(2)]
    pair_id = _s(b"handoverId") + _s(HO_1.encode())
    pair_unit = _s(b"unit") + _s(b"")

    cases = [
        ("empty-input", b"", "truncated"),
        ("bad-magic", b"CLX1" + valid[4:], "bad-magic"),
        ("unknown-version", valid[:4] + b"\x02" + valid[5:], "unknown-version"),
        ("seq-zero", _raw(seq=0, parts=declined), "bad-seq"),
        ("truncated-last-byte", valid[:-1], "truncated"),
        ("truncated-in-prev-hash", valid[:20], "truncated"),
        ("trailing-byte", valid + b"\x00", "trailing-bytes"),
        ("kind-too-long", with_parts(p0=_s(b"K" * 65)), "too-long"),
        ("kind-empty", with_parts(p0=_s(b"")), "empty-field"),
        ("unknown-kind", with_parts(p0=_s(b"ItemDeleted")), "unknown-kind"),
        ("item-id-uppercase", with_parts(p1=_s(ITEM_A.upper().encode())), "bad-item-id"),
        ("item-id-too-long", with_parts(p1=_s(b"{" + ITEM_A.encode() + b"}")), "too-long"),
        ("actor-empty", with_parts(p2=_s(b"")), "empty-field"),
        ("actor-too-long", with_parts(p2=_s(b"a" * 129)), "too-long"),
        ("actor-invalid-utf8", with_parts(p2=_s(b"clerk-\xc3\x28")), "invalid-utf8"),
        ("actor-overlong-utf8", with_parts(p2=_s(b"clerk\xc0\xaf")), "invalid-utf8"),
        ("actor-utf8-surrogate", with_parts(p2=_s(b"clerk\xed\xa0\x80")), "invalid-utf8"),
        ("timestamp-out-of-range", with_parts(p3=_i64(MAX_MICROS + 1)), "bad-timestamp"),
        ("timestamp-below-min", with_parts(p3=_i64(MIN_MICROS - 1)), "bad-timestamp"),
        ("too-many-pairs", with_parts(p4=_u32(65)), "too-many-pairs"),
        ("key-empty", with_parts(p5=_s(b"")), "empty-field"),
        ("key-too-long", with_parts(p5=_s(b"k" * 65)), "too-long"),
        ("value-too-long", with_parts(p6=_s(b"v" * 1025)), "too-long"),
        ("unsorted-keys", _raw(parts=accepted_head + [pair_unit, pair_id]), "unsorted-keys"),
        ("duplicate-key", _raw(parts=accepted_head + [pair_id, pair_id]), "duplicate-key"),
        ("payload-missing-key", _raw(parts=accepted_head[:4] + [_u32(1), pair_id]), "payload-schema"),
        ("payload-extra-key", with_parts(p4=_u32(2)) + _s(b"note") + _s(b"x"), "payload-schema"),
    ]
    out = []
    for name, data, err in cases:
        try:
            decode(data)
        except CodecError as e:
            assert e.code == err, f"{name}: expected {err}, got {e.code}"
        else:
            raise AssertionError(f"{name}: decoded without error")
        out.append({"name": name, "hex": data.hex(), "error": err})
    return out


def _encode_rejects() -> list[dict]:
    base = _entry("reject", 1, "HandoverDeclined", ITEM_A, "clerk-ben",
                  "2026-03-14T09:20:00.000000Z", {"handoverId": HO_3})

    def mod(**kw) -> dict:
        e = json.loads(json.dumps(base))
        e.update(kw)
        return e

    cases = [
        ("actor-129-bytes", mod(actor="a" * 129), "too-long"),
        ("actor-empty", mod(actor=""), "empty-field"),
        ("value-1025-bytes", mod(kind="ItemRegistered",
                                 payload={"caseRef": "C", "description": "é" * 512 + "x"}), "too-long"),
        ("item-id-uppercase", mod(itemId=ITEM_A.upper()), "bad-item-id"),
        ("unknown-kind", mod(kind="ItemDeleted"), "unknown-kind"),
        ("payload-missing-key", mod(kind="HandoverAccepted"), "payload-schema"),
        ("seq-zero", mod(seq=0), "bad-seq"),
        ("timestamp-not-canonical", mod(occurredAt="2026-03-14T09:20:00Z"), "bad-timestamp"),
        ("timestamp-offset", mod(occurredAt="2026-03-14T10:20:00.000000+01:00"), "bad-timestamp"),
    ]
    out = []
    for name, e, err in cases:
        try:
            encode(e)
        except CodecError as ex:
            assert ex.code == err, f"{name}: expected {err}, got {ex.code}"
        else:
            raise AssertionError(f"{name}: encoded without error")
        out.append({"name": name, "entry": e, "error": err})
    return out


def _non_canonical_json() -> list[dict]:
    cases = [
        ("whitespace", '{"handoverId": "x"}'),
        ("unsorted-keys", '{"unit":"","handoverId":"x"}'),
        ("duplicate-key", '{"handoverId":"x","handoverId":"x"}'),
        ("short-escape", '{"description":"a\\nb"}'),
        ("uppercase-hex-escape", '{"description":"a\\u001Fb"}'),
        ("escaped-quote-as-unicode", '{"description":"\\u0022"}'),
        ("escaped-non-ascii", '{"description":"cl\\u00e9"}'),
        ("escaped-slash", '{"description":"a\\/b"}'),
        ("non-string-value", '{"count":1}'),
        ("not-an-object", '["handoverId","x"]'),
        ("trailing-newline", '{"handoverId":"x"}\n'),
    ]
    for name, text in cases:
        assert not is_canonical_payload_json(text), name
    return [{"name": n, "text": t} for n, t in cases]


def _row(e: dict) -> dict:
    """Stored ledger row (section 7, camelCase) for a chain entry."""
    return {
        "seq": e["seq"],
        "formatVersion": e["formatVersion"],
        "kind": e["kind"],
        "itemId": e["itemId"],
        "actor": e["actor"],
        "occurredAt": e["occurredAt"],
        "payloadJson": canonical_payload_json(e["payload"]),
        "prevHash": e["prevHash"],
        "entryHash": e["entryHash"],
    }


CHECKPOINT_SEQS = (3, 8)


def _verifier_cases(chain: list[dict]) -> list[dict]:
    drafts = _chain_drafts()
    rows = [_row(e) for e in chain]
    cps = [{"seq": m, "headHash": chain[m - 1]["entryHash"], "valid": True} for m in CHECKPOINT_SEQS]

    def edited(seq: int, **cols) -> list[dict]:
        out = [dict(r) for r in rows]
        out[seq - 1].update(cols)
        return out

    # Row 8 edited and its own entry hash recomputed; rows after it untouched.
    own_hash = edited(8, actor="officer-eve")
    own_hash[7]["entryHash"] = entry_hash(_row_entry(own_hash[7]))

    # Consistent rewrite from seq 2: actor changed, every hash from seq 2 on recomputed.
    rewritten = [dict(d) for d in drafts]
    rewritten[1]["actor"] = "officer-eve"

    # Entry 5 deleted, later entries renumbered and the chain recomputed: 9 consistent rows.
    deleted_rewrite = drafts[:4] + drafts[5:]

    # Rows 6 and 7 swap seq numbers; stored hashes kept.
    reordered = [dict(r) for r in rows]
    reordered[5], reordered[6] = {**rows[6], "seq": 6}, {**rows[5], "seq": 7}

    # A second, internally consistent row with seq 4 (only possible with constraints dropped).
    forged = build_chain(drafts[:3] + [{**drafts[3], "actor": "officer-eve"}])[3]

    non_canonical = edited(4, payloadJson=rows[3]["payloadJson"].replace(":", ": ", 1))

    cases = [
        ("unanchored-only", "Intact chain of 10, checkpoints at 3 and 8: ok, seq 9..10 not yet anchored.",
         rows, cps),
        ("fully-anchored", "Intact chain with a checkpoint at the head.",
         rows, cps + [{"seq": 10, "headHash": chain[9]["entryHash"], "valid": True}]),
        ("empty-ledger", "No rows, no checkpoints.", [], []),
        ("actor-edited-hashes-untouched",
         "Actor of seq 2 edited, stored hashes left as they were. The checkpoint at 3 still equals the "
         "stored entryHash of seq 3, but it cannot anchor a chain that is broken at 2: not ok.",
         edited(2, actor="officer-eve"), cps),
        ("edited-own-hash-recomputed",
         "Seq 8 edited and its own entryHash recomputed: the link to seq 9 breaks, and the checkpoint at 8 "
         "differs from the recomputed head at 8 of a prefix that is valid up to 8.",
         own_hash, cps),
        ("truncated-tail", "Rows 8..10 deleted. The chain walk passes; the checkpoint at 8 has no row.",
         rows[:7], cps),
        ("consistent-full-rewrite",
         "Seq 2 changed and every hash from seq 2 on recomputed. The chain walk passes; the lowest "
         "mismatching checkpoint is reported.",
         [_row(e) for e in build_chain(rewritten)], cps),
        ("deleted-and-rewritten",
         "Seq 5 deleted, later entries renumbered and the chain recomputed (9 rows). The prefix up to the "
         "checkpoint at 3 is unchanged; the checkpoint at 8 mismatches.",
         [_row(e) for e in build_chain(deleted_rewrite)], cps),
        ("gap", "Row 6 deleted, nothing recomputed.", rows[:5] + rows[6:], cps),
        ("reordered", "Rows 6 and 7 swapped their seq numbers; stored hashes kept.", reordered, cps),
        ("duplicate-seq", "A forged, internally consistent second row with seq 4 after the original.",
         rows[:4] + [_row(forged)] + rows[4:], cps),
        ("duplicate-seq-forged-first", "Same as duplicate-seq with the forged row read first.",
         rows[:3] + [_row(forged)] + rows[3:], cps),
        ("non-canonical-payload", "Payload text of seq 4 with a space after the first colon.",
         non_canonical, cps),
        ("bad-signature", "Checkpoint at 8 fails the validity check; it anchors nothing.",
         rows, [cps[0], {**cps[1], "valid": False}]),
        ("empty-ledger-with-checkpoint", "All rows deleted; a checkpoint at 3 exists.", [], cps[:1]),
    ]
    out = []
    for name, description, case_rows, case_cps in cases:
        findings = verify(case_rows, case_cps)
        out.append({"name": name, "description": description, "rows": case_rows, "checkpoints": case_cps,
                    "findings": findings, "exitCode": exit_code(findings)})
    return out


EXPECTED_FINDINGS = {
    "unanchored-only": ["ok", "unanchored: seq 9..10"],
    "fully-anchored": ["ok"],
    "empty-ledger": ["ok"],
    "actor-edited-hashes-untouched": ["content-changed at seq 2",
                                      "unverifiable: checkpoint seq 3 (first damage at seq 2)",
                                      "unanchored: seq 1..10"],
    "edited-own-hash-recomputed": ["link-broken at seq 9", "checkpoint-mismatch at seq 8",
                                   "unanchored: seq 4..10"],
    "truncated-tail": ["checkpoint-mismatch at seq 8", "unanchored: seq 4..7"],
    "consistent-full-rewrite": ["checkpoint-mismatch at seq 3", "unanchored: seq 1..10"],
    "deleted-and-rewritten": ["checkpoint-mismatch at seq 8", "unanchored: seq 4..9"],
    "gap": ["missing seq 6", "unverifiable: checkpoint seq 8 (first damage at seq 6)", "unanchored: seq 4..10"],
    "reordered": ["link-broken at seq 6", "unverifiable: checkpoint seq 8 (first damage at seq 6)",
                  "unanchored: seq 4..10"],
    "duplicate-seq": ["link-broken at seq 4", "unverifiable: checkpoint seq 8 (first damage at seq 4)",
                      "unanchored: seq 4..10"],
    "duplicate-seq-forged-first": ["link-broken at seq 4",
                                   "unverifiable: checkpoint seq 8 (first damage at seq 4)",
                                   "unanchored: seq 4..10"],
    "non-canonical-payload": ["non-canonical payload at seq 4",
                              "unverifiable: checkpoint seq 8 (first damage at seq 4)", "unanchored: seq 4..10"],
    "bad-signature": ["bad-signature checkpoint seq 8", "unanchored: seq 4..10"],
    "empty-ledger-with-checkpoint": ["checkpoint-mismatch at seq 3"],
}


def _vector(name: str, description: str, e: dict) -> dict:
    enc = encode(e)
    h = hashlib.sha256(enc).hexdigest()
    back = decode(enc)
    assert back == e, f"{name}: round trip"
    pj = canonical_payload_json(e["payload"])
    assert is_canonical_payload_json(pj), name
    assert json.loads(pj) == e["payload"]
    return {
        "name": name,
        "description": description,
        "entry": {**e, "entryHash": h},
        "occurredAtMicros": parse_timestamp(e["occurredAt"]),
        "canonicalPayloadJson": pj,
        "encodingHex": enc.hex(),
        "entryHash": h,
    }


def build_vectors() -> dict:
    chain = build_chain(_chain_drafts())
    for i, e in enumerate(chain):
        expected_prev = GENESIS.hex() if i == 0 else chain[i - 1]["entryHash"]
        assert e["prevHash"] == expected_prev
    chain_out = []
    for e in chain:
        base = {k: v for k, v in e.items() if k != "entryHash"}
        enc = encode(base)
        chain_out.append({
            "entry": e,
            "canonicalPayloadJson": canonical_payload_json(e["payload"]),
            "encodingHex": enc.hex(),
            "entryHash": e["entryHash"],
        })

    def checkpoint(description: str, cp_seq: int, cp_at: str) -> dict:
        cp_head = chain[cp_seq - 1]["entryHash"]
        cp_key = "local-dev-1"
        signed = checkpoint_signed_bytes(cp_seq, cp_head, cp_key, cp_at)
        return {
            "description": description,
            "blobName": checkpoint_blob_name(cp_seq),
            "fields": {"formatVersion": FORMAT_VERSION, "seq": cp_seq, "headHash": cp_head,
                       "keyId": cp_key, "signedAt": cp_at},
            "signedAtMicros": parse_timestamp(cp_at),
            "signedBytesHex": signed.hex(),
            "signedBytesSha256": hashlib.sha256(signed).hexdigest(),
        }

    singles = [_vector(*v) for v in _single_vectors()]
    by_name = {v["name"]: v for v in singles}
    nfc, nfd = by_name["description-nfc"], by_name["description-nfd"]
    assert nfc["encodingHex"] != nfd["encodingHex"] and nfc["entryHash"] != nfd["entryHash"]
    assert unicodedata.normalize("NFC", nfd["entry"]["payload"]["description"]) == \
        nfc["entry"]["payload"]["description"]
    assert by_name["min-timestamp"]["occurredAtMicros"] == MIN_MICROS
    assert by_name["max-timestamp"]["occurredAtMicros"] == MAX_MICROS

    assert {e["itemId"] for e in chain[:CHECKPOINT_SEQS[1]]} == {ITEM_A, ITEM_B}
    cases = _verifier_cases(chain)
    assert {c["name"]: c["findings"] for c in cases} == EXPECTED_FINDINGS

    return {
        "spec": "docs/ledger-encoding.md",
        "formatVersion": FORMAT_VERSION,
        "generator": "contracts/reference/ledger_ref.py",
        "genesis": {"input": GENESIS_INPUT.decode("ascii"), "hash": GENESIS.hex()},
        "vectors": singles,
        "chain": {
            "description": "Ten entries of two items in one global chain. Seq 1..5: item A registered, request to "
                           "a unit, accepted, request to a person, expired. From seq 6 item B and item A "
                           "interleave: B registered, A requested to a unit, B requested to a unit, A accepted, "
                           "B accepted.",
            "entries": chain_out,
            "headSeq": len(chain),
            "headHash": chain[-1]["entryHash"],
        },
        "checkpoint": checkpoint(
            "Checkpoint over chain seq 3. Signature and keys are out of scope for vectors.",
            3, "2026-03-14T10:42:00.000000Z"),
        "crossoverCheckpoint": checkpoint(
            "Checkpoint over chain seq 8, after items A and B interleave: one head covers both items.",
            8, "2026-03-14T16:00:00.000000Z"),
        "invalidDecode": _invalid_vectors(),
        "invalidEncode": _encode_rejects(),
        "nonCanonicalPayloadJson": _non_canonical_json(),
        "verifier": {
            "description": "Verifier cases (section 9): stored rows in read order and checkpoints -> findings, "
                           "one per output line, and the exit code. Rows use the ledger columns in camelCase "
                           "with payloadJson as the stored text. `valid` stands for the section 8 validity "
                           "check (signatures are out of scope for vectors). Unless noted, rows derive from "
                           "the chain above and the checkpoints are its heads at seq 3 and 8.",
            "cases": cases,
        },
    }


def render() -> str:
    return json.dumps(build_vectors(), indent=2, ensure_ascii=True) + "\n"


def main(argv: list[str]) -> int:
    default_out = Path(__file__).resolve().parent.parent / "ledger-vectors.json"
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--check", action="store_true", help="regenerate and compare with the file; exit 1 on drift")
    ap.add_argument("--out", type=Path, default=default_out)
    args = ap.parse_args(argv)

    text = render()
    if args.check:
        current = args.out.read_text(encoding="utf-8") if args.out.exists() else ""
        if current == text:
            print(f"ok: {args.out.name} matches the reference implementation")
            return 0
        sys.stdout.writelines(difflib.unified_diff(
            current.splitlines(keepends=True), text.splitlines(keepends=True),
            fromfile=f"{args.out.name} (committed)", tofile=f"{args.out.name} (regenerated)", n=2))
        return 1
    args.out.write_text(text, encoding="utf-8", newline="\n")
    print(f"wrote {args.out}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
