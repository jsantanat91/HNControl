#!/usr/bin/env bash
set -euo pipefail
umask 077

if (( $# < 3 )); then
    echo 'Uso: backup.sh sistema servicio_pg ruta_absoluta [ruta_absoluta ...]' >&2
    exit 64
fi
system=$1
pg_service=$2
shift 2

case "$system" in
    control|support|nextcloud|openproject) ;;
    *) echo 'Sistema de respaldo inválido.' >&2; exit 64 ;;
esac
if [[ ! "$pg_service" =~ ^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,63}$ ]]; then
    echo 'Servicio de PostgreSQL inválido.' >&2
    exit 64
fi
case "${RESTIC_REPOSITORY:-}" in
    sftp:*|s3:https://*|rest:https://*) ;;
    *) echo 'Configura un repositorio remoto restic HTTPS o SFTP.' >&2; exit 78 ;;
esac
for source in "$@"; do
    if [[ "$source" != /* || "$source" == / || ! -e "$source" ]]; then
        echo 'Cada origen debe ser una ruta absoluta existente de los datos o la configuración.' >&2
        exit 66
    fi
done
command -v pg_dump >/dev/null
command -v restic >/dev/null

run="$(date -u +%Y%m%dT%H%M%SZ)-$$"
export PGCONNECT_TIMEOUT=15
export PGSERVICE="$pg_service"

trap 'status=$?; printf "SGSI backup %s %s failed exit=%s\n" "$system" "$run" "$status" >&2; exit "$status"' ERR
restic backup --tag "$system" --tag "$run" --tag database --stdin-filename "$system.pgdump" --stdin-from-command -- pg_dump --format=custom --no-owner --no-privileges --no-password
restic backup --tag "$system" --tag "$run" --tag files -- "$@"
printf 'SGSI backup %s %s complete\n' "$system" "$run"
