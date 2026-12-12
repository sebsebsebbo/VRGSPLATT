#!/bin/sh
# VRGSPLATT macOS: runs a TRAINING job (PULL, SCAN) so that it never outlives the app.
# If the app (pid $1) goes away for any reason (quit, force quit, crash, killed), the job and every process under it
# (COLMAP, Brush, …) are stopped. Cancelling from the app stops this script and the job too.
# usage: job-guard.sh <app-pid> <command> [args...]
APP="$1"; shift
trap '' PIPE                # the app reads our output: once it is gone, writing must not kill this guard
set -m                      # where job control works, the job gets its own process group
"$@" &
JOB=$!
set +m

tree() {                    # the job and all its descendants, deepest first
    for c in $(pgrep -P "$1" 2>/dev/null); do tree "$c"; done
    echo "$1"
}
stop() {
    PIDS=$(tree "$JOB")
    kill -TERM -"$JOB" $PIDS 2>/dev/null
    sleep 3
    kill -KILL -"$JOB" $PIDS 2>/dev/null
}
trap 'stop; exit 143' TERM INT HUP
while kill -0 "$JOB" 2>/dev/null; do
    if ! kill -0 "$APP" 2>/dev/null; then stop; exit 143; fi   # app gone: stop quietly (nobody reads our output)
    sleep 2
done
wait "$JOB"
