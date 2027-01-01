#!/usr/bin/env bash
# Install sif from a hosted source archive without requiring a manual clone.

set -euo pipefail

REPO_URL="${SIF_INSTALL_REPO:-https://github.com/larsholm/sif}"
REPO_URL="${REPO_URL%/}"
REF="${SIF_INSTALL_REF:-main}"
ARCHIVE_URL="${REPO_URL}/archive/refs/heads/${REF}.tar.gz"
TMP_DIR="$(mktemp -d)"

cleanup() {
    rm -rf "$TMP_DIR"
}
trap cleanup EXIT

need() {
    if ! command -v "$1" >/dev/null 2>&1; then
        echo "Missing required command: $1" >&2
        exit 1
    fi
}

need bash
need curl
need dotnet
need tar
need zip

# Pin the download to one commit and record it in the build, so sif can tell
# when the ref has moved on and offer to update itself.
COMMIT=""
if [[ "$REPO_URL" =~ ^https://github\.com/([^/]+)/([^/]+)$ ]]; then
    GH_OWNER="${BASH_REMATCH[1]}"
    GH_REPO="${BASH_REMATCH[2]%.git}"
    COMMIT="$(curl -fsSL -H "Accept: application/vnd.github.sha" -A "sif-install" \
        "https://api.github.com/repos/${GH_OWNER}/${GH_REPO}/commits/${REF}" 2>/dev/null || true)"
    if [[ "$COMMIT" =~ ^[0-9a-f]{40}$ ]]; then
        ARCHIVE_URL="${REPO_URL}/archive/${COMMIT}.tar.gz"
    else
        echo "Warning: could not resolve the commit for ${REF}; update checks will be unavailable." >&2
        COMMIT=""
    fi
fi

export SIF_INSTALL_ORIGIN="source"
export SIF_SOURCE_REPO="$REPO_URL"
export SIF_SOURCE_REF="$REF"
export SIF_SOURCE_COMMIT="$COMMIT"

echo "Downloading sif from ${REPO_URL} (${REF})..."
curl -fsSL "$ARCHIVE_URL" | tar -xz -C "$TMP_DIR" --strip-components=1

echo "Installing sif..."
bash "$TMP_DIR/sif.agent/build.sh" install
