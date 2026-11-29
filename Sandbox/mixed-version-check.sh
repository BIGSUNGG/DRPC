#!/usr/bin/env bash
# Mixed-version deployment check (round-2 F04, hardened in round 3 / ARCH-021).
#
# Feature negotiation (hello/ack, wire message ids 3 and 4) is opt-in: RpcEndpointOptions.EnableFeatureNegotiation
# defaults to false, so the release builds keep the V1 wire. This script proves that claim against the real previous
# release instead of a unit test double: it unpacks the baseline tag (default v3.7.0) with `git archive`, builds that
# tree's Sandbox server/client and this tree's, then runs both mixed pairings over RUDP:
#
#   new server  <-  v3.7.0 client      (old peer connecting to the new build)
#   v3.7.0 server <- new client        (new build connecting to the old peer)
#
# Each case requires the client's Add(2, 3) -> 5 answer AND the server's EchoSum callback -> 7.75, the client to exit 0,
# and the server's listener line to name the port this case allocated — so the round trip, the server-to-client call and
# the identity of both processes all have to hold. The temp trees are deleted on exit; only this script is committed, so a
# failure copies every case log to ${TMPDIR}/drpc-mixed-logs-<stamp> (override with DRPC_MIXED_LOG_DIR) and names it.
#
# Ports: every case allocates its own free UDP port, and both roles are told to use it (`--port <n>`). The baseline tag
# predates that flag and hardcodes 9050, so the harness rewrites ONLY that port literal inside its own temp copy of the
# baseline — the RPC code under test stays exactly what the tag shipped. Nothing is left listening between cases, so no
# fixed socket has to be released and there is no wait between them.
#
# Stdin: the sandbox server stops on the first stdin line, which is why an earlier version kept `<(sleep 600)` alive only
# to hold stdin open (and leaked that sleep). Both trees are launched with </dev/null now, and a redirected stdin means
# "run until killed" - so no holder process exists to leak, and no stray listener outlives the case.
#
# Usage: bash Sandbox/mixed-version-check.sh [baseline-tag]     (BASELINE_TAG env also works)
set -euo pipefail

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
baseline_tag=${1:-${BASELINE_TAG:-v3.7.0}}
work=$(mktemp -d "${TMPDIR:-/tmp}/drpc-mixed.XXXXXX")
log_dir="$work/logs"
mkdir -p "$log_dir"
per_case_server_log=''
per_case_client_log=''
passes=0

# Every role's process is tracked, including the silent writer that holds the server's stdin open: a leftover writer (or
# the process substitution this script used to leak) outlives the run and is exactly the sort of stray process that made
# the old fixed-port script flaky.
server_pid=''
client_pid=''

cleanup() {
  stop_role_all
  rm -rf "$work"
}
trap cleanup EXIT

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
  local preserved
  echo "FAIL: $1" >&2
  echo '--- server log ---' >&2
  cat "${per_case_server_log:-$log_dir/server.log}" 2>/dev/null >&2 || true
  echo '--- client log ---' >&2
  cat "${per_case_client_log:-$log_dir/client.log}" 2>/dev/null >&2 || true
  # The temp tree goes away on exit, and with it every log: a failure would leave nothing behind to explain it. Copy the
  # case logs somewhere stable and name it. The copy lives outside the repo, so it never dirties the work tree.
  preserved="${DRPC_MIXED_LOG_DIR:-${TMPDIR:-/tmp}/drpc-mixed-logs-$(date +%Y%m%d-%H%M%S)}"
  mkdir -p "$preserved" 2>/dev/null || true
  cp "$log_dir"/case-*.log "$preserved"/ 2>/dev/null || true
  echo "logs kept in: $preserved" >&2
  exit 1
}

build_tree() {
  local tree=$1 label=$2
  echo "== building $label ($tree)"
  dotnet build "$tree/Sandbox/Sandbox.Server/Sandbox.Server.csproj" -c Release -v quiet -nologo
  dotnet build "$tree/Sandbox/Sandbox.Client/Sandbox.Client.csproj" -c Release -v quiet -nologo
}

# Reads the TFM from the project instead of assuming one: a hardcoded net10.0 would silently point at a stale (or
# missing) output directory the day the projects retarget.
target_framework_of() {
  local csproj=$1
  sed -n 's:.*<TargetFramework>\([^<]*\)</TargetFramework>.*:\1:p' "$csproj" | head -1
}

dll_of() {
  local tree=$1 project=$2 csproj tfm
  csproj="$tree/Sandbox/$project/$project.csproj"
  tfm=$(target_framework_of "$csproj")
  [[ -n "$tfm" ]] || fail "could not read <TargetFramework> from $csproj"
  echo "$tree/Sandbox/$project/bin/Release/$tfm/$project.dll"
}

# A free UDP port, asked of the OS rather than picked by hand: bind port 0, read what the kernel handed out, release it.
free_udp_port() {
  local python=''
  if command -v python3 >/dev/null 2>&1; then
    python=python3
  elif command -v python >/dev/null 2>&1; then
    python=python
  fi

  if [[ -n "$python" ]]; then
    "$python" - <<'PYTHON'
import socket
sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
sock.bind(("127.0.0.1", 0))
print(sock.getsockname()[1])
sock.close()
PYTHON
    return 0
  fi

  # No Python: a random high port. A taken port makes the server exit instead of listening, which fails the case with its
  # log — a miss costs a rerun, it can never turn into a PASS.
  echo $((20000 + RANDOM % 40000))
}

# The baseline tag's sandbox programs hardcode 9050, know no --port, and stop on stdin EOF. Rewriting those three
# literals in the temp copy is what lets each case own its port and outlive /dev/null stdin; the guards below refuse an
# unexpected file shape instead of patching something else. The RPC code under test stays what the tag shipped.
patch_baseline_sandbox() {
  local tree=$1 server client
  server="$tree/Sandbox/Sandbox.Server/Program.cs"
  client="$tree/Sandbox/Sandbox.Client/Program.cs"

  grep -q 'const int Port = 9050;' "$server" \
    || fail "baseline $baseline_tag: expected 'const int Port = 9050;' in Sandbox.Server/Program.cs — update patch_baseline_sandbox"
  grep -q 'ConnectAsync("127.0.0.1", 9050, clientOptions)' "$client" \
    || fail "baseline $baseline_tag: expected the hardcoded 9050 client connect in Sandbox.Client/Program.cs — update patch_baseline_sandbox"

  sed -i 's|const int Port = 9050;|int portIndex = Array.IndexOf(args, "--port");\nint Port = portIndex >= 0 \&\& portIndex + 1 < args.Length ? int.Parse(args[portIndex + 1]) : 9050;|' "$server"
  sed -i 's|ConnectAsync("127.0.0.1", 9050, clientOptions)|ConnectAsync("127.0.0.1", args.Length >= 2 \&\& args[0] == "--port" ? int.Parse(args[1]) : 9050, clientOptions)|' "$client"
  [[ $(grep -c 'Console.ReadLine();' "$server") == 1 ]]     || fail "baseline $baseline_tag: expected exactly one 'Console.ReadLine();' in Sandbox.Server/Program.cs - update patch_baseline_sandbox"
  sed -i 's|Console.ReadLine();|if (Console.IsInputRedirected) { System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite); } else { Console.ReadLine(); }|' "$server"
}

# A mixed-version check is only meaningful against a different build: the tag must not be this very tree.
assert_baseline_is_a_different_build() {
  local tag_commit head_commit changes
  tag_commit=$(git -C "$repo_root" rev-parse "$baseline_tag^{commit}") \
    || fail "could not resolve baseline tag $baseline_tag"
  head_commit=$(git -C "$repo_root" rev-parse HEAD)
  # Porcelain, not `git diff`: a staged change is still a different build from the tag.
  changes=$(git -C "$repo_root" status --porcelain -- Source Sandbox)

  if [[ "$tag_commit" == "$head_commit" ]] && [[ -z "$changes" ]]; then
    fail "baseline $baseline_tag is this working tree (same commit, no staged/unstaged/untracked Source or Sandbox changes): there is no mixed version to check"
  fi
}

# run_case <case name> <server tree> <client tree>
run_case() {
  local name=$1 server_tree=$2 client_tree=$3
  local server_dll client_dll port slug
  server_dll=$(dll_of "$server_tree" Sandbox.Server)
  client_dll=$(dll_of "$client_tree" Sandbox.Client)
  port=$(free_udp_port)
  [[ "$port" =~ ^[0-9]+$ ]] || fail "$name: could not allocate a UDP port (got '$port')"
  # One log pair per case: a back-to-back second case used to truncate the first one's evidence.
  slug=${name//[^A-Za-z0-9]/-}
  per_case_server_log="$log_dir/case-$slug-server.log"
  per_case_client_log="$log_dir/case-$slug-client.log"

  echo
  echo "== case: $name (port $port)"
  echo "   server: $server_tree"
  echo "   client: $client_tree"

  : >"$per_case_server_log"
  : >"$per_case_client_log"

  # A redirected stdin means "run until killed" in the sandbox server, so /dev/null keeps it up with no holder process
  # to leak. Its stdout stays in the case log.
  dotnet "$server_dll" --port "$port" </dev/null >"$per_case_server_log" 2>&1 &
  server_pid=$!

  # Ready = the sandbox server announced the port this case allocated. Polling the log (not a fixed sleep) is also what
  # rules out a PASS borrowed from a stale listener on some other port.
  local ready=0
  for _ in $(seq 1 150); do
    if grep -q "RUDP listener running (127.0.0.1:$port" "$per_case_server_log" 2>/dev/null; then ready=1; break; fi
    kill -0 "$server_pid" 2>/dev/null || fail "$name: server exited before it was listening on port $port"
    sleep 0.1
  done
  [[ "$ready" == 1 ]] || fail "$name: server did not start listening on port $port within 15s"

  dotnet "$client_dll" --port "$port" </dev/null >"$per_case_client_log" 2>&1 &
  client_pid=$!

  local done_at=0
  for _ in $(seq 1 600); do
    if ! kill -0 "$client_pid" 2>/dev/null; then done_at=1; break; fi
    sleep 0.1
  done
  [[ "$done_at" == 1 ]] || fail "$name: client did not finish within 60s"

  local client_status=0
  wait "$client_pid" 2>/dev/null || client_status=$?
  client_pid=''
  [[ "$client_status" == 0 ]] || fail "$name: client exited with status $client_status"

  grep -q '\[client\] Add(2, 3) -> 5' "$per_case_client_log" \
    || fail "$name: the client never got its Add(2, 3) -> 5 answer"
  grep -q '\[client\] disconnected' "$per_case_client_log" \
    || fail "$name: the client did not reach a clean disconnect"

  # The server calls back into the client as soon as it accepts, but that is a second, independent round trip on the
  # same link: sampling the log the instant the client exits loses it whenever the reverse call lands late. Poll for a
  # bounded window instead — both roles are still up here — and a call that never completes still fails the case.
  local echoed=0
  for _ in $(seq 1 100); do
    if grep -q '\[server\] EchoSum -> 7.75' "$per_case_server_log" 2>/dev/null; then echoed=1; break; fi
    sleep 0.1
  done
  [[ "$echoed" == 1 ]] || fail "$name: the server's server-to-client EchoSum call did not complete"

  echo "   PASS  client Add(2, 3) -> 5 (exit 0)"
  echo "   PASS  server EchoSum -> 7.75"
  sed 's/^/   | /' "$per_case_client_log"
  stop_role_all
  passes=$((passes + 1))
}

echo "repo:     $repo_root"
echo "baseline: $baseline_tag"
echo "temp:     $work"

assert_baseline_is_a_different_build

mkdir -p "$work/old"
git -C "$repo_root" archive "$baseline_tag" | tar -x -C "$work/old" \
  || fail "could not unpack $baseline_tag with git archive"

patch_baseline_sandbox "$work/old"
build_tree "$work/old" "$baseline_tag"
build_tree "$repo_root" "working tree"

# Both directions, back to back: each case allocates its own port, so nothing has to drain in between.
run_case "new server + $baseline_tag client" "$repo_root" "$work/old"
run_case "$baseline_tag server + new client" "$work/old" "$repo_root"

[[ "$passes" == 2 ]] || fail "expected 2 passing cases, ran $passes"

echo
echo "MIXED-VERSION CHECK PASSED: both directions completed calls between $baseline_tag and the working tree."
