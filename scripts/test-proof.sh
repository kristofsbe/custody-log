#!/usr/bin/env bash
# Tests that scripts/proof.sh fails closed. Run by verify.
# Part 1 drives proof.sh with a fake runner (and a fake asciinema) that misbehaves in one way per case.
# Part 2 drives it with the real runner built in the ProofCanaries configuration, whose extra
# scenarios (lint/canaries/Proof) exit early, crash, throw, skip a check or fail in cleanup.
# Every failing case must fail with exit code 1 and the expected reason; the passing controls must pass.
set -euo pipefail
cd "$(dirname "$0")/.."

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sha=$(git rev-parse HEAD)
failures=0

# expect <pass|fail> <reason substring or -> <scenario> [VAR=value...]
expect() {
  local want=$1 reason=$2 scenario=$3 output rc
  shift 3
  set +e
  output=$(env PROOF_OUT="$tmp/out" PROOF_RECORD=0 "$@" bash scripts/proof.sh "$scenario" --seed 1 2>&1)
  rc=$?
  set -e
  local label=$scenario arg
  for arg in "$@"; do
    case $arg in PROOF_RUNNER=* | PATH=*) ;; *) label+=" $arg" ;; esac
  done
  if [ "$want" = pass ] && [ "$rc" -eq 0 ]; then
    echo "ok   pass  $label"
  elif [ "$want" = fail ] && [ "$rc" -eq 1 ] && { [ "$reason" = - ] || grep -qF -- "$reason" <<<"$output"; }; then
    echo "ok   fail  $label: $reason"
  else
    echo "FAIL $label: wanted $want${reason:+ ($reason)}, got exit $rc. Output:"
    mapfile -t lines <<<"$output"
    printf '     | %s\n' "${lines[@]}"
    failures=$((failures + 1))
  fi
}

# ---------------------------------------------------------------- part 1: fake runner
cat >"$tmp/fake-runner.sh" <<'FAKE'
#!/usr/bin/env bash
set -euo pipefail
mode=${FAKE_MODE:?}
case $1 in
  catalog)
    case $mode in
      catalog-fails) exit 1 ;;
      catalog-empty) echo '{"selectsAll":[],"selectsNone":[],"scenarios":[]}' ;;
      catalog-garbage) echo 'not json' ;;
      *) echo '{"selectsAll":[],"selectsNone":[],"scenarios":[{"name":"fake","covers":["x/"],"assertions":["a","b"]}]}' ;;
    esac
    exit 0
    ;;
  run) shift ;;
  *) exit 2 ;;
esac
scenario=$1
shift
while [ $# -gt 0 ]; do
  case $1 in
    --seed) seed=$2; shift 2 ;;
    --sha) sha=$2; shift 2 ;;
    --out-root) out=$2; shift 2 ;;
    --run-id) run=$2; shift 2 ;;
    --dirty) shift ;;
    --note | --recording) shift 2 ;;
    *) exit 2 ;;
  esac
done
file=$out/$sha/$scenario/$seed/summary.json
both='[{"name":"a","passed":true,"detail":""},{"name":"b","passed":true,"detail":""}]'
# write <runId> <sha> <scenario> <seed> <completed> <passed> <assertions>
write() {
  jq -n --arg run "$1" --arg sha "$2" --arg sc "$3" --argjson seed "$4" --argjson completed "$5" \
    --argjson passed "$6" --argjson a "$7" \
    '{runId: $run, sha: $sha, scenario: $sc, seed: $seed, completed: $completed, passed: $passed, assertions: $a}' >"$file"
}
case $mode in
  good) write "$run" "$sha" "$scenario" "$seed" true true "$both" ;;
  good-exit-1) write "$run" "$sha" "$scenario" "$seed" true true "$both"; exit 1 ;;
  exit-early) exit 0 ;;
  crash) kill -ABRT $$ ;;
  crash-after-start) write "$run" "$sha" "$scenario" "$seed" false false '[]'; kill -SEGV $$ ;;
  foreign-run-id) write "0123456789abcdef0123456789abcdef" "$sha" "$scenario" "$seed" true true "$both" ;;
  wrong-sha) write "$run" "0000000000000000000000000000000000000000" "$scenario" "$seed" true true "$both" ;;
  wrong-scenario) write "$run" "$sha" "other" "$seed" true true "$both" ;;
  wrong-seed) write "$run" "$sha" "$scenario" 2 true true "$both" ;;
  not-completed) write "$run" "$sha" "$scenario" "$seed" false true "$both" ;;
  not-passed) write "$run" "$sha" "$scenario" "$seed" true false "$both" ;;
  failed-assertion) write "$run" "$sha" "$scenario" "$seed" true true \
    '[{"name":"a","passed":true,"detail":""},{"name":"b","passed":false,"detail":""}]' ;;
  missing-assertion) write "$run" "$sha" "$scenario" "$seed" true true '[{"name":"a","passed":true,"detail":""}]' ;;
  invalid-json) echo '{' >"$file" ;;
  empty-file) : >"$file" ;;
  two-objects)
    write "$run" "$sha" "$scenario" "$seed" true true "$both"
    cp "$file" "$file.one"
    cat "$file.one" "$file.one" >"$file"
    rm "$file.one"
    ;;
  array)
    write "$run" "$sha" "$scenario" "$seed" true true "$both"
    jq '[.]' "$file" >"$file.one" && mv "$file.one" "$file"
    ;;
  emptied-assertions) write "$run" "$sha" "$scenario" "$seed" true true '[]' ;;
  assertions-not-list) write "$run" "$sha" "$scenario" "$seed" true true '"a, b"' ;;
  *) exit 3 ;;
esac
FAKE

mkdir -p "$tmp/fakebin"
cat >"$tmp/fakebin/asciinema" <<'FAKE'
#!/usr/bin/env bash
# rec: FAKE_ASCIINEMA=swallow runs the command and always exits 0; skip never runs it.
[ "$1" = rec ] || exit 0
command=""
while [ $# -gt 0 ]; do
  if [ "$1" = --command ]; then command=$2; shift 2; else shift; fi
done
if [ "${FAKE_ASCIINEMA:?}" = swallow ]; then bash -c "$command" >/dev/null 2>&1 || :; fi
exit 0
FAKE
chmod +x "$tmp/fakebin/asciinema"

fake=PROOF_RUNNER="bash $tmp/fake-runner.sh"
echo "== proof.sh with a fake runner"
expect pass - fake "$fake" FAKE_MODE=good
expect fail "no summary.json" fake "$fake" FAKE_MODE=exit-early
expect fail "no summary.json" fake "$fake" FAKE_MODE=crash
expect fail "completed is not true" fake "$fake" FAKE_MODE=crash-after-start
expect fail "runner exited 1" fake "$fake" FAKE_MODE=good-exit-1
expect fail "stale or foreign summary" fake "$fake" FAKE_MODE=foreign-run-id
expect fail "is not HEAD" fake "$fake" FAKE_MODE=wrong-sha
expect fail "is not fake" fake "$fake" FAKE_MODE=wrong-scenario
expect fail "seed 2 is not 1" fake "$fake" FAKE_MODE=wrong-seed
expect fail "completed is not true" fake "$fake" FAKE_MODE=not-completed
expect fail "passed is not true" fake "$fake" FAKE_MODE=not-passed
expect fail "assertion failed: b" fake "$fake" FAKE_MODE=failed-assertion
expect fail "expected assertion missing: b" fake "$fake" FAKE_MODE=missing-assertion
expect fail "not valid JSON" fake "$fake" FAKE_MODE=invalid-json
expect fail "summary.json is empty" fake "$fake" FAKE_MODE=empty-file
expect fail "holds 2 JSON documents" fake "$fake" FAKE_MODE=two-objects
expect fail "is a JSON array, not one JSON object" fake "$fake" FAKE_MODE=array
expect fail "no assertions recorded" fake "$fake" FAKE_MODE=emptied-assertions
expect fail "assertions is not a list" fake "$fake" FAKE_MODE=assertions-not-list
expect fail "catalog exited non-zero" all "$fake" FAKE_MODE=catalog-fails
expect fail "lists no scenarios" all "$fake" FAKE_MODE=catalog-empty
expect fail "not valid catalog JSON" all "$fake" FAKE_MODE=catalog-garbage

# A passing summary left by an earlier run must not count when this run writes nothing.
stale_dir="$tmp/out/$sha/fake/1"
mkdir -p "$stale_dir"
jq -n --arg sha "$sha" '{runId: "earlier", sha: $sha, scenario: "fake", seed: 1, completed: true, passed: true,
  assertions: [{name: "a", passed: true, detail: ""}, {name: "b", passed: true, detail: ""}]}' >"$stale_dir/summary.json"
expect fail "no summary.json" fake "$fake" FAKE_MODE=exit-early

# Recording path: asciinema may swallow the exit code or never run the command.
echo "== proof.sh recording through a fake asciinema"
expect pass - fake "$fake" FAKE_MODE=good PROOF_RECORD=auto PATH="$tmp/fakebin:$PATH" FAKE_ASCIINEMA=swallow
expect fail "no summary.json" fake "$fake" FAKE_MODE=crash PROOF_RECORD=auto PATH="$tmp/fakebin:$PATH" FAKE_ASCIINEMA=swallow
expect fail "no summary.json" fake "$fake" FAKE_MODE=good PROOF_RECORD=auto PATH="$tmp/fakebin:$PATH" FAKE_ASCIINEMA=skip

# ---------------------------------------------------------------- part 2: real runner, canary scenarios
echo "== proof.sh with the real runner and lint/canaries/Proof"
dotnet build proof/runner/CustodyLog.Proof.csproj -c ProofCanaries -nologo -v quiet -clp:NoSummary >"$tmp/build.log" 2>&1 ||
  {
    cat "$tmp/build.log"
    echo "test-proof FAILED: canary runner build failed"
    exit 1
  }
real=PROOF_RUNNER="dotnet proof/runner/bin/ProofCanaries/net10.0/CustodyLog.Proof.dll"
expect pass - canary-pass "$real"
expect fail "completed is not true" canary-exit-early "$real"
expect fail "runner exited 134" canary-crash "$real"
expect fail "assertion failed: scenario completed without exception" canary-throws "$real"
expect fail "expected assertion missing: second check" canary-partial "$real"
expect fail "assertion failed: assertions match catalog" canary-undeclared "$real"
expect fail "assertion failed: cleanup" canary-cleanup-throws "$real"

if [ "$failures" -ne 0 ]; then
  echo "test-proof FAILED: $failures case(s)"
  exit 1
fi
echo "test-proof ok: proof.sh fails closed in every case"
