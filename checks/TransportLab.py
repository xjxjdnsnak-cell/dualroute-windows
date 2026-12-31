"""Run with python -I -B checks/TransportLab.py [--raw] (Python 3.10+, cryptography).

Only numeric loopback endpoints. Each upload is a separate synthetic task.
The generated server certificate is trusted only by this process's TLS client.
"""

import ctypes
import socket
import ssl
import struct
import sys
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
from ipaddress import ip_address
from math import ceil
from pathlib import Path
from statistics import mean
from tempfile import TemporaryDirectory
from time import perf_counter, sleep

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec


ENDPOINTS = ((socket.AF_INET, "127.0.0.1"), (socket.AF_INET6, "::1"))
BODY = bytes(range(256)) * 4096
REPEATS = 20


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def tcp_info(stream):
    """One sender-side TCP_INFO_v0 snapshot, covering TCP and TLS setup too."""
    if sys.platform != "win32":
        return None, None
    # WinSDK mstcpip.h: _WSAIORW(IOC_VENDOR, 39), TCP_INFO_v0 (88 bytes).
    version, size = ctypes.c_uint32(0), ctypes.c_uint32()
    data = ctypes.create_string_buffer(88)
    rc = ctypes.windll.ws2_32.WSAIoctl(
        ctypes.c_size_t(stream.fileno()), ctypes.c_uint32(0xD8000027),
        ctypes.byref(version), 4, data, len(data), ctypes.byref(size), None, None)
    if rc or size.value != len(data):
        return None, None
    # Offsets 20, 48 and 68: RttUs, BytesOut, BytesRetrans.
    rtt, sent, retrans = struct.unpack_from("<20xI24xQ12xI", data)
    if sent < len(BODY):
        return None, None
    return (rtt if 0 < rtt < 0xffffffff else None), retrans


def contexts():
    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME, "DualRoute fixture")])
    names = [x509.IPAddress(ip_address(host)) for _, host in ENDPOINTS]
    now = datetime.now(timezone.utc)
    cert = (x509.CertificateBuilder().issuer_name(name).subject_name(name)
            .public_key(key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - timedelta(minutes=1)).not_valid_after(now + timedelta(minutes=15))
            .add_extension(x509.SubjectAlternativeName(names), critical=False)
            .sign(key, hashes.SHA256()).public_bytes(serialization.Encoding.PEM))
    server = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    server.num_tickets = 0
    with TemporaryDirectory(prefix="DualRoute-") as work:
        pem = Path(work, "fixture.pem")
        pem.write_bytes(cert + key.private_bytes(serialization.Encoding.PEM,
                                                 serialization.PrivateFormat.PKCS8,
                                                 serialization.NoEncryption()))
        server.load_cert_chain(pem)
    client = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    client.load_verify_locations(cadata=cert.decode("ascii"))
    return server, client


def receive(listener, server, pause):
    raw, _ = listener.accept()
    with raw:
        raw.settimeout(4)
        with server.wrap_socket(raw, server_side=True) as stream:
            data = bytearray()
            paused = False
            while len(data) < len(BODY):
                chunk = stream.recv(min(65536, len(BODY) - len(data)))
                require(chunk, "early EOF")
                data.extend(chunk)
                if pause and not paused and len(data) >= len(BODY) // 2:
                    sleep(0.015)  # controlled application read stall, not packet loss
                    paused = True
            stream.sendall(b"+" if data == BODY else b"-")
            require(stream.recv(1) == b".", "sender did not finish its counters")


def upload(pool, listener, server, client, pause, corrupt=False):
    future = pool.submit(receive, listener, server, pause)
    addr = listener.getsockname()
    with socket.socket(listener.family, socket.SOCK_STREAM) as raw:
        raw.settimeout(4)
        start = perf_counter()
        raw.connect(addr)
        connected = perf_counter()
        with client.wrap_socket(raw, server_hostname=addr[0]) as stream:
            ready = perf_counter()
            stream.sendall(BODY if not corrupt else BODY[:-1] + b"!")
            sent = perf_counter()
            answer = stream.recv(1)
            done = perf_counter()
            rtt, retrans = tcp_info(stream)
            stream.sendall(b".")
            version = stream.version()
    future.result(timeout=4)
    require(answer == (b"-" if corrupt else b"+"), "unexpected receiver verdict")
    return version, {
        "connect_ms": (connected - start) * 1000,
        "tls_ms": (ready - connected) * 1000,
        "after_send_to_ack_ms": (done - sent) * 1000,
        "start_to_first_byte_ms": (done - start) * 1000,
        "verified_upload_MBps": len(BODY) / (done - ready) / 1e6,
        "tcp_rtt_us": rtt,
        "tcp_bytes_retransmitted": retrans,
    }


def report(label, rows):
    print(label, "samples", len(rows), "P50/P95 (nearest rank)")
    for key in rows[0]:
        values = sorted(row[key] for row in rows if row[key] is not None)
        if len(values) != len(rows):
            print(f"  {key} unknown {len(rows) - len(values)}/{len(rows)}")
        if not values:
            continue
        quantiles = [values[ceil(len(values) * p) - 1] for p in (0.50, 0.95)]
        print(f"  {key} {quantiles[0]:.4f}/{quantiles[1]:.4f}")
    if "--raw" in sys.argv:
        for n, row in enumerate(rows, 1):
            print(label, n, row)


def datagrams(family, host, drop):
    """Same-process request/echo fixture, with deliberate receiver delays."""
    rtts = {}
    with socket.socket(family, socket.SOCK_DGRAM) as server, socket.socket(family, socket.SOCK_DGRAM) as client:
        for sock in (server, client):
            sock.bind((host, 0))
            sock.settimeout(0.1)
        server.connect(client.getsockname())
        client.connect(server.getsockname())
        for n in range(1, 25):
            packet = n.to_bytes(4, "big")
            start = perf_counter()
            client.send(packet)
            require(server.recv(32) == packet, "unexpected UDP request")
            withheld = drop and n % 4 == 0
            if not withheld:
                if n in (3, 11, 19):
                    sleep(0.007)
                server.send(packet)
            try:
                response = client.recv(32)
            except TimeoutError:
                require(withheld, "unplanned UDP timeout")
                continue
            require(not withheld and response == packet, "unexpected UDP response")
            rtts[n] = (perf_counter() - start) * 1000
    require(len(rtts) == (18 if drop else 24), "UDP reply count")
    variation = mean(abs(rtts[n] - rtts[n - 1]) for n in rtts if n - 1 in rtts)
    report(f"{host} UDP echoes {len(rtts)}/24", [{"rtt_ms": t} for t in rtts.values()])
    print(f"  mean absolute adjacent RTT difference {variation:.4f} ms (successful consecutive IDs)")


def main():
    print(sys.version.split()[0], ssl.OPENSSL_VERSION, "payload bytes", len(BODY))
    server, client = contexts()
    with ThreadPoolExecutor(max_workers=1) as pool:
        for family, host in ENDPOINTS:
            with socket.socket(family, socket.SOCK_STREAM) as listener:
                listener.bind((host, 0))
                listener.listen()
                listener.settimeout(4)
                upload(pool, listener, server, client, False, corrupt=True)
                print(host, "corrupt 1 MiB negative control rejected")
                rows = {False: [], True: []}
                for n in range(REPEATS):
                    for pause in (bool(n % 2), not bool(n % 2)):
                        version, sample = upload(pool, listener, server, client, pause)
                        rows[pause].append(sample)
                for pause, samples in rows.items():
                    report(f"{host} {version} receiver hold {15 if pause else 0} ms", samples)
            datagrams(family, host, False)
            if family == socket.AF_INET6:
                datagrams(family, host, True)


if __name__ == "__main__":
    main()
