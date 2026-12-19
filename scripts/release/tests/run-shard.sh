#!/usr/bin/env bash
# Run one CI shard of the release safeguards. Every test belongs to exactly one
# shard: "contracts" and "recovery-rest" take whatever the others do not name,
# so a new test is never silently left out.
set -euo pipefail

cd "$(dirname "$0")/../../.."
tests=scripts/release/tests
recovery=$tests/release-recovery.mjs
runner='^real runner and builder'
artifacts='^(published frontier|original DLL|shared sequence)'

case "${1:-}" in
  contracts)
    for file in "$tests"/test_*.py; do
      name=$(basename "$file")
      case "$name" in test_release_recovery.py | test_source_build.py) continue ;; esac
      echo "== $name"
      python3 -m unittest discover -s "$tests" -p "$name"
    done
    ;;
  source-build) python3 -m unittest discover -s "$tests" -p test_source_build.py ;;
  recovery-runner) node --test --test-name-pattern="$runner" "$recovery" ;;
  recovery-artifacts) node --test --test-name-pattern="$artifacts" "$recovery" ;;
  recovery-rest) node --test --test-skip-pattern="$runner" --test-skip-pattern="$artifacts" "$recovery" ;;
  *)
    echo "usage: $0 contracts|source-build|recovery-runner|recovery-artifacts|recovery-rest" >&2
    exit 2
    ;;
esac
