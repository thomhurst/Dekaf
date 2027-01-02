#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
temp_root="$(mktemp -d)"
ryuk_image="testcontainers/ryuk:0.14.0@sha256:7c1a8a9a47c780ed0f983770a662f80deb115d95cce3e2daa3d12115b8cd28f0"
eventhubs_image="mcr.microsoft.com/azure-messaging/eventhubs-emulator:2.2.1@sha256:be413f0d59541621879e6d197d73f64f3b3ac5fa45861641fdc1430252b8b44b"
azurite_image="mcr.microsoft.com/azure-storage/azurite:3.36.0@sha256:76b8127d608fab8287a14a4bfeb9a5502cdcffb4bf1e86f09f324ebb0e70edba"
watchdog_log="$temp_root/watchdog.log"

# The watchdog tests time out on purpose, so their output goes to a file. On failure it is printed
# with a prefix: GitHub runs a workflow command such as ::error:: only at the start of a line.
cleanup() {
  local status=$?
  if [ "$status" -ne 0 ] && [ -s "$watchdog_log" ]; then
    sed 's/^/watchdog| /' "$watchdog_log" >&2 || true
  fi
  rm -rf "$temp_root"
}
trap cleanup EXIT

# Run against the actual prebuilt executable in CI. Use the production runner
# so discovery and execution cannot drift to different filters.
if [ "${1:-}" = "--discovery" ] && [ $# -eq 2 ]; then
  cd "$repo_root"
  for category in ShareConsumer ShareConsumerCore ShareConsumerOther; do
    if ! bash scripts/run-integration-categories.sh "$2" "$category" --list-tests > "$temp_root/$category.txt"; then
      cat "$temp_root/$category.txt" >&2
      exit 1
    fi
  done
  python3 - "$temp_root" <<'PY'
import pathlib
import re
import sys

root = pathlib.Path(sys.argv[1])

def discover(category):
    output = (root / f"{category}.txt").read_text(encoding="utf-8-sig")
    summary = re.search(r"^Test discovery summary: found (\d+) test\(s\)", output, re.MULTILINE)
    if summary is None:
        raise SystemExit(f"{category}: missing discovery summary\n{output}")
    # MTP lists indented display names before the summary. Reject ambiguous
    # names and format changes rather than silently collapsing test identities.
    names = [line.strip() for line in output[:summary.start()].splitlines() if line.startswith("  ")]
    if not names or len(names) != int(summary[1]) or len(names) != len(set(names)):
        raise SystemExit(f"{category}: empty, ambiguous, or unrecognized discovery output\n{output}")
    return set(names)

original = discover("ShareConsumer")
core = discover("ShareConsumerCore")
other = discover("ShareConsumerOther")
overlap = core & other
missing = original - (core | other)
extra = (core | other) - original
if overlap or missing or extra:
    raise SystemExit(f"Invalid ShareConsumer partition: overlap={sorted(overlap)}, missing={sorted(missing)}, extra={sorted(extra)}")
print(f"ShareConsumer discovery verified: {len(original)} tests = {len(core)} core + {len(other)} other; no overlap or omissions.")
PY
  exit 0
elif [ $# -ne 0 ]; then
  echo "Usage: $0 [--discovery <net10.0|net11.0|aot>]" >&2
  exit 2
fi

mkdir -p "$temp_root/scripts" \
  "$temp_root/fake-bin" \
  "$temp_root/artifacts/aot/integration" \
  "$temp_root/tests/Dekaf.Tests.Integration/bin/Release/net10.0"
cp "$repo_root/scripts/run-integration-categories.sh" "$temp_root/scripts/"
cp "$repo_root/scripts/prepull-kafka-images.sh" "$temp_root/scripts/"

fake_runner='#!/usr/bin/env bash
printf "%s\n" "$*" >> "$CALLS_FILE"'
printf '%s\n' "$fake_runner" > "$temp_root/artifacts/aot/integration/Dekaf.Tests.Integration"
printf '%s\n' "$fake_runner" > "$temp_root/tests/Dekaf.Tests.Integration/bin/Release/net10.0/Dekaf.Tests.Integration"

export CALLS_FILE="$temp_root/calls.log"
export INTEGRATION_WATCHDOG_POLL_SECONDS=1
cd "$temp_root"

bash scripts/run-integration-categories.sh aot "Messaging,Interop,Serialization"
if grep -q 'Category=Interop' "$CALLS_FILE"; then
  echo "NativeAOT run included Interop category" >&2
  exit 1
fi
grep -q 'Category=Messaging' "$CALLS_FILE"
grep -q 'Category=Serialization' "$CALLS_FILE"

: > "$CALLS_FILE"
bash scripts/run-integration-categories.sh net10.0 "Messaging,Interop,Serialization,EventHubs"
grep -q 'Category=Interop' "$CALLS_FILE"
grep -q 'Category=Serialization' "$CALLS_FILE"
grep -q 'Category=EventHubs' "$CALLS_FILE"

# Preserve complementary category filters in managed and NativeAOT lanes.
# The original unsplit category remains available too.
for framework in net10.0 aot; do
  : > "$CALLS_FILE"
  bash scripts/run-integration-categories.sh "$framework" "ShareConsumer,ShareConsumerCore,ShareConsumerOther,Resilience,ResilienceOther"
  [ "$(wc -l < "$CALLS_FILE")" -eq 5 ]
  grep -Fq -- '--treenode-filter /**[Category=Resilience] --results-directory TestResults/Resilience' "$CALLS_FILE"
  grep -Fq -- '--treenode-filter /**[(Category=Resilience)&(Category!=Consumer)&(Category!=Transaction)] --results-directory TestResults/ResilienceOther' "$CALLS_FILE"
  grep -Fq -- '--treenode-filter /**[Category=ShareConsumer] --results-directory TestResults/ShareConsumer' "$CALLS_FILE"
  grep -Fq -- '--treenode-filter /**[(Category=ShareConsumer)&(Category=ShareConsumerCore)] --results-directory TestResults/ShareConsumerCore' "$CALLS_FILE"
  grep -Fq -- '--treenode-filter /**[(Category=ShareConsumer)&(Category!=ShareConsumerCore)] --results-directory TestResults/ShareConsumerOther' "$CALLS_FILE"
  if grep -Fq -- '--ignore-exit-code' "$CALLS_FILE"; then
    echo "Explicit integration categories must fail when no tests are selected" >&2
    exit 1
  fi
done

# Discovery uses the same filters and reaches the runner without executing tests.
: > "$CALLS_FILE"
bash scripts/run-integration-categories.sh net10.0 "ShareConsumerCore" --list-tests
grep -Fq -- '--treenode-filter /**[(Category=ShareConsumer)&(Category=ShareConsumerCore)]' "$CALLS_FILE"
grep -Fq -- '--list-tests --no-ansi' "$CALLS_FILE"
if bash scripts/run-integration-categories.sh net10.0 "ShareConsumerCore" --invalid; then
  echo "Integration runner accepted an unknown discovery option" >&2
  exit 1
fi

# The catch-all follows the matrix and excludes the parent of each virtual category.
: > "$CALLS_FILE"
INTEGRATION_TEST_MATRIX_JSON='{"groups":["produce","consume","resilience","core","other","future","catch-all"],"categories":{"produce":"Producer,Transaction","consume":"Consumer","resilience":"ResilienceOther","core":"ShareConsumerCore","other":"ShareConsumerOther","future":"FutureCategory","catch-all":"CatchAll"}}' \
  bash scripts/run-integration-categories.sh net10.0 "CatchAll" --list-tests
grep -Fq -- '--treenode-filter /**[(Category!=EventHubs)&(Category!=Redpanda)&(Category!=Producer)&(Category!=Transaction)&(Category!=Consumer)&(Category!=Resilience)&(Category!=ShareConsumer)&(Category!=FutureCategory)]' "$CALLS_FILE"
grep -Fq -- '--ignore-exit-code 8' "$CALLS_FILE"
if INTEGRATION_TEST_MATRIX_JSON= bash scripts/run-integration-categories.sh net10.0 "CatchAll"; then
  echo "Catch-all accepted a missing matrix category map" >&2
  exit 1
fi
if INTEGRATION_TEST_MATRIX_JSON='{"groups":["resilience","catch-all"],"categories":{"resilience":"ResilienceOther","catch-all":"CatchAll"}}' \
  bash scripts/run-integration-categories.sh net10.0 "CatchAll"; then
  echo "Catch-all excluded resilience tests without their covering jobs" >&2
  exit 1
fi
if INTEGRATION_TEST_MATRIX_JSON='{"groups":["catch-all"],"categories":{"produce":"Producer","catch-all":"CatchAll"}}' \
  bash scripts/run-integration-categories.sh net10.0 "CatchAll"; then
  echo "Catch-all excluded an unscheduled category" >&2
  exit 1
fi

# Test-owned constraints must apply equally to direct runs, managed CI, and AOT.
for framework in net10.0 aot; do
  : > "$CALLS_FILE"
  bash scripts/run-integration-categories.sh "$framework" "Producer,Compression,EventHubs,NetworkPartition,ShareConsumer,ShareConsumerCore,ShareConsumerOther,ShareConsumerAdmin,Serialization"
  [ "$(wc -l < "$CALLS_FILE")" -eq 9 ]
  if grep -Fq -- '--maximum-parallel-tests' "$CALLS_FILE"; then
    echo "Integration runner overrides test-owned parallelism" >&2
    exit 1
  fi
done

# NativeAOT has no diagnostics IPC server, so --hangdump is JIT-only.
: > "$CALLS_FILE"
bash scripts/run-integration-categories.sh aot "Serialization"
if grep -Fq -- '--hangdump' "$CALLS_FILE"; then
  echo "NativeAOT run requested an MTP hang dump, which cannot attach to an AOT process" >&2
  exit 1
fi
: > "$CALLS_FILE"
bash scripts/run-integration-categories.sh net10.0 "Serialization"
grep -Fq -- '--hangdump --hangdump-timeout 5m' "$CALLS_FILE"

# A stalled AOT category is killed at its deadline after native stacks and a
# core are captured next to its test results.
mkdir -p "$temp_root/watchdog-bin"
printf '%s\n' '#!/usr/bin/env bash' 'exec "$@"' > "$temp_root/watchdog-bin/sudo"
printf '%s\n' '#!/usr/bin/env bash' 'printf "%s\n" "$*" >> "$WATCHDOG_CALLS_FILE"' 'echo "Thread 1 (LWP 42) in RhpWaitForFinalizerRequest"' \
  > "$temp_root/watchdog-bin/gdb"
printf '%s\n' '#!/usr/bin/env bash' 'printf "gcore %s\n" "$*" >> "$WATCHDOG_CALLS_FILE"' 'printf core > "$2.$3"' \
  > "$temp_root/watchdog-bin/gcore"
chmod +x "$temp_root/watchdog-bin/"*
printf '%s\n' '#!/usr/bin/env bash' 'exec sleep 60' > "$temp_root/artifacts/aot/integration/Dekaf.Tests.Integration"
export WATCHDOG_CALLS_FILE="$temp_root/watchdog-calls"
status=0
PATH="$temp_root/watchdog-bin:$PATH" \
  INTEGRATION_WATCHDOG_CATEGORY_SECONDS=1 \
  INTEGRATION_WATCHDOG_POLL_SECONDS=1 \
  bash scripts/run-integration-categories.sh aot "Serialization,Producer" > "$watchdog_log" 2>&1 || status=$?
[ "$status" -eq 124 ]
grep -q '^::error::Category Serialization hit its watchdog deadline after ' "$watchdog_log"
grep -Fq -- '-batch' "$WATCHDOG_CALLS_FILE"
grep -Fq 'thread apply all bt' "$WATCHDOG_CALLS_FILE"
grep -q '^gcore -o TestResults/Serialization/core ' "$WATCHDOG_CALLS_FILE"
ls TestResults/Serialization/native-stacks-*.txt >/dev/null
grep -q 'RhpWaitForFinalizerRequest' TestResults/Serialization/native-stacks-*.txt
ls TestResults/Serialization/core.*.gz >/dev/null
if [ -d TestResults/Producer ]; then
  echo "Watchdog failure did not stop the category loop" >&2
  exit 1
fi
# The job-level deadline wins over a longer category deadline.
rm -rf TestResults
status=0
PATH="$temp_root/watchdog-bin:$PATH" \
  INTEGRATION_WATCHDOG_DEADLINE_EPOCH="$(date +%s)" \
  INTEGRATION_WATCHDOG_CATEGORY_SECONDS=600 \
  bash scripts/run-integration-categories.sh aot "Consumer" > "$watchdog_log" 2>&1 || status=$?
[ "$status" -eq 124 ]
grep -q '^::error::Category Consumer hit its watchdog deadline after ' "$watchdog_log"
ls TestResults/Consumer/native-stacks-*.txt >/dev/null
: > "$watchdog_log"
printf '%s\n' "$fake_runner" > "$temp_root/artifacts/aot/integration/Dekaf.Tests.Integration"

grep -Fq "\"$ryuk_image\"" "$repo_root/.github/workflows/ci.yml"
grep -Fq "\"$ryuk_image\"" "$repo_root/.github/workflows/integration-groups.yml"
grep -Fq "\"$eventhubs_image\"" "$repo_root/.github/workflows/ci.yml"
grep -Fq "\"$azurite_image\"" "$repo_root/.github/workflows/ci.yml"

fake_docker='#!/usr/bin/env bash
printf "%s\n" "$*" >> "$DOCKER_CALLS_FILE"
if [ "$1" = "pull" ]; then
  attempts="$(cat "$DOCKER_ATTEMPTS_FILE" 2>/dev/null || printf "0")"
  attempts=$((attempts + 1))
  printf "%s" "$attempts" > "$DOCKER_ATTEMPTS_FILE"
  [ "$attempts" -gt "${DOCKER_FAIL_UNTIL:-0}" ]
fi'
fake_sleep='#!/usr/bin/env bash
printf "%s\n" "$*" >> "$SLEEP_CALLS_FILE"'
fake_timeout='#!/usr/bin/env bash
printf "%s\n" "$1" >> "$TIMEOUT_CALLS_FILE"
shift
"$@"'
printf '%s\n' "$fake_docker" > "$temp_root/fake-bin/docker"
printf '%s\n' "$fake_sleep" > "$temp_root/fake-bin/sleep"
printf '%s\n' "$fake_timeout" > "$temp_root/fake-bin/timeout"
chmod +x "$temp_root/fake-bin/docker" "$temp_root/fake-bin/sleep" "$temp_root/fake-bin/timeout"

export PATH="$temp_root/fake-bin:$PATH"
export DOCKER_ATTEMPTS_FILE="$temp_root/docker-attempts"
export DOCKER_CALLS_FILE="$temp_root/docker-calls"
export SLEEP_CALLS_FILE="$temp_root/sleep-calls"
export TIMEOUT_CALLS_FILE="$temp_root/timeout-calls"

export DOCKER_FAIL_UNTIL=1
bash scripts/prepull-kafka-images.sh 4.3.1
[ "$(cat "$DOCKER_ATTEMPTS_FILE")" -eq 2 ]
[ ! -s "$SLEEP_CALLS_FILE" ]
[ "$(cat "$TIMEOUT_CALLS_FILE")" = $'60s\n30s' ]
grep -qx 'pull apache/kafka:4.3.1' "$DOCKER_CALLS_FILE"
grep -qx 'pull mirror.gcr.io/apache/kafka:4.3.1' "$DOCKER_CALLS_FILE"
grep -qx 'tag mirror.gcr.io/apache/kafka:4.3.1 apache/kafka:4.3.1' "$DOCKER_CALLS_FILE"

rm -f "$DOCKER_ATTEMPTS_FILE" "$DOCKER_CALLS_FILE" "$SLEEP_CALLS_FILE" "$TIMEOUT_CALLS_FILE"
export DOCKER_FAIL_UNTIL=2
bash scripts/prepull-kafka-images.sh 4.3.1
[ "$(cat "$DOCKER_ATTEMPTS_FILE")" -eq 3 ]
[ "$(cat "$SLEEP_CALLS_FILE")" = '15' ]
[ "$(cat "$TIMEOUT_CALLS_FILE")" = $'60s\n30s\n60s' ]

rm -f "$DOCKER_ATTEMPTS_FILE" "$DOCKER_CALLS_FILE" "$SLEEP_CALLS_FILE" "$TIMEOUT_CALLS_FILE"
export GITHUB_ENV="$temp_root/github-env"
export DOCKER_FAIL_UNTIL=1
bash scripts/prepull-kafka-images.sh "$ryuk_image"
grep -Fqx "TESTCONTAINERS_RYUK_CONTAINER_IMAGE=mirror.gcr.io/$ryuk_image" "$GITHUB_ENV"
grep -Fqx "pull $ryuk_image" "$DOCKER_CALLS_FILE"
grep -Fqx "pull mirror.gcr.io/$ryuk_image" "$DOCKER_CALLS_FILE"
grep -Fqx "tag mirror.gcr.io/$ryuk_image ${ryuk_image%@*}" "$DOCKER_CALLS_FILE"

rm -f "$DOCKER_ATTEMPTS_FILE" "$DOCKER_CALLS_FILE" "$TIMEOUT_CALLS_FILE"
export DOCKER_FAIL_UNTIL=0
bash scripts/prepull-kafka-images.sh 4.3.1 4.2.1 4.3.1 "$ryuk_image"
[ "$(grep -c '^pull ' "$DOCKER_CALLS_FILE")" -eq 3 ]
grep -qx 'pull apache/kafka:4.2.1' "$DOCKER_CALLS_FILE"
grep -qx 'pull apache/kafka:4.3.1' "$DOCKER_CALLS_FILE"
grep -Fqx "pull $ryuk_image" "$DOCKER_CALLS_FILE"
[ "$(grep -cx '60s' "$TIMEOUT_CALLS_FILE")" -eq 3 ]

# Large images (Schema Registry) take caller-provided per-attempt budgets.
rm -f "$DOCKER_ATTEMPTS_FILE" "$DOCKER_CALLS_FILE" "$TIMEOUT_CALLS_FILE"
export DOCKER_FAIL_UNTIL=1
PREPULL_TIMEOUT=240s PREPULL_MIRROR_TIMEOUT=200s \
  bash scripts/prepull-kafka-images.sh "confluentinc/cp-schema-registry:7.9.0"
[ "$(cat "$TIMEOUT_CALLS_FILE")" = $'240s\n200s' ]
grep -qx 'pull mirror.gcr.io/confluentinc/cp-schema-registry:7.9.0' "$DOCKER_CALLS_FILE"

echo "run-integration-categories tests passed"
