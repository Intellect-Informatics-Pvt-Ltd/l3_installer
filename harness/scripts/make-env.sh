#!/usr/bin/env bash
# Generate harness/docker/env/{pacs,nldr}.env from the committed *.env.example templates.
#
#   harness/scripts/make-env.sh                 # random root password per side, PACS id PACS-AP-0001
#   L2R2_STATE=GJ harness/scripts/make-env.sh   # PACS id PACS-GJ-0001 (any state code)
#   HARNESS_MYSQL_ROOT_PASSWORD=... make-env.sh # a chosen password (both sides)
#   make-env.sh --force                         # overwrite existing env files (a running lab's volumes keep the OLD password)
#
# The generated files are gitignored. The password never appears on this script's output.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
env_dir="$here/docker/env"
state="${L2R2_STATE:-AP}"
state="$(printf '%s' "$state" | tr '[:lower:]' '[:upper:]')"
[[ "$state" =~ ^[A-Z]{2,3}$ ]] || { echo "L2R2_STATE must be 2-3 letters, got '$state'" >&2; exit 2; }
force=0; [[ "${1:-}" == "--force" ]] && force=1

for side in pacs nldr; do
  out="$env_dir/$side.env"
  if [[ -f "$out" && $force -eq 0 ]]; then
    echo "keep  $out (exists; --force to regenerate)"; continue
  fi
  # A bounded read: `tr </dev/urandom | head` dies of SIGPIPE under pipefail.
  pw="${HARNESS_MYSQL_ROOT_PASSWORD:-$(head -c 512 /dev/urandom | LC_ALL=C tr -dc 'A-Za-z0-9' | cut -c1-24)}"
  umask 077
  sed -e "s/__GENERATED_BY_make-env.sh__/$pw/g" -e "s/__STATE__/$state/g" "$env_dir/$side.env.example" \
    | grep -v '^# TEMPLATE\|^#   harness/scripts/make-env.sh\|^# Until 13 Dec 2026' > "$out"
  echo "wrote $out (state $state)"
done
