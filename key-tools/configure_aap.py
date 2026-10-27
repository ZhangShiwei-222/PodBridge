#!/usr/bin/env python3
"""One-shot AAP configuration over the reviewed existing-bond Bumble route.

Does not change drivers, pairing, keys, Secure Boot, or Windows audio itself.
Use Invoke-AapConfiguration.ps1 to own the temporary transport and restoration.
Only microphone writes have a verified wire mapping. Dual tap slots are observed
without assigning left/right until their order is established on this model.
"""
from __future__ import annotations

import argparse
import asyncio
import contextlib
import json
import logging
from datetime import datetime, timezone
from importlib.metadata import version
from pathlib import Path
import re
import sys

from extract_proximity_keys import (ExistingBond, ExtractionError, HANDSHAKE,
    HANDSHAKE_ACK, address, guarded_types, open_aap_channel, read_bond,
    safe_protocol_error, step_failure)

MICROPHONE_VALUES = {"auto": 0, "right": 1, "left": 2}
TAP_VALUES = {"siri": 1, "play-pause": 2, "next": 3, "previous": 4, "off": 127}
NOTIFICATIONS = bytes.fromhex("040004000f00ffffffff")
LEGACY_NOTIFICATIONS = bytes.fromhex("040004000f00fffffeff")
READ_CAPABILITIES = bytes.fromhex("04000400010005")
HOST_FEATURES = bytes.fromhex("040004004d00d70000000000000000")
PUBLIC_CONTROL_IDS = {1: "microphone", 4: "basicDoubleTap", 12: "doubleTapSlots", 10: "earDetection"}
OWN_SOURCE = bytes.fromhex("0400040009000601000000")
RELEASE_SOURCE = bytes.fromhex("0400040009000600000000")


def microphone_packet(mode: str) -> bytes:
    if mode not in MICROPHONE_VALUES:
        raise ExtractionError("invalid-microphone-mode")
    return bytes.fromhex("04000400090001") + bytes([MICROPHONE_VALUES[mode], 0, 0, 0])


def tap_packet(first: str, second: str) -> bytes:
    """Legacy 0x0C two-slot experiment. Side order requires physical calibration.

    Keep the API slot-based: an echo cannot establish which slot is left/right.
    No arbitrary control identifiers or out-of-range values are accepted.
    """
    if first not in TAP_VALUES or second not in TAP_VALUES:
        raise ExtractionError("invalid-double-tap-action")
    return bytes.fromhex("0400040009000c") + bytes([TAP_VALUES[first], TAP_VALUES[second], 0, 0])


def parse_control(packet: bytes) -> tuple[int, tuple[int, ...]] | None:
    if len(packet) != 11 or packet[:6] != bytes.fromhex("040004000900"):
        return None
    identifier = packet[6]
    values = tuple(packet[7:11])
    if identifier not in PUBLIC_CONTROL_IDS:
        return None
    if identifier == 1 and (values[0] not in (0, 1, 2) or any(values[1:])):
        return None
    return identifier, values


def parse_controls(packet: bytes) -> list[tuple[int, tuple[int, ...]]]:
    # A single L2CAP SDU can contain multiple complete 11-byte control frames.
    # Do not scan arbitrary payloads (identity/key packets) for header-looking
    # bytes: accept only an entire, structurally valid run of control frames.
    if not packet or len(packet) % 11 or len(packet) > 4096:
        return []
    chunks = [packet[i:i + 11] for i in range(0, len(packet), 11)]
    if any(chunk[:6] != bytes.fromhex("040004000900") for chunk in chunks):
        return []
    return [parsed for chunk in chunks if (parsed := parse_control(chunk)) is not None]


async def exchange(channel, incoming: asyncio.Queue, mode: str | None, observe_seconds: float,
                   still_allowed=lambda: True, progress: dict | None = None, confirmation_seconds: float = 8,
                   initialization_delay: float = 1.5, tap_modes: tuple[str, str] | None = None,
                   claim_ownership: bool = False) -> dict:
    """Bounded protocol stage; caller owns an authenticated encrypted exact peer.

    A setting is confirmed only by a subsequent, matching device report, never
    by a successful send or a local preference. No raw packets enter the result.
    """
    def guard():
        if not still_allowed(): raise ExtractionError("configuration-context-lost")
    guard(); channel.send_pdu(HANDSHAKE)
    async with asyncio.timeout(12):
        while True:
            packet = await incoming.get()
            if packet.startswith(HANDSHAKE_ACK):
                break
    # The captured legacy host sequence subscribes before asking for battery /
    # version capabilities, then enables the complete notification mask. This
    # is not a speculative read-setting opcode or an out-of-range config write.
    guard(); channel.send_pdu(LEGACY_NOTIFICATIONS)
    channel.send_pdu(READ_CAPABILITIES)
    channel.send_pdu(HOST_FEATURES)
    await asyncio.sleep(initialization_delay)
    guard(); channel.send_pdu(NOTIFICATIONS)
    reports: dict[str, list[int]] = {}
    packet_types: dict[str, int] = {}
    control_ids: dict[str, int] = {}

    async def collect(seconds: float, expected: dict[int, tuple[int, ...]] | None = None) -> bool:
        matched = set()
        deadline = asyncio.get_running_loop().time() + seconds
        while asyncio.get_running_loop().time() < deadline:
            try:
                packet = await asyncio.wait_for(incoming.get(), deadline - asyncio.get_running_loop().time())
            except TimeoutError:
                break
            # Public framing metadata only; no payload, identity or keys.
            kind = (f"{int.from_bytes(packet[4:6], 'little'):04x}:{len(packet)}"
                    if len(packet) >= 6 and packet[:4] == bytes.fromhex("04000400") else "other")
            if kind in packet_types or len(packet_types) < 32:
                packet_types[kind] = packet_types.get(kind, 0) + 1
            if len(packet) == 11 and packet[:6] == bytes.fromhex("040004000900"):
                identifier = f"{packet[6]:02x}"
                control_ids[identifier] = control_ids.get(identifier, 0) + 1
            for identifier, values in parse_controls(packet):
                reports[PUBLIC_CONTROL_IDS[identifier]] = list(values)
                if expected is not None and identifier in expected:
                    if values == expected[identifier]: matched.add(identifier)
                    else: matched.discard(identifier)
            if expected and matched == set(expected): return True
        return False

    await collect(observe_seconds)
    before = dict(reports)
    if progress is not None: progress["receivedPacketTypes"] = packet_types
    if progress is not None: progress["receivedControlIds"] = control_ids
    if progress is not None: progress["legacyInitialization"] = True
    if mode is None and tap_modes is None:
        return {"operation": "read-only", "writeSent": False, "confirmed": False,
                "before": before, "after": reports, "microphone": None,
                "doubleTapSideMappingVerified": False}
    # Discard pre-write reports. A device notification is required AFTER send.
    while not incoming.empty():
        incoming.get_nowait()
    # Build/validate every intended write before sending any of them.
    writes = []
    if mode is not None: writes.append((1, microphone_packet(mode)))
    if tap_modes is not None: writes.append((12, tap_packet(*tap_modes)))
    expected = {identifier: tuple(packet[7:11]) for identifier, packet in writes}
    claimed = False
    try:
        if claim_ownership:
            guard(); channel.send_pdu(OWN_SOURCE); claimed = True
            if progress is not None: progress["ownershipClaimSent"] = True
        for identifier, packet in writes:
            guard()
            reports.pop(PUBLIC_CONTROL_IDS[identifier], None)
            if progress is not None: progress["writeAttempted"] = True
            channel.send_pdu(packet)
            if progress is not None:
                progress["writeSent"] = True
                progress["microphoneWriteSent" if identifier == 1 else "doubleTapWriteSent"] = True
        confirmed = await collect(confirmation_seconds, expected)
        mic_confirmed = mode is not None and reports.get("microphone") == list(expected[1])
        tap_confirmed = tap_modes is not None and reports.get("doubleTapSlots") == list(expected[12])
        return {"operation": "set-configuration" if mode is not None and tap_modes is not None else "set-microphone" if mode is not None else "set-double-tap",
                "writeSent": True, "confirmed": confirmed,
                "microphoneConfirmed": mic_confirmed, "doubleTapSlotsConfirmed": tap_confirmed,
                "before": before, "after": reports, "microphone": mode,
                "tapFirst": tap_modes[0] if tap_modes else None, "tapSecond": tap_modes[1] if tap_modes else None,
                "doubleTapSideMappingVerified": False,
                "persistenceAfterWindowsReconnectVerified": False}
    finally:
        if claimed and still_allowed():
            channel.send_pdu(RELEASE_SOURCE)
            if progress is not None: progress["ownershipReleaseSent"] = True


async def configure(args, bond: ExistingBond) -> dict:
    from bumble.core import PhysicalTransport
    from bumble.host import Host
    from bumble.transport import open_transport

    abort = asyncio.get_running_loop().create_future()
    device_type, keystore, pairing_factory = guarded_types(bond, abort)
    transport = connection = channel = None
    operation = None
    try:
        transport = await open_transport(args.transport)
        device = device_type(name="PodBridge one-shot configuration", host=Host(
            controller_source=transport.source, controller_sink=transport.sink))
        device.classic_enabled = True; device.le_enabled = False
        device.keystore = keystore; device.pairing_config_factory = pairing_factory
        await device.power_on()
        if address(device.public_address) != bond.adapter:
            raise ExtractionError("actual-adapter-address-mismatch")
        await device.set_connectable(False); await device.set_discoverable(False)

        async def session():
            nonlocal connection, channel
            connection = await device.connect(bond.target, PhysicalTransport.BR_EDR, timeout=25)
            if address(connection.peer_address) != bond.target:
                raise ExtractionError("connected-peer-address-mismatch")
            await asyncio.wait_for(connection.authenticate(), 20)
            if not connection.is_encrypted:
                await asyncio.wait_for(connection.encrypt(), 15)
            if abort.done():
                raise ExtractionError(abort.result())
            if not connection.is_encrypted:
                raise ExtractionError("link-encryption-not-confirmed")
            channel = await open_aap_channel(connection, device.l2cap_channel_manager, 672, "basic")
            incoming: asyncio.Queue[bytes] = asyncio.Queue(maxsize=64)
            def receive(sdu):
                packet = bytes(sdu)
                if len(packet) > 4096 or incoming.full():
                    if not abort.done(): abort.set_result("inbound-sdu-bound-exceeded")
                    return
                incoming.put_nowait(packet)
            channel.sink = receive
            return await exchange(channel, incoming, args.microphone, args.observe_seconds,
                lambda: not abort.done() and connection.is_encrypted and address(connection.peer_address) == bond.target,
                args.progress, tap_modes=args.tap_modes, claim_ownership=args.claim_ownership)

        operation = asyncio.create_task(session())
        finished, _ = await asyncio.wait((operation, abort), return_when=asyncio.FIRST_COMPLETED)
        if abort in finished:
            raise ExtractionError(abort.result())
        return await operation
    finally:
        cleanup = {"channelClosed": channel is None, "classicLinkClosed": connection is None,
                   "transportClosed": transport is None, "errors": []}
        if operation is not None and not operation.done():
            operation.cancel()
            with contextlib.suppress(Exception, asyncio.CancelledError):
                await asyncio.wait_for(operation, 2)
        for obj, method, field in ((channel, "disconnect", "channelClosed"),
                                   (connection, "disconnect", "classicLinkClosed"),
                                   (transport, "close", "transportClosed")):
            if obj is not None:
                try:
                    await asyncio.wait_for(getattr(obj, method)(), 3)
                    cleanup[field] = True
                except (Exception, asyncio.CancelledError) as error:
                    cleanup["errors"].append({"stage": field, "kind": type(error).__name__})
        args.progress["cleanup"] = cleanup


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--transport", required=True)
    parser.add_argument("--device-address", required=True)
    parser.add_argument("--link-key-file", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--microphone", choices=tuple(MICROPHONE_VALUES))
    parser.add_argument("--tap-first", choices=tuple(TAP_VALUES))
    parser.add_argument("--tap-second", choices=tuple(TAP_VALUES))
    parser.add_argument("--allow-tap-calibration", action="store_true")
    parser.add_argument("--claim-ownership", action="store_true")
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--validate-only", action="store_true")
    parser.add_argument("--observe-seconds", type=float, default=3)
    args = parser.parse_args()
    logging.disable(logging.CRITICAL)
    result = {"version": 1, "startedAt": datetime.now(timezone.utc).isoformat(),
              "success": False, "writeSent": False, "confirmed": False,
              "noKeysExported": True, "noPairingAttempted": True}
    code = 1
    args.progress = {"writeAttempted": False, "writeSent": False}
    try:
        if not re.fullmatch(r"usb:[0-9a-fA-F]{4}:[0-9a-fA-F]{4}(?:#[0-9]+|/[^\s!]+)?!?", args.transport):
            raise ExtractionError("exact-usb-transport-required")
        if version("bumble") != "0.0.236": raise ExtractionError("unsupported-bumble-version")
        if (args.tap_first is None) != (args.tap_second is None): raise ExtractionError("both-tap-slots-required")
        args.tap_modes = (args.tap_first, args.tap_second) if args.tap_first is not None else None
        if args.tap_modes is not None and not args.allow_tap_calibration: raise ExtractionError("explicit-tap-calibration-required")
        if args.apply != (args.microphone is not None or args.tap_modes is not None): raise ExtractionError("explicit-apply-required-for-write")
        if args.claim_ownership and not args.apply: raise ExtractionError("ownership-only-for-explicit-configuration")
        if not 1 <= args.observe_seconds <= 10: raise ExtractionError("invalid-observation-time")
        if args.output.exists() or args.output.resolve() == args.link_key_file.resolve():
            raise ExtractionError("output-already-exists")
        bond = read_bond(args.link_key_file, address(args.device_address))
        if args.validate_only:
            print("Configuration inputs and API valid; no USB opened, no keys displayed, no write sent.")
            return 0
        async def bounded():
            async with asyncio.timeout(105): return await configure(args, bond)
        result.update(asyncio.run(bounded()))
        result["success"] = (args.microphone is None and args.tap_modes is None) or result["confirmed"]
        code = 0 if result["success"] else 2
    except Exception as error:
        result["errorKind"] = error.code if isinstance(error, ExtractionError) else type(error).__name__
        safe = safe_protocol_error(error)
        if safe: result["protocolError"] = safe
    result.update(args.progress)
    if result.get("cleanup", {}).get("transportClosed") is not True:
        result["success"] = False
        code = 1
    result["finishedAt"] = datetime.now(timezone.utc).isoformat()
    # Public configuration values only. Private bond/proximity files are neither
    # overwritten nor included; no exception representation/raw frame is saved.
    try:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        with args.output.open("x", encoding="utf-8") as output: json.dump(result, output, indent=2)
    except OSError:
        print("Configuration result could not be saved.", file=sys.stderr)
        return 3
    print("Configuration finished; inspect the result's confirmed flag. No keys displayed.")
    return code


if __name__ == "__main__": raise SystemExit(main())
