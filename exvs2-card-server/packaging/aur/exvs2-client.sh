#!/bin/sh
# /usr/bin/exvs2-client — launch the AUR /opt install. Writes go to XDG, not /opt.
set -e
export EXVS2_PACKAGE="${EXVS2_PACKAGE:-aur}"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="${XDG_CACHE_HOME:-${HOME}/.cache}/exvs2-client/dotnet"
mkdir -p "$DOTNET_BUNDLE_EXTRACT_BASE_DIR"
exec /opt/exvs2-client/exvs2-client "$@"
