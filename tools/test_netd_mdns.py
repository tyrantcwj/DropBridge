"""Exercise netd's local receiver and sender over loopback, without a radio."""
import ipaddress
from pathlib import Path
import socket
import struct
import sys

from test_netd_tcp import Run, REMOTE, LOCAL, checksum

GROUP = ipaddress.IPv6Address("ff02::fb").packed
PROXY = ("127.0.0.1", 15353)
NAME = b"\x08_airdrop\x04_tcp\x05local\0"
QUERY = struct.pack("!6H", 0, 0, 1, 0, 0, 0) + NAME + struct.pack("!HH", 12, 1)
ANSWER = (struct.pack("!6H", 0, 0x8400, 0, 1, 0, 0) + NAME +
          struct.pack("!HHIH", 12, 1, 120, 7) + b"\x04test\xc0\x0c")


def inject(sock, body):
    length = len(body) + 8
    udp = struct.pack("!HHHH", 5353, 5353, length, 0) + body
    pseudo = REMOTE + GROUP + struct.pack("!I3xB", length, 17)
    check = checksum(pseudo + udp) or 65535
    packet = (struct.pack("!IHBB", 6 << 28, length, 17, 255) + REMOTE + GROUP +
              udp[:6] + struct.pack("!H", check) + body)
    sock.sendall(struct.pack("<H", len(packet)) + packet)


def expect_packet(stream, body):
    for _ in range(16):
        packet = stream.read(struct.unpack("<H", stream.read(2))[0])
        if packet[6] != 17:  # MLD / ICMPv6
            continue
        assert packet[8:40] == LOCAL + GROUP
        assert packet[40:44] == struct.pack("!HH", 5353, 5353)
        assert packet[48:] == body
        print("outbound mDNS hop limit:", packet[7])
        return
    raise AssertionError("mDNS announcement missing")


def test_proxy(exe):
    run = Run(Path(exe).resolve(), "mdns", mdns=True, outbound=True, connect=False)
    try:
        run.wait_line(lambda line: "mDNS proxy" in line)
        with (socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as receiver,
              socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as browser,
              run.sock.makefile("rb") as stream):
            for sock in (receiver, browser):
                sock.settimeout(2)
                sock.connect(PROXY)
            receiver.send(ANSWER)
            expect_packet(stream, ANSWER)
            inject(run.sock, QUERY)
            assert receiver.recv(4096) == QUERY, "receiver missed query"
            print("PASS receive-only query")
            browser.send(QUERY)
            expect_packet(stream, QUERY)
            inject(run.sock, ANSWER)
            assert browser.recv(4096) == ANSWER
            inject(run.sock, QUERY)
            assert receiver.recv(4096) == QUERY, "discovery query diverted to sender"
            print("PASS simultaneous sender/receiver discovery")
    finally:
        run.sock.close()
        run.close()


if __name__ == "__main__":
    test_proxy(sys.argv[1])
