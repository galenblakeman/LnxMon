"""Generate a short CPU and loopback TCP workload for the LnxMon gallery."""

import argparse
import socket
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seconds", type=int, default=150, choices=range(1, 181), metavar="1..180")
    args = parser.parse_args()

    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        with socket.create_connection(listener.getsockname()) as client:
            peer, _ = listener.accept()
            with peer:
                start = time.monotonic()
                while (elapsed := time.monotonic() - start) < args.seconds:
                    busy_until = time.monotonic() + (0.7 if int(elapsed) % 16 < 5 else 0.08)
                    while time.monotonic() < busy_until:
                        sum(range(10_000))
                    payload = b"example" * 128
                    client.sendall(payload)
                    remaining = len(payload)
                    while remaining:
                        data = peer.recv(remaining)
                        if not data:
                            raise ConnectionError("The loopback peer disconnected.")
                        remaining -= len(data)
                    time.sleep(0.2)


if __name__ == "__main__":
    main()
