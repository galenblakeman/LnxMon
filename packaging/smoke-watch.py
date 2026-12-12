"""Exercise the interactive CLI through a real Linux pseudo-terminal."""

import csv
import errno
import io
import fcntl
import json
import os
from pathlib import Path
import pty
import re
import select
import signal
import shutil
import struct
import subprocess
import sys
import tempfile
import termios
import time


class Terminal:
    screen = re.compile(rb"\x1b\[H(.*?)\x1b\[J", re.DOTALL)
    color = re.compile(rb"\x1b\[[0-9;]*m")

    def __init__(self, argv, env, width=128, height=28):
        self.master, slave = pty.openpty()
        self.resize(width, height)
        try:
            self.process = subprocess.Popen(argv, stdin=slave, stdout=slave, stderr=slave, env=env)
        finally:
            os.close(slave)

    def resize(self, width, height):
        fcntl.ioctl(self.master, termios.TIOCSWINSZ, struct.pack("HHHH", height, width, 0, 0))
        if hasattr(self, "process"):
            self.process.send_signal(signal.SIGWINCH)

    def send(self, keys):
        os.write(self.master, keys.encode())

    def expect(self, *tokens):
        deadline = time.monotonic() + 8
        output = b""
        expected = tuple(token.encode() for token in tokens)
        while time.monotonic() < deadline:
            if not select.select([self.master], [], [], .2)[0]:
                continue
            try:
                chunk = os.read(self.master, 65536)
            except OSError as error:
                if error.errno != errno.EIO:
                    raise
                break
            if not chunk:
                break
            output += chunk
            if expected == (b"\x1b[?1049l",) and expected[0] in output:
                return output.decode(errors="replace")
            # A PTY read may end mid-screen, even when the renderer writes a full frame.
            for screen in self.screen.finditer(output):
                visible = self.color.sub(b"", screen[0])
                if all(token in (screen[0] if token.startswith(b"\x1b") else visible) for token in expected):
                    return screen[0].decode(errors="replace")
        raise AssertionError((tokens, output[-3000:].decode(errors="replace")))

    def quit(self):
        self.send("q")
        self.expect("\x1b[?1049l")
        assert self.process.wait(timeout=5) == 0

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        if self.process.poll() is None:
            self.process.kill()
            self.process.wait()
        os.close(self.master)



def check_connection_groups(watch, env, state):
    executable = state / "join-demo"
    shutil.copyfile(sys.executable, executable)
    executable.chmod(0o700)
    workload = """
import socket
import time

with socket.socket() as tcp, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
    tcp.bind(("127.0.0.1", 0))
    tcp.listen()
    udp.bind(("127.0.0.1", 0))
    print(udp.getsockname()[1], flush=True)
    time.sleep(30)
"""
    workers = []
    try:
        ports = []
        for _ in range(2):
            worker = subprocess.Popen([str(executable), "-c", workload], stdout=subprocess.PIPE, text=True)
            workers.append(worker)
            assert select.select([worker.stdout], [], [], 5)[0], "Demo socket was not ready"
            port = worker.stdout.readline().strip()
            assert port.isdecimal(), port
            ports.append(port)
        with Terminal(watch + ["--no-settings", "--tab", "connections", "--filter", "join-demo",
                               "--include-endpoints", "--no-color"], env) as terminal:
            table = terminal.expect("TCP traffic is off", "> join-demo")
            assert re.search(r"^> join-demo +2 +2 +— +— +— +— +4", table, re.MULTILINE), table
            terminal.send("\n")
            terminal.expect("Observed endpoints: 4 · TCP 2 · UDP 2",
                            *(f"PID {worker.pid}" for worker in workers),
                            *(f"127.0.0.1:{port}" for port in ports))
            terminal.quit()
    finally:
        for worker in workers:
            worker.terminate()
            worker.wait(timeout=5)


def check_checkpoint_recovery(watch, env, state):
    recording = state / "recovery"
    recording.mkdir()
    boot = Path("/proc/sys/kernel/random/boot_id").read_text().strip()
    checkpoint = recording / f"cli-history-{boot}.lnxincident"
    trends = recording / "cli-trends.json.gz"
    old_boot = recording / "cli-history-00000000-0000-0000-0000-000000000000.lnxincident"
    checkpoint.write_bytes(b"")
    trends.write_bytes(b"broken trends")
    old_boot.write_bytes(b"previous boot")

    with Terminal(watch + ["--no-settings", "--record-directory", str(recording)], env) as terminal:
        terminal.expect("Resident", "GiB")
        terminal.quit()

    assert not old_boot.exists()
    assert (recording / "cli-history.unreadable").read_bytes() == b""
    assert (recording / "cli-trends.unreadable").read_bytes() == b"broken trends"
    assert checkpoint.stat().st_size > 0 and trends.stat().st_size > 0

    with Terminal(watch + ["--no-settings", "--record-directory", str(recording)], env) as terminal:
        terminal.expect("Resident", "GiB")
        terminal.quit()

    checkpoint.write_bytes(b"")
    trends.write_bytes(b"second broken trends")
    with Terminal(watch + ["--no-settings", "--record-directory", str(recording)], env) as terminal:
        terminal.expect("Resident", "GiB")
        terminal.quit()

    assert (recording / "cli-trends.unreadable").read_bytes() == b"broken trends"
    assert checkpoint.read_bytes() == b"" and trends.read_bytes() == b"second broken trends"

def main(command):
    with tempfile.TemporaryDirectory() as directory:
        env = dict(os.environ, TERM="xterm-256color", XDG_STATE_HOME=directory)
        env.pop("NO_COLOR", None)
        env.pop("COLORTERM", None)
        state = Path(directory)
        recording = state / "recording"
        watch = command + ["watch"]
        selected_pid = re.compile(r"^> .{25} *(\d+) +", re.MULTILINE)
        with Terminal(watch + ["--top", "10", "--record-directory", str(recording)], env) as terminal:
            screen = terminal.expect("60s 0–100%", "\x1b[38;5;208m", "Resident", "RX", "TX", "GiB", "FDs")
            while not any(level in screen for level in "▁▂▃▄▅▆▇█"):
                screen = terminal.expect("60s 0–100%")
            for digit, (sort, column) in enumerate(zip(
                    ("cpu", "memory", "gpu", "io", "threads", "handles"),
                    ("CPU", "Resident", "GPU", "I/O", "Threads", "FDs")), 1):
                terminal.send(str(digit))
                terminal.expect(f"sort {sort} ·", f"▸{digit} {column}")
            terminal.send("1")
            terminal.expect("sort cpu ·")
            terminal.send(" ")
            terminal.expect(" · HISTORY ")
            terminal.send("\x1b[B")
            selected = terminal.expect(" · HISTORY ")
            pid = selected_pid.search(Terminal.color.sub(b"", selected.encode()).decode())[1]
            terminal.send("\x1b[15~")
            terminal.expect("VRAM")
            terminal.send("\x1bOP")
            restored = terminal.expect("Resident")
            assert selected_pid.search(Terminal.color.sub(b"", restored.encode()).decode())[1] == pid, restored
            terminal.send("p")
            terminal.expect("*")
            terminal.send(" ")
            terminal.expect(" · LIVE")
            terminal.send("\r")
            terminal.expect("Start token")
            terminal.send("\r")
            terminal.expect("Resident")
            terminal.send("g")
            terminal.expect("· grouped")
            terminal.send("/__no_such_process__\r")
            terminal.expect("Filter: __no_such_process__", "No matching observations")
            terminal.send("[")
            terminal.expect(" · HISTORY ")
            terminal.send("\x1bOS")
            terminal.expect(" · HISTORY ", "observed · U changes period")
            terminal.send(" ")
            terminal.expect("Terminal session since", "CPU share", "Lifetimes", "Last active", "GPU share")
            terminal.send("6")
            terminal.expect("▸6 Last active")
            terminal.send("a")
            terminal.expect("App Only [A]")
            terminal.send("\x1bOQ")
            terminal.expect("[S] All states", "Workers off")
            terminal.send("s")
            terminal.expect("[S] Running")
            terminal.send("s")
            terminal.expect("[S] Not running")
            terminal.send("sw")
            terminal.expect("[S] Failed", "Workers on")
            terminal.send("\x1bOR")
            terminal.expect("> [F3] Connections", "TCP traffic is off", "[R] Accounting run")
            terminal.send("1")
            terminal.expect("▸1 RX/s")
            for period in ("1 min", "5 min", "30 min", "Accounting run", "1 min"):
                terminal.send("r")
                terminal.expect(f"[R] {period}", "TCP traffic is off")
            terminal.resize(40, 12)
            terminal.expect("Resize terminal")
            terminal.resize(92, 24)
            compact = terminal.expect("TCP traffic is off")
            assert "60s 0–100%" not in compact
            terminal.quit()

        settings = json.loads((state / "lnxmon/cli/preferences.json").read_text())
        assert settings["tab"] == 2 and settings["group"] and settings["pins"], settings
        assert settings["filters"][0] == "__no_such_process__"
        assert settings["appsOnly"] == [False, False, False, True, False], settings
        assert settings["serviceStatus"] == 3 and settings["serviceWorkers"], settings
        assert settings["tabSorts"][2] == 3 and settings["trafficSeconds"] == 60, settings
        with Terminal(watch, env) as terminal:
            terminal.expect("[F3] Connections", "[R] 1 min", "TCP traffic is off")
            terminal.quit()
        legacy = state / "legacy.json"
        legacy.write_text(json.dumps({"tab": 5, "filters": ["", "", "", "", "", "retained"],
                                      "appsOnly": [False, False, False, False, False, True],
                                      "tabSorts": [0, 0, 0, 0, 0, 1]}))
        with Terminal(watch + ["--settings", str(legacy)], env) as terminal:
            terminal.expect("[F3] Connections", "▸2 TX/s", "App Only [A]", "Filter: retained")
            terminal.quit()
        with Terminal(watch + ["--no-settings", "--tab", "traffic"], env) as terminal:
            terminal.expect("[F3] Connections", "▸1 RX/s", "TCP traffic")
            terminal.quit()
        for options in (["--apps-only", "--disk2", "fixture"], ["--disk2", "fixture", "--apps-only"]):
            with Terminal(watch + ["--no-settings", *options], env) as terminal:
                terminal.expect("App Only [A]")
                terminal.quit()
        checkpoint, = recording.glob("cli-history-*.lnxincident")
        assert checkpoint.exists() and (recording / "cli-trends.json.gz").exists()
        incident = json.loads(subprocess.check_output(command + ["incident", "inspect", str(checkpoint), "--format", "json"], env=env))
        assert incident["summary"]["observations"] >= 2
        peak = json.loads(subprocess.check_output(command + ["incident", "inspect", str(checkpoint), "--peak",
                                                           "--format", "json"], env=env))
        assert len(peak["samples"]) == 1
        trends = json.loads(subprocess.check_output(command + ["history", "trends", "--cli", "--record-directory",
            str(recording), "--metric", "Cpu", "--hours", "1", "--format", "json"], env=env))
        assert trends["source"] == "cliTrends" and trends["metrics"][0]["metric"] == "Cpu"
        csv_output = subprocess.check_output(command + ["processes", "--group", "--top", "2", "--format", "csv"],
                                             env=env, text=True)
        rows = list(csv.DictReader(io.StringIO(csv_output)))
        assert rows and all(int(row["processes.members"]) >= 1 for row in rows)

        with Terminal(watch + ["--no-settings", "--no-color", "--ascii", "--record-directory", str(recording)], env) as terminal:
            screen = terminal.expect("60s 0-100%", "Resident", "----")
            assert not re.search(r"\x1b\[[0-9;]*m", screen), screen
            assert not any(character in screen for character in "▁▂▃▄▅▆▇█━─"), screen
            terminal.send("[")
            terminal.expect(" · HISTORY ")
            terminal.quit()

        check_checkpoint_recovery(watch, env, state)
        check_connection_groups(watch, env, state)

        blocked = subprocess.run(watch, env=dict(env, TERM="dumb"), stdin=subprocess.DEVNULL,
                                 capture_output=True, text=True)
        assert blocked.returncode == 2 and "requires an interactive ANSI terminal" in blocked.stderr
        print("Watch PTY checks passed for layout, color, selection, search, history, settings and recording.")


if __name__ == "__main__":
    main(sys.argv[1:])
