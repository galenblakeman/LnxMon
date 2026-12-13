#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
runtime=${1:?Usage: bash packaging/smoke-headless.sh linux-x64|linux-arm64}
case "$runtime" in
    linux-x64) architecture=amd64 ;;
    linux-arm64) architecture=arm64 ;;
    *) echo "Unsupported runtime: $runtime" >&2; exit 1 ;;
esac

version=$(dotnet msbuild src/LnxMon.Cli -getProperty:Version -nologo)
output="$PWD/artifacts/releases/$runtime"
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
unset DISPLAY WAYLAND_DISPLAY
export XDG_STATE_HOME="$stage/state" DOTNET_BUNDLE_EXTRACT_BASE_DIR="$stage/dotnet"

for host in Cli Mcp; do
    tar -xf "$output/LnxMon-$host-$version-$runtime.tar.gz" -C "$stage"
    bundle="$stage/LnxMon-$host-$version-$runtime"
    test "$(find "$bundle" -mindepth 1 ! -path "$bundle/lnxmon-${host,,}" -print -quit)" = ""
    dpkg-deb -x "$output/LnxMon-$host-${version}_${architecture}.deb" "$stage/deb"
done

for layout in portable deb; do
    if [[ $layout == portable ]]; then
        cli="$stage/LnxMon-Cli-$version-$runtime/lnxmon-cli"
        mcp="$stage/LnxMon-Mcp-$version-$runtime/lnxmon-mcp"
    else
        cli="$stage/deb/usr/bin/lnxmon-cli"
        mcp="$stage/deb/usr/bin/lnxmon-mcp"
    fi
    timeout 45s python3 - "$cli" "$mcp" "$stage" "$layout" <<'PY'
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import threading

cli, mcp, stage, layout = sys.argv[1:]
snapshot = json.loads(subprocess.check_output([cli, "snapshot", "--format", "json", "--top", "2"], text=True))
assert snapshot["system"]["intervalSeconds"] > 0 and snapshot["processes"]
def traffic_report():
    return json.loads(subprocess.check_output([cli, "traffic", "--duration", "2", "--format", "json"], text=True))

def check_traffic():
    try:
        listener = socket.socket()
    except PermissionError:
        traffic = traffic_report()
        assert traffic["source"] == "observedTcp" and "partial" in traffic
        return
    with listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        with socket.create_connection(listener.getsockname()) as sender:
            receiver, _ = listener.accept()
            with receiver:
                stop = threading.Event()
                def transfer():
                    while not stop.is_set():
                        sender.sendall(b"x" * 4096)
                        receiver.recv(4096)
                        stop.wait(0.05)
                worker = threading.Thread(target=transfer)
                worker.start()
                try:
                    traffic = traffic_report()
                    owner = next(row for row in traffic["processes"] if row["pid"] == os.getpid())
                    assert owner["sentBytes"] > 0 and owner["receivedBytes"] > 0, owner
                finally:
                    stop.set()
                    worker.join()

check_traffic()
incident = str(Path(stage, layout + ".lnxincident"))
subprocess.run([cli, "record", "--file", incident, "--duration", "1"], check=True, stdout=subprocess.DEVNULL)

with subprocess.Popen([mcp], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as server:
    def request(identifier, method, parameters):
        server.stdin.write(json.dumps(dict(jsonrpc="2.0", id=identifier, method=method, params=parameters)) + "\n")
        server.stdin.flush()
        reply = json.loads(server.stdout.readline())
        assert reply["id"] == identifier and "result" in reply, reply
        return reply["result"]

    request(1, "initialize", {"protocolVersion": "2025-11-25",
        "capabilities": {}, "clientInfo": {"name": "release-smoke", "version": "1"}})
    server.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
    tools = request(2, "tools/list", {})["tools"]
    assert {"sample_performance", "get_process_network_traffic", "get_resource_trends",
            "get_live_resource_health"} <= {tool["name"] for tool in tools}
    live = request(3, "tools/call", {"name": "sample_performance", "arguments": {"durationSeconds": 1}})
    assert len(live["structuredContent"]["samples"]) == 1
    bucketed = request(5, "tools/call", {"name": "sample_performance",
        "arguments": {"durationSeconds": 2, "outputIntervalSeconds": 2}})["structuredContent"]
    assert len(bucketed["samples"]) == 1
    bucket_cpu = bucketed["samples"][0]["metrics"]["cpuPercent"]
    assert bucket_cpu["validCount"] == 2
    assert bucket_cpu["minimum"] <= bucket_cpu["average"] <= bucket_cpu["maximum"]
    saved = request(4, "tools/call", {"name": "read_incident_bundle", "arguments": {"filePath": incident}})
    assert saved["structuredContent"]["summary"]["observations"] == 2
    health = request(6, "tools/call", {"name": "get_live_resource_health", "arguments": {}})
    assert health["structuredContent"]["status"] in ("ok", "unavailable")
    assert "latencyMilliseconds" in health["structuredContent"]["disk"]
    trends = request(7, "tools/call", {"name": "get_resource_trends",
        "arguments": {"metric": "Cpu", "hours": 1}})["structuredContent"]
    assert trends["status"] == "notObserved" and trends["points"] == []
    watch = request(8, "tools/call", {"name": "start_incident_watch",
        "arguments": {"folder": stage, "metric": "ApplicationMemory", "target": "lnxmon-mcp",
                      "threshold": 1, "holdSeconds": 1, "maximumSeconds": 30}})["structuredContent"]
    assert watch["active"]
    stopped = request(9, "tools/call", {"name": "stop_incident_watch", "arguments": {}})["structuredContent"]
    assert stopped["reason"] == "stopped" and stopped["savedCount"] == 0
    server.stdin.close()
    assert server.wait(timeout=5) == 0
PY
    if [[ $layout == portable ]]; then
        timeout 60s python3 packaging/smoke-watch.py "$cli"
    fi
done
