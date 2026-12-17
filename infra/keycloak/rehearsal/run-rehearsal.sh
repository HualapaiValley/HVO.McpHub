#!/usr/bin/env bash
set -euo pipefail
umask 077
exec python3 -E "$(dirname -- "${BASH_SOURCE[0]}")/rehearsal.py" "$@"
