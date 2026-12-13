#!/bin/sh
# QTS App Center service lifecycle; no changes to QNAP's built-in iSCSI daemon.
set -u
NAME=IscsiTargetsQnap
BASE=$(/sbin/getcfg "$NAME" Install_Path -f /etc/config/qpkg.conf 2>/dev/null)
[ -n "$BASE" ] || BASE=$(cd "$(dirname "$0")" && pwd)
BIN="$BASE/iSCSI-Bridge-QNAP"
CONF=/etc/config/IscsiTargetsQnap
PID=/var/run/IscsiTargetsQnap.pid
export ISCSI_TARGETS_CONFIG_DIR="$CONF"
umask 077
running() {
    [ -r "$PID" ] || return 1
    pid=$(cat "$PID")
    case "$pid" in ''|*[!0-9]*) return 1;; esac
    [ "$pid" -gt 1 ] || return 1
    case "$(readlink "/proc/$pid/exe" 2>/dev/null)" in "$(readlink -f "$BIN")"|"$(readlink -f "$BASE/IscsiTargets")") ;; *) return 1;; esac
    kill -0 "$pid" 2>/dev/null
}
start() {
    running && return 0
    [ "$(uname -m)" = x86_64 ] || { echo "x86_64 required" >&2; return 1; }
    [ -x "$BIN" ] || return 1
    mkdir -p "$CONF" || return 1
    chmod 700 "$CONF" || return 1
    "$BIN" --init || return 1
    nohup "$BIN" --console </dev/null >/dev/null 2>"$CONF/startup.log" &
    echo "$!" >"$PID"
    sleep 2
    if ! running; then
        rm -f "$PID"
        echo "iSCSI target startup failed; inspect $CONF/startup.log and service.log" >&2
        return 1
    fi
}
stop() {
    if ! running; then rm -f "$PID"; return 0; fi
    kill -TERM "$pid" || return 1
    elapsed=0
    while running && [ "$elapsed" -lt 210 ]; do sleep 1; elapsed=$((elapsed+1)); done
    if running; then
        echo "Still draining physical SCSI commands; refusing to kill the process" >&2
        return 1
    fi
    rm -f "$PID"
}
case "${1:-}" in
    start) start;;
    stop) stop;;
    restart) stop && start;;
    status) if running; then echo "Running: $pid"; else echo "Stopped"; exit 1; fi;;
    admin-token) "$BIN" --admin-token;;
    admin-bind) [ "$#" -eq 2 ] || exit 2; "$BIN" --admin-bind "$2";;
    *) echo "Usage: $0 start|stop|restart|status|admin-token|admin-bind IP" >&2; exit 2;;
esac
