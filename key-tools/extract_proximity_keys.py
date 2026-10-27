#!/usr/bin/env python3
"""Read this AirPods' proximity keys using an EXISTING Windows Classic bond.

Independent implementation based on LibrePods extras/proximity_keys.py protocol
facts and Google Bumble's documented API. No pairing, cloud/owner-key writes,
driver changes, or security-policy changes are performed by this script.
Tested against Bumble 0.0.236 / Python 3.12.14 (offline API tests only).
"""
from __future__ import annotations

import argparse
import asyncio
import contextlib
import ctypes
import json
import logging
import os
from pathlib import Path
import re
import subprocess
import struct
import sys
from dataclasses import dataclass, replace
from datetime import datetime, timezone
from importlib.metadata import version as package_version

HANDSHAKE = bytes.fromhex("00000400010002000000000000000000")
HANDSHAKE_ACK = bytes.fromhex("01000400")
KEY_REQUEST = bytes.fromhex("0400040030000500")
KEY_REPLY_HEADER = bytes.fromhex("040004003100")
TOTAL_TIMEOUT = 120.0
KEY_OUTPUT_FIELDS = frozenset({
    "version", "deviceAddress", "adapterAddress", "identityKey",
    "encryptionKey", "source", "receivedAt",
})


class ExtractionError(Exception):
    def __init__(self, code: str, safe_detail: str | None = None):
        self.code = code
        self.safe_detail = safe_detail
        super().__init__(code)


def safe_protocol_error(error: Exception) -> str | None:
    """Expose only numeric protocol codes and canonical, library-known names.

    Never stringify a Bumble exception: it can contain a peer, raw packet or
    caller-provided details/name. ConnectionError inherits core.BaseError.
    """
    from bumble import core, hci
    if not isinstance(error, core.BaseError):
        return None
    value = getattr(error, "error_code", None)
    if not isinstance(value, int) or isinstance(value, bool) or not 0 <= value <= 0xFFFF:
        return None
    namespace = getattr(error, "error_namespace", "")
    namespace = namespace.lower() if isinstance(namespace, str) else ""
    if isinstance(error, hci.HCI_Error) or namespace == "hci":
        if value > 0xFF:
            return None
        canonical = hci.HCI_Constant.error_name(value)
        # Validate the library-supplied label rather than print arbitrary names
        # attached to the exception object by a protocol implementation.
        if not isinstance(canonical, str) or not re.fullmatch(r"[A-Z0-9_]{1,96}", canonical):
            canonical = "UNKNOWN_HCI_STATUS"
        return f"HCI 0x{value:02X} {canonical}"
    if namespace in ("l2cap", "smp", "att"):
        detail = ""
        if namespace == "l2cap":
            from bumble import l2cap
            allowed = {"Connection failure", "Abort on configuration - mode mismatch",
                       "Abort on configuration - unsupported mode"}
            allowed.update(item.name for item in l2cap.L2CAP_Connection_Response.Result)
            allowed.update(item.name for item in l2cap.L2CAP_Configure_Response.Result)
            candidate = getattr(error, "error_name", "")
            if isinstance(candidate, str) and candidate in allowed:
                detail = " " + candidate
        return f"{namespace.upper()} 0x{value:04X}{detail}"
    return f"protocol-code 0x{value:04X}"


def step_failure(stage: str, error: Exception) -> ExtractionError:
    code = safe_protocol_error(error)
    return ExtractionError(stage, type(error).__name__ + ("; " + code if code else ""))


class L2capMetadataTrace:
    """Only bounded signaling metadata, never an ACL/HCI/AAP byte dump."""
    def __init__(self):
        self.remaining = 48
        self.peer_modes: set[int] = set()

    def record(self, frame, direction: str) -> None:
        from bumble import l2cap
        if self.remaining <= 0:
            return
        known_types = (l2cap.L2CAP_Connection_Request, l2cap.L2CAP_Connection_Response,
                       l2cap.L2CAP_Configure_Request, l2cap.L2CAP_Configure_Response,
                       l2cap.L2CAP_Disconnection_Request, l2cap.L2CAP_Disconnection_Response)
        if not isinstance(frame, known_types):
            return
        self.remaining -= 1
        fields = [direction, type(frame).__name__]
        for name in ("identifier", "psm", "source_cid", "destination_cid", "flags", "result", "status"):
            value = getattr(frame, name, None)
            if isinstance(value, int) and 0 <= value <= 0xFFFF:
                fields.append(f"{name}=0x{value:04X}")
        if isinstance(frame, l2cap.L2CAP_Connection_Response):
            fields.append("result_name=" + l2cap.L2CAP_Connection_Response.Result(frame.result).name)
        elif isinstance(frame, l2cap.L2CAP_Configure_Response):
            fields.append("result_name=" + l2cap.L2CAP_Configure_Response.Result(frame.result).name)
        options = getattr(frame, "options", b"")
        offset = 0
        count = 0
        while isinstance(options, bytes) and offset + 2 <= len(options) and count < 8:
            kind, length = options[offset:offset + 2]
            offset += 2
            count += 1
            if offset + length > len(options):
                fields.append("option=malformed-length")
                break
            value = options[offset:offset + length]
            offset += length
            fields.append(f"option_type=0x{kind:02X}/len={length}")
            if kind == 1 and length == 2:
                fields.append("mtu=" + str(struct.unpack("<H", value)[0]))
            elif kind == 2 and length == 2:
                fields.append("flush_timeout=0x" + format(struct.unpack("<H", value)[0], "04X"))
            elif kind == 4 and length == 9:
                mode, window, retrans, retry_ms, monitor_ms, mps = struct.unpack("<BBBHHH", value)
                fields.append(f"mode={mode},window={window},retry={retrans},retry_ms={retry_ms},monitor_ms={monitor_ms},mps={mps}")
                if direction == "RX" and isinstance(frame, l2cap.L2CAP_Configure_Request):
                    self.peer_modes.add(mode)
            elif kind == 5 and length == 1:
                fields.append("fcs=" + str(value[0]))
        print("L2CAP metadata: " + " ".join(fields), flush=True)


async def open_aap_channel(connection, manager, mtu: int, requested_mode: str):
    """Keep failed channels registered until their disconnect is confirmed.

    Bumble 0.0.236's create_classic_channel pops a failed channel immediately,
    losing the disconnect response after a mode mismatch. We reproduce its
    small registration step here so a single, explicit ERTM fallback can drain.
    """
    from bumble import l2cap
    trace = L2capMetadataTrace()

    class ObservedChannel(l2cap.ClassicChannel):
        def send_control_frame(self, frame):
            peer_flush = getattr(self, "_echo_peer_flush", None)
            if (isinstance(frame, l2cap.L2CAP_Configure_Response)
                    and frame.result == l2cap.L2CAP_Configure_Response.Result.SUCCESS
                    and isinstance(peer_flush, int) and 1 <= peer_flush <= 0xFFFF):
                # This is the peer transmitter's asymmetric flush timeout, not
                # a request to configure our own HCI/controller TX timeout.
                self.peer_flush_timeout = peer_flush
                frame = replace(frame, options=frame.options + bytes([2, 2])
                                + struct.pack("<H", peer_flush))
            trace.record(frame, "TX")
            return super().send_control_frame(frame)

        def on_connection_response(self, response):
            trace.record(response, "RX")
            return super().on_connection_response(response)

        def on_configure_request(self, request):
            trace.record(request, "RX")
            if self.state not in (self.State.WAIT_CONFIG, self.State.WAIT_CONFIG_REQ,
                                  self.State.WAIT_CONFIG_REQ_RSP):
                return super().on_configure_request(request)
            # Bumble 0.0.236 enumerates FLUSH_TIMEOUT (0x02) but does not handle
            # it. The verified AirPods2 peer sends it alongside MTU and BASIC.
            # Per Core Vol3/A 5.2 this informs us of the sender's TX timeout.
            # Accept all legal 1..FFFF values, recording and echoing the peer
            # value without changing our local HCI/controller flush timer.
            options = request.options
            offset = 0
            kept = bytearray()
            flush_value = None
            malformed = False
            while offset < len(options):
                if offset + 2 > len(options):
                    malformed = True
                    break
                kind, length = options[offset:offset + 2]
                end = offset + 2 + length
                if end > len(options):
                    malformed = True
                    break
                if kind == 2:
                    if length != 2 or flush_value is not None:
                        malformed = True
                        break
                    flush_value = struct.unpack("<H", options[offset + 2:end])[0]
                else:
                    kept.extend(options[offset:end])
                offset = end
            if malformed:
                self.send_control_frame(l2cap.L2CAP_Configure_Response(
                    identifier=request.identifier, source_cid=self.destination_cid,
                    flags=0, result=l2cap.L2CAP_Configure_Response.Result.FAILURE_REJECTED,
                    options=b""))
                return
            if flush_value is None:
                return super().on_configure_request(request)
            if flush_value == 0:
                # Zero is not a valid Flush Timeout option value. Offer the
                # default while leaving configuration state incomplete.
                self.send_control_frame(l2cap.L2CAP_Configure_Response(
                    identifier=request.identifier, source_cid=self.destination_cid,
                    flags=0,
                    result=l2cap.L2CAP_Configure_Response.Result.FAILURE_UNACCEPTABLE_PARAMETERS,
                    options=bytes.fromhex("0202ffff")))
                return
            self._echo_peer_flush = flush_value
            try:
                return super().on_configure_request(replace(request, options=bytes(kept)))
            finally:
                self._echo_peer_flush = None

        def on_configure_response(self, response):
            trace.record(response, "RX")
            return super().on_configure_response(response)

        def on_disconnection_request(self, request):
            trace.record(request, "RX")
            return super().on_disconnection_request(request)

        def on_disconnection_response(self, response):
            trace.record(response, "RX")
            return super().on_disconnection_response(response)

    modes = [l2cap.TransmissionMode.ENHANCED_RETRANSMISSION] if requested_mode == "ertm" else [l2cap.TransmissionMode.BASIC]
    for index in range(2):
        mode = modes[index]
        channels = manager.channels.setdefault(connection.handle, {})
        source_cid = manager.find_free_br_edr_cid(channels)
        if source_cid is None:
            raise ExtractionError("aap-no-free-channel-id")
        spec = l2cap.ClassicChannelSpec(psm=0x1001, mtu=mtu, mode=mode, mps=min(672, mtu))
        candidate = ObservedChannel(manager=manager, connection=connection,
                                    signaling_cid=l2cap.L2CAP_SIGNALING_CID,
                                    psm=0x1001, source_cid=source_cid, spec=spec)
        channels[source_cid] = candidate
        print(f"Step: L2CAP attempt {index + 1}; mode={mode.name}; receive_mtu={mtu}.", flush=True)
        try:
            await asyncio.wait_for(candidate.connect(), 15)
            print(f"Step: L2CAP opened; mode={candidate.mode.name}; local_mtu={candidate.mtu}; peer_mtu={candidate.peer_mtu}.", flush=True)
            return candidate
        except Exception as error:
            mode_mismatch = (isinstance(error, l2cap.L2capError)
                             and error.error_code == 0
                             and error.error_name == "Abort on configuration - mode mismatch")
            can_fallback = (requested_mode == "auto" and index == 0
                            and mode_mismatch and trace.peer_modes == {3})
            if can_fallback:
                # The base mode-mismatch handler already sent Disconnect. Do
                # not reuse its CID or open a second channel until ack/close.
                if candidate.state == candidate.State.WAIT_DISCONNECT and candidate.disconnection_result is not None:
                    try:
                        await asyncio.wait_for(asyncio.shield(candidate.disconnection_result), 4)
                    except Exception:
                        raise ExtractionError("aap-mode-mismatch-close-unconfirmed") from None
                if candidate.state != candidate.State.CLOSED:
                    raise ExtractionError("aap-mode-mismatch-close-unconfirmed") from None
                channels.pop(source_cid, None)
                modes.append(l2cap.TransmissionMode.ENHANCED_RETRANSMISSION)
                print("Step: peer explicitly requested ERTM; old channel close confirmed; retrying once on the same encrypted ACL.", flush=True)
                continue
            # A failed negotiation has no usable channel. The outer finally
            # disconnects this ACL and releases USB; never retry arbitrary errors.
            raise
    raise ExtractionError("aap-channel-open-failed")


def address(value: object) -> str:
    # Bumble can append a public/random address-type suffix. Classic keys only
    # refer to the six-byte address, and the expected transport is always BR/EDR.
    text = str(value).split("/", 1)[0].upper()
    if not re.fullmatch(r"[0-9A-F]{2}(?::[0-9A-F]{2}){5}", text):
        raise ExtractionError("invalid-device-address")
    if text in ("00:00:00:00:00:00", "FF:FF:FF:FF:FF:FF"):
        raise ExtractionError("invalid-device-address")
    return text


def hex_key(value: object) -> bytes:
    if not isinstance(value, str) or not re.fullmatch(r"[0-9a-fA-F]{32}", value):
        raise ExtractionError("invalid-key-file")
    return bytes.fromhex(value)


@dataclass(repr=False)
class ExistingBond:
    adapter: str
    target: str
    link_key: bytes
    key_type: int | None


def read_bond(path: Path, target: str) -> ExistingBond:
    if not path.is_file() or path.stat().st_size > 8192:
        raise ExtractionError("invalid-key-file")
    try:
        document = json.loads(path.read_text(encoding="utf-8-sig"))
        if not isinstance(document, dict):
            raise ExtractionError("invalid-key-file")
        adapter = address(document["adapterAddress"])
        actual_target = address(document["deviceAddress"])
        value = hex_key(document["linkKey"])
        key_type = document.get("linkKeyType")
        if key_type is not None and (type(key_type) is not int or not 0 <= key_type <= 8):
            raise ExtractionError("invalid-key-file")
    except ExtractionError:
        raise
    except Exception:
        raise ExtractionError("invalid-key-file") from None
    if actual_target != target or adapter == target:
        raise ExtractionError("bond-address-mismatch")
    return ExistingBond(adapter, actual_target, value, key_type)


def parse_key_reply(packet: bytes) -> tuple[bytes, bytes] | None:
    """Accept only one complete, bounded key-response SDU; never search inside it."""
    if not packet.startswith(KEY_REPLY_HEADER):
        return None
    if len(packet) < 7 or len(packet) > 4096:
        raise ExtractionError("malformed-key-response")
    count = packet[6]
    if count < 1 or count > 8:
        raise ExtractionError("malformed-key-response")
    offset = 7
    entries: dict[int, bytes] = {}
    for _ in range(count):
        if offset + 4 > len(packet):
            raise ExtractionError("malformed-key-response")
        key_type, type_high, length, length_high = packet[offset:offset + 4]
        offset += 4
        if type_high != 0 or length_high != 0 or length < 1 or length > 64:
            raise ExtractionError("malformed-key-response")
        if key_type in entries or offset + length > len(packet):
            raise ExtractionError("malformed-key-response")
        entries[key_type] = packet[offset:offset + length]
        offset += length
    if offset != len(packet):
        raise ExtractionError("malformed-key-response")
    if 1 not in entries or 4 not in entries:
        raise ExtractionError("incomplete-key-response")
    irk, enc = entries[1], entries[4]
    if len(irk) != 16 or len(enc) != 16 or not any(irk) or not any(enc):
        raise ExtractionError("invalid-proximity-key-size")
    return irk, enc


def key_output(bond: ExistingBond, irk: bytes, enc: bytes) -> dict:
    """The exact seven-field schema accepted by PodBridge.ProximityKeyStore."""
    if len(irk) != 16 or len(enc) != 16:
        raise ExtractionError("invalid-proximity-key-size")
    result = {
        "version": 1, "deviceAddress": bond.target,
        "adapterAddress": bond.adapter,
        "identityKey": irk.hex().upper(),
        "encryptionKey": enc.hex().upper(),
        "source": "authenticated-aap",
        "receivedAt": datetime.now(timezone.utc).isoformat(),
    }
    if result.keys() != KEY_OUTPUT_FIELDS:
        raise ExtractionError("invalid-output-schema")
    return result


def current_user_sid() -> str:
    from ctypes import wintypes
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    advapi = ctypes.WinDLL("advapi32", use_last_error=True)
    kernel.GetCurrentProcess.restype = wintypes.HANDLE
    token = wintypes.HANDLE()
    advapi.OpenProcessToken.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)]
    advapi.GetTokenInformation.argtypes = [wintypes.HANDLE, ctypes.c_uint, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
    advapi.ConvertSidToStringSidW.argtypes = [ctypes.c_void_p, ctypes.POINTER(wintypes.LPWSTR)]
    kernel.LocalFree.argtypes = [ctypes.c_void_p]
    kernel.LocalFree.restype = ctypes.c_void_p
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    if not advapi.OpenProcessToken(kernel.GetCurrentProcess(), 0x0008, ctypes.byref(token)):
        raise ExtractionError("output-permissions-failed")
    sid_text = wintypes.LPWSTR()
    try:
        size = wintypes.DWORD()
        advapi.GetTokenInformation(token, 1, None, 0, ctypes.byref(size))
        if not 0 < size.value < 65536:
            raise ExtractionError("output-permissions-failed")
        data = ctypes.create_string_buffer(size.value)
        if not advapi.GetTokenInformation(token, 1, data, size, ctypes.byref(size)):
            raise ExtractionError("output-permissions-failed")
        sid = ctypes.cast(data, ctypes.POINTER(ctypes.c_void_p))[0]
        if not advapi.ConvertSidToStringSidW(sid, ctypes.byref(sid_text)):
            raise ExtractionError("output-permissions-failed")
        return sid_text.value
    finally:
        if sid_text:
            kernel.LocalFree(ctypes.cast(sid_text, ctypes.c_void_p))
        kernel.CloseHandle(token)


def save_private_json(path: Path, data: dict) -> None:
    """Create exclusively, restrict the empty file, THEN write any key material."""
    path.parent.mkdir(parents=True, exist_ok=True)
    fd: int | None = None
    created = False
    try:
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        created = True
        if os.name == "nt":
            sid = current_user_sid()
            icacls = Path(os.environ.get("WINDIR", r"C:\Windows")) / "System32" / "icacls.exe"
            completed = subprocess.run(
                [str(icacls), str(path), "/inheritance:r", "/grant:r",
                 f"*{sid}:(F)", "*S-1-5-18:(F)"],
                capture_output=True, timeout=10, check=False,
                creationflags=subprocess.CREATE_NO_WINDOW,
            )
            if completed.returncode != 0:
                raise ExtractionError("output-permissions-failed")
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as output:
            fd = None
            json.dump(data, output, indent=2)
            output.write("\n")
            output.flush()
            os.fsync(output.fileno())
    except Exception:
        if fd is not None:
            os.close(fd)
        if created:
            with contextlib.suppress(OSError):
                path.unlink()
        raise


def guarded_types(bond: ExistingBond, abort: asyncio.Future):
    from bumble import hci
    from bumble.device import Device
    from bumble.keys import KeyStore, PairingKeys
    from bumble.pairing import PairingConfig, PairingDelegate

    def refuse(code: str) -> None:
        if not abort.done():
            abort.set_result(code)

    class ExistingOnlyKeyStore(KeyStore):
        async def get(self, name: str):
            if address(name) != bond.target:
                refuse("unknown-peer-key-request")
                return None
            # HCI Link_Key_Request_Reply carries exactly the existing 16 bytes;
            # its wire command has no key-type/authenticated metadata fields.
            return PairingKeys(
                link_key=PairingKeys.Key(value=bond.link_key, authenticated=False),
                link_key_type=bond.key_type,
            )

        async def get_all(self):
            return [(bond.target, await self.get(bond.target))]

        async def update(self, name, keys):
            refuse("new-bond-refused")
            raise ExtractionError("new-bond-refused")

        async def delete(self, name):
            refuse("bond-deletion-refused")
            raise ExtractionError("bond-deletion-refused")

    class NoPairingDelegate(PairingDelegate):
        async def accept(self):
            refuse("pairing-required-not-permitted")
            return False

        async def confirm(self, auto=False):
            refuse("pairing-required-not-permitted")
            return False

        async def compare_numbers(self, number, digits=6):
            refuse("pairing-required-not-permitted")
            return False

        async def get_number(self):
            refuse("pairing-required-not-permitted")
            return None

        async def get_string(self, max_length=16):
            refuse("pairing-required-not-permitted")
            return None

    class ExistingBondDevice(Device):
        def reject_classic(self, command):
            refuse("pairing-required-not-permitted")

            async def send_negative():
                with contextlib.suppress(Exception):
                    await self.host.send_sync_command(command)
            asyncio.create_task(send_negative())

        # Host handlers receive raw peer addresses. Do not use Bumble's base
        # Classic handler: it replies to IO capability requests automatically.
        def on_authentication_io_capability_request(self, bd_addr):
            self.reject_classic(hci.HCI_IO_Capability_Request_Negative_Reply_Command(
                bd_addr=bd_addr, reason=hci.HCI_PAIRING_NOT_ALLOWED_ERROR))

        def on_authentication_user_confirmation_request(self, bd_addr, code):
            self.reject_classic(hci.HCI_User_Confirmation_Request_Negative_Reply_Command(bd_addr=bd_addr))

        def on_authentication_user_passkey_request(self, bd_addr):
            self.reject_classic(hci.HCI_User_Passkey_Request_Negative_Reply_Command(bd_addr=bd_addr))

        def on_pin_code_request(self, bd_addr):
            self.reject_classic(hci.HCI_PIN_Code_Request_Negative_Reply_Command(bd_addr=bd_addr))

        def on_authentication_user_passkey_notification(self, bd_addr, passkey):
            refuse("unexpected-pairing-passkey")

        def on_link_key(self, bd_addr, link_key, key_type):
            # Never let a freshly generated link key replace the Windows bond.
            refuse("unexpected-new-link-key")

    return ExistingBondDevice, ExistingOnlyKeyStore(), lambda connection: PairingConfig(
        sc=True, mitm=False, bonding=False, delegate=NoPairingDelegate())


async def extract(args, bond: ExistingBond) -> dict:
    from bumble import hci
    from bumble.core import PhysicalTransport
    from bumble.host import Host
    from bumble.transport import open_transport

    abort = asyncio.get_running_loop().create_future()
    device_type, keystore, pairing_factory = guarded_types(bond, abort)
    connection = None
    transport = None
    channel = None
    tasks: list[asyncio.Task] = []
    try:
        print("Step: opening the exact USB transport.", flush=True)
        transport = await open_transport(args.transport)
        device = device_type(name="PodBridge read-only key extraction", host=Host(
            controller_source=transport.source, controller_sink=transport.sink))
        device.classic_enabled = True
        device.le_enabled = False
        device.keystore = keystore
        device.pairing_config_factory = pairing_factory
        print("Step: initializing HCI and checking the actual adapter address.", flush=True)
        await device.power_on()
        if address(device.public_address) != bond.adapter:
            raise ExtractionError("actual-adapter-address-mismatch")
        await device.set_connectable(False)
        await device.set_discoverable(False)
        print("Adapter identity matched; reusing the existing Classic bond.", flush=True)

        async def read_existing_session():
            nonlocal connection, channel
            print("Step: connecting the existing Classic peer (no inquiry or new pairing).", flush=True)
            try:
                connection = await device.connect(bond.target, PhysicalTransport.BR_EDR, timeout=25)
            except (TimeoutError, asyncio.TimeoutError):
                raise ExtractionError("classic-connect-timeout") from None
            except Exception as error:
                raise step_failure("classic-connect-failed", error) from None
            if address(connection.peer_address) != bond.target:
                raise ExtractionError("connected-peer-address-mismatch")
            print("Step: Classic peer connected; authenticating with the existing LinkKey.", flush=True)
            try:
                await asyncio.wait_for(connection.authenticate(), 20)
            except hci.HCI_Error as failure:
                code = int(getattr(failure, "error_code", -1))
                if code in (0x05, 0x06):
                    raise step_failure("existing-bond-rejected", failure) from None
                raise step_failure("classic-authentication-failed", failure) from None
            except (TimeoutError, asyncio.TimeoutError):
                raise ExtractionError("classic-authentication-timeout") from None
            except Exception as error:
                raise step_failure("classic-authentication-failed", error) from None
            print("Step: existing-bond authentication completed; checking link encryption.", flush=True)
            if not connection.is_encrypted:
                try:
                    await asyncio.wait_for(connection.encrypt(), 15)
                except (TimeoutError, asyncio.TimeoutError):
                    raise ExtractionError("classic-encryption-timeout") from None
                except Exception as error:
                    raise step_failure("classic-encryption-failed", error) from None
            if abort.done():
                raise ExtractionError(abort.result())
            if not connection.is_encrypted:
                raise ExtractionError("link-encryption-not-confirmed")
            print("Step: encrypted link confirmed; opening L2CAP PSM 0x1001.", flush=True)
            try:
                channel = await open_aap_channel(connection, device.l2cap_channel_manager,
                                                 args.mtu, args.l2cap_mode)
            except ExtractionError:
                raise
            except (TimeoutError, asyncio.TimeoutError):
                raise ExtractionError("aap-channel-open-timeout") from None
            except Exception as error:
                raise step_failure("aap-channel-open-failed", error) from None
            incoming: asyncio.Queue[bytes] = asyncio.Queue(maxsize=64)

            def receive(sdu):
                raw = bytes(sdu)
                if len(raw) > 4096 or incoming.full():
                    if not abort.done():
                        abort.set_result("inbound-sdu-bound-exceeded")
                    return
                incoming.put_nowait(raw)

            channel.sink = receive
            print("Step: AAP channel opened; sending handshake and waiting for acknowledgement.", flush=True)
            channel.send_pdu(HANDSHAKE)
            try:
                async with asyncio.timeout(12):
                    while True:
                        packet = await incoming.get()
                        if packet.startswith(HANDSHAKE_ACK):
                            break
            except (TimeoutError, asyncio.TimeoutError):
                raise ExtractionError("aap-handshake-ack-timeout") from None
            print("AAP handshake acknowledged; sending the fixed key-read request.", flush=True)
            channel.send_pdu(KEY_REQUEST)
            try:
                async with asyncio.timeout(20):
                    while True:
                        packet = await incoming.get()
                        result = parse_key_reply(packet)
                        if result is not None:
                            irk, enc = result
                            return key_output(bond, irk, enc)
            except (TimeoutError, asyncio.TimeoutError):
                raise ExtractionError("aap-key-read-timeout") from None

        operation = asyncio.create_task(read_existing_session())
        tasks.append(operation)
        finished, _ = await asyncio.wait((operation, abort), return_when=asyncio.FIRST_COMPLETED)
        if abort in finished:
            raise ExtractionError(abort.result())
        return await operation
    finally:
        for task in tasks:
            if not task.done():
                task.cancel()
        for task in tasks:
            with contextlib.suppress(Exception, asyncio.CancelledError):
                await asyncio.wait((task,), timeout=2)
        if channel is not None:
            with contextlib.suppress(Exception, asyncio.CancelledError):
                await asyncio.wait_for(channel.disconnect(), 3)
        if connection is not None:
            with contextlib.suppress(Exception, asyncio.CancelledError):
                await asyncio.wait_for(connection.disconnect(), 3)
        if transport is not None:
            with contextlib.suppress(Exception, asyncio.CancelledError):
                await asyncio.wait_for(transport.close(), 3)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--transport", required=True, help="Exact Bumble USB moniker: usb:VID:PID[#index|/serial][!]")
    parser.add_argument("--device-address", required=True)
    parser.add_argument("--link-key-file", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--validate-only", action="store_true", help="Validate input and API version without opening USB")
    parser.add_argument("--mtu", type=int, default=672, help="Local L2CAP receive MTU, default 672; does not set the peer MTU")
    parser.add_argument("--l2cap-mode", choices=("auto", "basic", "ertm"), default="auto",
                        help="auto tries BASIC, then ERTM once only after a confirmed peer mode-3 request and old-channel close")
    args = parser.parse_args()
    logging.disable(logging.CRITICAL)  # No Bumble packet/key/address logging.
    try:
        if not re.fullmatch(r"usb:[0-9a-fA-F]{4}:[0-9a-fA-F]{4}(?:#[0-9]+|/[^\s!]+)?!?", args.transport):
            raise ExtractionError("exact-usb-transport-required")
        if package_version("bumble") != "0.0.236":
            raise ExtractionError("unsupported-bumble-version")
        if not 48 <= args.mtu <= 2048:
            raise ExtractionError("invalid-l2cap-mtu")
        target = address(args.device_address)
        bond = read_bond(args.link_key_file, target)
        if args.output.exists() or args.output.resolve() == args.link_key_file.resolve():
            raise ExtractionError("output-already-exists")
        if args.validate_only:
            print("Input and Bumble API version valid. No USB transport opened; no keys displayed.")
            return 0

        async def bounded():
            # 95 seconds for USB/protocol plus bounded cleanup/output fits 120s
            # envelope; cancellation never triggers pairing or retry loops.
            async with asyncio.timeout(TOTAL_TIMEOUT - 25):
                return await extract(args, bond)

        result = asyncio.run(bounded())
        save_private_json(args.output, result)
        print("Two 16-byte proximity keys saved to the protected output JSON. No keys displayed.")
        return 0
    except ExtractionError as error:
        detail = " [" + error.safe_detail + "]" if error.safe_detail else ""
        print("Extraction stopped: " + error.code + detail + ". No pairing/re-pairing was attempted.", file=sys.stderr)
        return 2
    except (TimeoutError, asyncio.TimeoutError):
        print("Extraction stopped: timeout. No pairing/re-pairing was attempted.", file=sys.stderr)
        return 3
    except KeyboardInterrupt:
        print("Extraction cancelled. No pairing/re-pairing was attempted.", file=sys.stderr)
        return 130
    except Exception as error:
        # Do not echo exception text: protocol exception representations may
        # include raw key-response SDUs. Type names are enough for a safe log.
        detail = safe_protocol_error(error)
        suffix = " [" + detail + "]" if detail else ""
        print("Extraction stopped: " + type(error).__name__ + suffix + ". No raw packet data logged.", file=sys.stderr)
        return 4


if __name__ == "__main__":
    raise SystemExit(main())
