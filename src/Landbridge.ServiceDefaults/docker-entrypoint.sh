#!/bin/sh
set -eu

DLL_PATH="$1"
shift

KEYS_DIR="${Landbridge__DataProtectionKeysDir:-}"
TARGET_UID="${APP_UID:-1654}"

if [ "$(id -u)" = "0" ]; then
    case "$KEYS_DIR" in
        ""|"/"|"/app"|"/app/"*|"/bin"|"/usr"|"/etc"|"/lib"*)
            ;;
        *)
            mkdir -p "$KEYS_DIR"
            chown -R "${TARGET_UID}:${TARGET_UID}" "$KEYS_DIR"
            chmod 0700 "$KEYS_DIR"
            ;;
    esac
    if command -v setpriv >/dev/null 2>&1; then
        exec setpriv --reuid="$TARGET_UID" --regid="$TARGET_UID" --init-groups dotnet "$DLL_PATH" "$@"
    fi
    exec su -s /bin/sh app -c 'exec dotnet "$0" "$@"' "$DLL_PATH" "$@"
fi

exec dotnet "$DLL_PATH" "$@"
