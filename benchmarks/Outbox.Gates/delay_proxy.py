#!/usr/bin/env python3
"""A TCP proxy that holds every chunk for a fixed time in each direction, so a local database answers like a remote one.

Usage: delay_proxy.py LISTEN_PORT TARGET_HOST TARGET_PORT DELAY_MS

The chain gate (plan 2026-11-11 item C2) saves one database round trip per batch, which only shows where a round trip
costs something. A chunk is forwarded DELAY_MS after it arrived, whatever is queued before it, so the added time per
round trip is 2 x DELAY_MS and does not grow with the size of a reply. Standard library only; threads, because
asyncio timers round up to a millisecond.
"""
import queue
import socket
import sys
import threading
import time


def pump(source, target, delay):
    """Reads from source and writes to target, each chunk delay seconds after it was read."""
    pending = queue.Queue()

    def write():
        while True:
            due, chunk = pending.get()
            if chunk is None:
                break
            wait = due - time.perf_counter()
            if wait > 0:
                time.sleep(wait)
            try:
                target.sendall(chunk)
            except OSError:
                break
        try:
            target.shutdown(socket.SHUT_WR)
        except OSError:
            pass

    writer = threading.Thread(target=write, daemon=True)
    writer.start()
    try:
        while chunk := source.recv(65536):
            pending.put((time.perf_counter() + delay, chunk))
    except OSError:
        pass
    pending.put((0, None))
    writer.join()


def serve(client, target_address, delay):
    try:
        server = socket.create_connection(target_address)
    except OSError:
        client.close()
        return
    for connection in (client, server):
        connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    back = threading.Thread(target=pump, args=(server, client, delay), daemon=True)
    back.start()
    pump(client, server, delay)
    back.join()
    client.close()
    server.close()


def main():
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    port, host, target_port, delay = int(sys.argv[1]), sys.argv[2], int(sys.argv[3]), float(sys.argv[4]) / 1000
    listener = socket.create_server(("127.0.0.1", port), backlog=256)
    print(f"delaying 127.0.0.1:{port} -> {host}:{target_port} by {delay * 1000:g} ms each way", flush=True)
    while True:
        client, _ = listener.accept()
        threading.Thread(target=serve, args=(client, (host, target_port), delay), daemon=True).start()


if __name__ == "__main__":
    main()
