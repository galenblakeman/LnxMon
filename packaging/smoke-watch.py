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
import struct
import subprocess
import sys
import tempfile
import termios
import time


class Terminal:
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
            if all(token.encode() in output for token in tokens):
                return output.decode(errors="replace")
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


def main(command):
    with tempfile.TemporaryDirectory() as directory:
        env = dict(os.environ, TERM="xterm-256color", XDG_STATE_HOME=directory)
        env.pop("NO_COLOR", None)
        state = Path(directory)
        recording = state / "recording"
        watch = command + ["watch"]
        with Terminal(watch + ["--top", "10", "--record-directory", str(recording)], env) as terminal:
            screen = terminal.expect("last 60s", "\x1b[38;5;208m", "Resident", "RX", "TX")
            while not any(level in screen for level in "▁▂▃▄▅▆▇█"):
                screen = terminal.expect("last 60s")
            for digit, sort in enumerate(("cpu", "memory", "gpu", "io", "threads", "handles"), 1):
                terminal.send(str(digit))
                terminal.expect(f"sort {sort} ·", "Resident")
            terminal.send("1")
            terminal.expect("sort cpu ·")
            terminal.send("p")
            terminal.expect("*")
            terminal.send("\r")
            terminal.expect("Start token")
            terminal.send("\r")
            terminal.expect("Resident")
            terminal.send("g")
            terminal.expect("· grouped")
            terminal.send("/__no_such_process__\r")
            terminal.expect("Filter: __no_such_process__", "No matching observations")
            terminal.send("[")
            terminal.expect("History")
            terminal.send("\x1bOS")
            terminal.expect("History", "observed · U changes period")
            terminal.send(" ")
            terminal.expect("Terminal session since")
            terminal.send("\x1b[17~")
            terminal.expect("TCP traffic is off")
            terminal.resize(40, 12)
            terminal.expect("Resize terminal")
            terminal.resize(92, 24)
            compact = terminal.expect("TCP traffic is off")
            assert "last 60s" not in compact
            terminal.quit()

        settings = json.loads((state / "lnxmon/cli/preferences.json").read_text())
        assert settings["tab"] == 5 and settings["group"] and settings["pins"], settings
        assert settings["filters"][0] == "__no_such_process__"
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
            screen = terminal.expect("last 60s", "Resident", "----")
            assert not re.search(r"\x1b\[[0-9;]*m", screen), screen
            assert not any(character in screen for character in "▁▂▃▄▅▆▇█━─"), screen
            terminal.send("[")
            terminal.expect("History")
            terminal.quit()

        blocked = subprocess.run(watch, env=dict(env, TERM="dumb"), stdin=subprocess.DEVNULL,
                                 capture_output=True, text=True)
        assert blocked.returncode == 2 and "requires an interactive ANSI terminal" in blocked.stderr
        print("Watch PTY checks passed for layout, color, selection, search, history, settings and recording.")


if __name__ == "__main__":
    main(sys.argv[1:])
