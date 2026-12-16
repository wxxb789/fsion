#!/bin/sh
# Verified fsion installer for Linux and macOS.
#
#   curl -fsSL https://raw.githubusercontent.com/wxxb789/fsion/main/scripts/install.sh | sh
#
# Environment overrides:
#   FSION_VERSION      release version to install (default: latest GitHub release)
#   FSION_REPO         GitHub repository (default: wxxb789/fsion)
#   FSION_INSTALL_DIR  install root; the version is appended (default: ~/.local/share/fsion)
#   FSION_BIN_DIR      directory that receives the `fsion` symlink (default: ~/.local/bin)
#   FSION_RELEASE_BASE_URL  release download root (default: https://github.com/<repo>/releases/download)
set -eu

repo="${FSION_REPO:-wxxb789/fsion}"
install_root="${FSION_INSTALL_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/fsion}"
bin_dir="${FSION_BIN_DIR:-$HOME/.local/bin}"

fail() {
    printf 'fsion install: %s\n' "$*" >&2
    exit 1
}

need() {
    command -v "$1" >/dev/null 2>&1 || fail "required command not found: $1"
}

download() {
    url="$1"
    destination="$2"
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL "$url" -o "$destination"
    elif command -v wget >/dev/null 2>&1; then
        wget -qO "$destination" "$url"
    else
        fail "curl or wget is required to download release assets"
    fi
}

sha256_of() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$1" | awk '{print $1}'
    else
        fail "sha256sum or shasum is required to verify the download"
    fi
}

need tar
need awk

case "$(uname -s)" in
    Linux) platform="linux" ;;
    Darwin) platform="osx" ;;
    *) fail "unsupported operating system: $(uname -s)" ;;
esac

case "$(uname -m)" in
    x86_64 | amd64) arch="x64" ;;
    arm64 | aarch64) arch="arm64" ;;
    *) fail "unsupported architecture: $(uname -m)" ;;
esac

if [ "$platform" = "osx" ] && [ "$arch" = "x64" ]; then
    fail "fsion does not publish macOS Intel (x64) archives; build from source instead"
fi

if [ -n "${FSION_VERSION:-}" ]; then
    version="${FSION_VERSION#v}"
else
    need sed
    tag="$(download "https://api.github.com/repos/${repo}/releases/latest" /dev/stdout | sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)"
    [ -n "$tag" ] || fail "could not resolve the latest release for ${repo}"
    version="${tag#v}"
fi

asset="fsion-${platform}-${arch}-net10.0.tar.gz"
install_dir="${install_root}/${version}"
release_base="${FSION_RELEASE_BASE_URL:-https://github.com/${repo}/releases/download}"
release_url="${release_base}/v${version}"

tmp_dir="$(mktemp -d "${TMPDIR:-/tmp}/fsion-install.XXXXXX")" || fail "could not create a temporary directory"
cleanup() {
    rm -rf "$tmp_dir"
}
trap cleanup EXIT HUP INT TERM

printf 'Downloading %s from %s...\n' "$asset" "$release_url"
download "${release_url}/${asset}" "${tmp_dir}/${asset}"
download "${release_url}/SHA256SUMS.txt" "${tmp_dir}/SHA256SUMS.txt"

expected="$(awk -v a="$asset" '$2 == a || $2 == "*" a { print $1 }' "${tmp_dir}/SHA256SUMS.txt")"
[ -n "$expected" ] || fail "SHA256SUMS.txt has no entry for ${asset}"
actual="$(sha256_of "${tmp_dir}/${asset}")"
[ "$actual" = "$expected" ] || fail "SHA-256 mismatch for ${asset}: expected ${expected}, got ${actual}"

mkdir -p "$install_dir" || fail "could not create ${install_dir}"
install_dir="$(cd "$install_dir" && pwd -P)" || fail "could not resolve ${install_dir}"
tar -xzf "${tmp_dir}/${asset}" -C "$install_dir" || fail "could not extract ${asset}"
[ -x "${install_dir}/fsion" ] || fail "extracted bundle is missing fsion"
[ -f "${install_dir}/fsiond" ] || fail "extracted bundle is missing fsiond"

mkdir -p "$bin_dir" || fail "could not create ${bin_dir}"
bin_dir="$(cd "$bin_dir" && pwd -P)" || fail "could not resolve ${bin_dir}"
ln -sf "${install_dir}/fsion" "${bin_dir}/fsion" || fail "could not link fsion into ${bin_dir}"

"${install_dir}/fsion" --version >/dev/null 2>&1 || fail "installed fsion did not start; run '${install_dir}/fsion daemon doctor' for details"
"${bin_dir}/fsion" --version >/dev/null 2>&1 || fail "linked fsion did not start; run '${bin_dir}/fsion daemon doctor' for details"

printf 'Installed fsion %s in %s\n' "$version" "$install_dir"
case ":${PATH}:" in
    *":${bin_dir}:"*) ;;
    *) printf 'Add %s to PATH to run fsion from any directory.\n' "$bin_dir" ;;
esac
