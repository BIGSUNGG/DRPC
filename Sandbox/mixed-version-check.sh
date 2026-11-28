#!/usr/bin/env bash
# Mixed-version deployment check (round-2 F04).
#
# Feature negotiation (hello/ack, wire message ids 3 and 4) is opt-in: RpcEndpointOptions.EnableFeatureNegotiation
# defaults to false, so the release builds keep the V1 wire. This script proves that claim against the real previous
# release instead of a unit test double: it unpacks the baseline tag (default v3.7.0) with `git archive`, builds that
# tree's Sandbox server/client and this tree's, then runs both mixed pairings over RUDP:
#
#   new server  <-  v3.7.0 client      (old peer connecting to the new build)
#   v3.7.0 server <- new client        (new build connecting to the old peer)
#
# Each case requires the client's Add(2, 3) -> 5 answer AND the server's EchoSum callback -> 7.75, so the round trip and
# the server-to-client call both have to work. The temp trees are deleted on exit; only this script is committed.
#
# Usage: bash Sandbox/mixed-version-check.sh [baseline-tag]     (BASELINE_TAG env also works)
set -euo pipefail

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
baseline_tag=${1:-${BASELINE_TAG:-v3.7.0}}
work=$(mktemp -d "${TMPDIR:-/tmp}/drpc-mixed.XXXXXX")
log_dir="$work/logs"
mkdir -p "$log_dir"

cleanup() {
  # Kill both roles before removing anything, or a server keeps port 9050 (and the log files) alive.
  stop_role_all
  rm -rf "$work"
}
trap cleanup EXIT

server_pid=''
client_pid=''

stop_role() {
  local pid=$1
  if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
    kill "$pid" 2>/dev/null || true
    for _ in $(seq 1 50); do
      kill -0 "$pid" 2>/dev/null || return 0
      sleep 0.1
    done
    kill -9 "$pid" 2>/dev/null || true
  fi
}

stop_role_all() {
  stop_role "$client_pid"
  stop_role "$server_pid"
  client_pid=''
  server_pid=''
}

fail() {
  echo "FAIL: $1" >&2
  echo '--- server log ---' >&2
  cat "$log_dir/server.log" 2>/dev/null >&2 || true
  echo '--- client log ---' >&2
  cat "$log_dir/client.log" 2>/dev/null >&2 || true
  exit 1
}

build_tree() {
  local tree=$1 label=$2
  echo "== building $label ($tree)"
  dotnet build "$tree/Sandbox/Sandbox.Server/Sandbox.Server.csproj" -c Release -v quiet -nologo
  dotnet build "$tree/Sandbox/Sandbox.Client/Sandbox.Client.csproj" -c Release -v quiet -nologo
}

dll_of() {
  local tree=$1 project=$2
  echo "$tree/Sandbox/$project/bin/Release/net10.0/$project.dll"
}

# run_case <case name> <server tree> <client tree>
run_case() {
  local name=$1 server_tree=$2 client_tree=$3
  local server_dll client_dll
  server_dll=$(dll_of "$server_tree" Sandbox.Server)
  client_dll=$(dll_of "$client_tree" Sandbox.Client)

  echo
  echo "== case: $name"
  echo "   server: $server_tree"
  echo "   client: $client_tree"

  : >"$log_dir/server.log"
  : >"$log_dir/client.log"

  # The sandbox server stops on the first stdin line (Console.ReadLine). A background job with an inherited, already
  # closed stdin reads EOF at once and exits before the client connects, so give it a pipe that never delivers: the
  # substitution keeps the fd open for the length of the case.
  dotnet "$server_dll" < <(sleep 600) >"$log_dir/server.log" 2>&1 &
  server_pid=$!

  # Ready = the sandbox server announced its listener; probing for the log line avoids a fixed sleep race.
  local ready=0
  for _ in $(seq 1 150); do
    if grep -q 'RUDP listener running' "$log_dir/server.log" 2>/dev/null; then ready=1; break; fi
    kill -0 "$server_pid" 2>/dev/null || fail "$name: server exited before it was listening"
    sleep 0.1
  done
  [[ "$ready" == 1 ]] || fail "$name: server did not start listening within 15s"

  dotnet "$client_dll" </dev/null >"$log_dir/client.log" 2>&1 &
  client_pid=$!

  local done_at=0
  for _ in $(seq 1 600); do
    if ! kill -0 "$client_pid" 2>/dev/null; then done_at=1; break; fi
    sleep 0.1
  done
  [[ "$done_at" == 1 ]] || fail "$name: client did not finish within 60s"

  wait "$client_pid" 2>/dev/null || true
  client_pid=''

  grep -q '\[client\] Add(2, 3) -> 5' "$log_dir/client.log" \
    || fail "$name: the client never got its Add(2, 3) -> 5 answer"
  grep -q '\[client\] disconnected' "$log_dir/client.log" \
    || fail "$name: the client did not reach a clean disconnect"
  grep -q '\[server\] EchoSum -> 7.75' "$log_dir/server.log" \
    || fail "$name: the server's server-to-client EchoSum call did not complete"

  echo "   PASS  client Add(2, 3) -> 5"
  echo "   PASS  server EchoSum -> 7.75"
  sed 's/^/   | /' "$log_dir/client.log"
  stop_role_all
}

echo "repo:     $repo_root"
echo "baseline: $baseline_tag"
echo "temp:     $work"

mkdir -p "$work/old"
git -C "$repo_root" archive "$baseline_tag" | tar -x -C "$work/old" \
  || fail "could not unpack $baseline_tag with git archive"

build_tree "$work/old" "$baseline_tag"
build_tree "$repo_root" "working tree"

run_case "new server + $baseline_tag client" "$repo_root" "$work/old"
sleep 1   # the sandbox server's UDP port (9050) is fixed, so the next case waits for the socket to be released
run_case "$baseline_tag server + new client" "$work/old" "$repo_root"

echo
echo "MIXED-VERSION CHECK PASSED: both directions completed calls between $baseline_tag and the working tree."
