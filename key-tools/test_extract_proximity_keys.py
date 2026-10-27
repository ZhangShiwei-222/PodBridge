"""Offline tests: no USB device, radio, pairing or real keys are accessed."""
import asyncio
import contextlib
import importlib.util
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
import struct

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
import extract_proximity_keys as extractor


def packet(entries):
    return extractor.KEY_REPLY_HEADER + bytes([len(entries)]) + b"".join(
        bytes([kind, 0, len(value), 0]) + value for kind, value in entries)


class ParserTests(unittest.TestCase):
    def test_saved_key_output_has_exactly_the_seven_importer_fields(self):
        bond = extractor.ExistingBond("AA:BB:CC:DD:EE:FF", "11:22:33:44:55:66", bytes(range(16)), None)
        result = extractor.key_output(bond, bytes(range(16)), bytes(range(16, 32)))
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "synthetic-proximity-keys.json"
            extractor.save_private_json(path, result)
            saved = json.loads(path.read_text())
        self.assertEqual(set(saved), {
            "version", "deviceAddress", "adapterAddress", "identityKey",
            "encryptionKey", "source", "receivedAt",
        })
        self.assertEqual(len(saved), 7)
        self.assertEqual(saved["source"], "authenticated-aap")
        self.assertNotIn("transportProvenance", saved)
        self.assertEqual(len(saved["identityKey"]), 32)
        self.assertEqual(len(saved["encryptionKey"]), 32)

    def test_safe_hci_diagnostics_never_echo_peer_details_or_custom_names(self):
        from bumble import core, hci
        peer = hci.Address("11:22:33:44:55:66")
        secret = "SYNTHETIC_SECRET_MUST_NOT_BE_LOGGED"
        timeout = core.ConnectionError(4, 0, peer, "hci", secret, secret)
        output = extractor.safe_protocol_error(timeout)
        self.assertEqual(output, "HCI 0x04 PAGE_TIMEOUT_ERROR")
        self.assertNotIn(secret, output)
        self.assertNotIn(str(peer), output)
        self.assertEqual(extractor.safe_protocol_error(hci.HCI_Error(5)), "HCI 0x05 AUTHENTICATION_FAILURE_ERROR")
        self.assertEqual(extractor.safe_protocol_error(hci.HCI_Error(6)), "HCI 0x06 PIN_OR_KEY_MISSING_ERROR")
        self.assertEqual(extractor.safe_protocol_error(core.ProtocolError(3, "l2cap", secret, secret)), "L2CAP 0x0003")
        self.assertIsNone(extractor.safe_protocol_error(RuntimeError(secret)))
        self.assertIsNone(extractor.safe_protocol_error(core.ProtocolError(None, "hci", secret, secret)))

    def test_complete_keys(self):
        a, b = bytes(range(16)), bytes(range(16, 32))
        self.assertEqual(extractor.parse_key_reply(packet([(1, a), (4, b)])), (a, b))
        self.assertEqual(extractor.parse_key_reply(packet([(4, b), (1, a)])), (a, b))

    def test_atomic_validation(self):
        a, b = bytes(range(16)), bytes(range(16, 32))
        valid = packet([(1, a), (4, b)])
        invalid = [valid[:-1], valid + b"x", packet([(1, a)]),
                   packet([(1, a), (1, b), (4, b)]),
                   packet([(1, a[:-1]), (4, b)]),
                   packet([(1, bytes(16)), (4, b)]),
                   valid[:8] + b"\x01" + valid[9:]]
        for item in invalid:
            with self.subTest(size=len(item)):
                with self.assertRaises(extractor.ExtractionError):
                    extractor.parse_key_reply(item)
        self.assertIsNone(extractor.parse_key_reply(b"battery"))
        self.assertIsNone(extractor.parse_key_reply(b"x" + valid))

    def test_bond_file_requires_matching_addresses_and_exact_key(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "synthetic.json"
            data = {"adapterAddress": "AA:BB:CC:DD:EE:FF", "deviceAddress": "11:22:33:44:55:66",
                    "linkKey": bytes(range(16)).hex()}
            path.write_text(json.dumps(data), encoding="utf-8")
            result = extractor.read_bond(path, data["deviceAddress"])
            self.assertIsNone(result.key_type)
            self.assertEqual(result.link_key, bytes(range(16)))
            with self.assertRaises(extractor.ExtractionError):
                extractor.read_bond(path, "11:22:33:44:55:77")
            data["linkKeyType"] = True
            path.write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaises(extractor.ExtractionError):
                extractor.read_bond(path, data["deviceAddress"])

    def test_private_output_and_no_overwrite(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "synthetic-output.json"
            extractor.save_private_json(path, {"synthetic": True})
            self.assertEqual(json.loads(path.read_text()), {"synthetic": True})
            with self.assertRaises(FileExistsError):
                extractor.save_private_json(path, {"synthetic": False})
            self.assertEqual(json.loads(path.read_text()), {"synthetic": True})


class GuardTests(unittest.IsolatedAsyncioTestCase):
    async def make(self):
        from bumble.host import Host
        bond = extractor.ExistingBond("AA:BB:CC:DD:EE:FF", "11:22:33:44:55:66", bytes(range(16)), None)
        abort = asyncio.get_running_loop().create_future()
        device_type, store, factory = extractor.guarded_types(bond, abort)
        host = Host()  # No transport attached; never powered on.
        device = device_type(host=host)
        device.keystore = store
        device.pairing_config_factory = factory
        sent = []

        async def send(command):
            sent.append(command)
            return None
        host.send_sync_command = send
        return device, store, abort, sent, bond

    async def test_reuses_existing_linkkey_without_keytype(self):
        from bumble.hci import Address
        device, store, abort, sent, bond = await self.make()
        self.assertEqual(await device.get_link_key(Address(bond.target)), bond.link_key)
        self.assertFalse(abort.done())
        self.assertEqual(sent, [])

    async def test_refuses_unknown_peer_and_keystore_writes(self):
        device, store, abort, sent, bond = await self.make()
        self.assertIsNone(await store.get("11:22:33:44:55:77"))
        self.assertEqual(abort.result(), "unknown-peer-key-request")
        with self.assertRaises(extractor.ExtractionError):
            await store.update(bond.target, None)
        with self.assertRaises(extractor.ExtractionError):
            await store.delete(bond.target)

    async def test_all_classic_pairing_requests_send_negative_reply(self):
        from bumble import hci
        methods = [
            ("on_authentication_io_capability_request", (), hci.HCI_IO_Capability_Request_Negative_Reply_Command),
            ("on_authentication_user_confirmation_request", (123456,), hci.HCI_User_Confirmation_Request_Negative_Reply_Command),
            ("on_authentication_user_passkey_request", (), hci.HCI_User_Passkey_Request_Negative_Reply_Command),
            ("on_pin_code_request", (), hci.HCI_PIN_Code_Request_Negative_Reply_Command),
        ]
        for name, arguments, expected in methods:
            device, store, abort, sent, bond = await self.make()
            getattr(device, name)(hci.Address(bond.target), *arguments)
            await asyncio.sleep(0)
            self.assertEqual(abort.result(), "pairing-required-not-permitted")
            self.assertEqual(len(sent), 1)
            self.assertIsInstance(sent[0], expected)


class L2capNegotiationTests(unittest.IsolatedAsyncioTestCase):
    async def setup_fake(self, peer_mode=3, flush_timeout=None):
        from bumble import l2cap

        class Connection:
            handle = 1
            async def cancel_on_disconnection(self, future):
                return await future

        connection = Connection()
        manager = l2cap.ChannelManager()
        attempts = []
        old_close_confirmed = [False]
        flush = [flush_timeout]
        responses = []
        manager.test_configuration_responses = responses

        def received_connection(request):
            manager.on_l2cap_connection_response(connection, 1,
                l2cap.L2CAP_Connection_Response(identifier=request.identifier,
                    destination_cid=0x80, source_cid=request.source_cid, result=0, status=0))

        def received_configuration(request):
            current = next(iter(manager.channels[1].values()))
            peer_options = [
                (1, struct.pack("<H", 672)),
                (4, struct.pack("<BBBHHH", peer_mode, 63, 1, 2000, 12000, 672)),
            ]
            if flush[0] is not None:
                peer_options.insert(1, (2, struct.pack("<H", flush[0])))
            options = l2cap.L2CAP_Control_Frame.encode_configuration_options(peer_options)
            manager.on_l2cap_configure_request(connection, 1,
                l2cap.L2CAP_Configure_Request(identifier=8, destination_cid=current.source_cid,
                                            flags=0, options=options))
            if current.state not in (current.State.WAIT_DISCONNECT, current.State.OPEN):
                manager.on_l2cap_configure_response(connection, 1,
                    l2cap.L2CAP_Configure_Response(identifier=request.identifier,
                        source_cid=current.source_cid, flags=0, result=0, options=b""))

        def received_disconnect(request):
            current = manager.channels[1][request.source_cid]
            current.on_disconnection_response(l2cap.L2CAP_Disconnection_Response(
                identifier=request.identifier, source_cid=request.source_cid,
                destination_cid=request.destination_cid))
            old_close_confirmed[0] = True

        def send(conn, cid, frame):
            loop = asyncio.get_running_loop()
            if isinstance(frame, l2cap.L2CAP_Connection_Request):
                if attempts:
                    self.assertTrue(old_close_confirmed[0], "Second channel opened before old close confirmation")
                attempts.append(frame.psm)
                loop.call_soon(received_connection, frame)
            elif isinstance(frame, l2cap.L2CAP_Configure_Request):
                loop.call_soon(received_configuration, frame)
            elif isinstance(frame, l2cap.L2CAP_Disconnection_Request):
                loop.call_soon(received_disconnect, frame)
            elif isinstance(frame, l2cap.L2CAP_Configure_Response):
                responses.append(frame)
                if frame.result == l2cap.L2CAP_Configure_Response.Result.FAILURE_UNACCEPTABLE_PARAMETERS:
                    self.assertEqual(frame.options, bytes.fromhex("0202ffff"))
                    self.assertIsNotNone(flush[0])
                    self.assertNotEqual(flush[0], 0xFFFF)
                    flush[0] = 0xFFFF
                    # Peer accepts the counterproposal by sending its revised
                    # complete configuration on the same channel.
                    loop.call_soon(received_configuration, frame)

        manager.send_control_frame = send
        return connection, manager, attempts, old_close_confirmed

    async def test_auto_fallback_reuses_acl_only_after_confirmed_close(self):
        from bumble import l2cap
        connection, manager, attempts, closed = await self.setup_fake()
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            result = await extractor.open_aap_channel(connection, manager, 672, "auto")
        self.assertEqual(result.mode, l2cap.TransmissionMode.ENHANCED_RETRANSMISSION)
        self.assertEqual(result.state, result.State.OPEN)
        self.assertTrue(closed[0])
        self.assertEqual(attempts, [0x1001, 0x1001])
        self.assertEqual(len(manager.channels[1]), 1)
        self.assertIn("mode=3", output.getvalue())

    async def test_no_fallback_for_a_different_peer_mode(self):
        from bumble import l2cap
        connection, manager, attempts, closed = await self.setup_fake(peer_mode=1)
        with contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaises(l2cap.L2capError) as caught:
                await extractor.open_aap_channel(connection, manager, 672, "auto")
        self.assertEqual(len(attempts), 1)
        self.assertIn("mode mismatch", extractor.safe_protocol_error(caught.exception))

    async def test_basic_mode_with_default_flush_timeout_opens(self):
        from bumble import l2cap
        connection, manager, attempts, closed = await self.setup_fake(peer_mode=0, flush_timeout=0xFFFF)
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            channel = await extractor.open_aap_channel(connection, manager, 672, "auto")
        self.assertEqual(channel.state, channel.State.OPEN)
        self.assertEqual(channel.mode, l2cap.TransmissionMode.BASIC)
        self.assertEqual(len(attempts), 1)
        response = manager.test_configuration_responses[-1]
        self.assertEqual(response.result, l2cap.L2CAP_Configure_Response.Result.SUCCESS)
        self.assertIn(bytes.fromhex("0202ffff"), response.options)
        self.assertIn("flush_timeout=0xFFFF", output.getvalue())

    async def test_real_peer_finite_flush_timeout_is_accepted_and_opens(self):
        from bumble import l2cap
        for value in (0x0001, 0x001E, 0xFFFE):
            connection, manager, attempts, closed = await self.setup_fake(peer_mode=0, flush_timeout=value)
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                channel = await extractor.open_aap_channel(connection, manager, 672, "basic")
            self.assertEqual(channel.state, channel.State.OPEN)
            self.assertEqual(channel.mode, l2cap.TransmissionMode.BASIC)
            self.assertEqual(channel.peer_flush_timeout, value)
            self.assertEqual(len(attempts), 1)
            responses = manager.test_configuration_responses
            self.assertEqual(len(responses), 1)
            self.assertEqual(responses[0].result, l2cap.L2CAP_Configure_Response.Result.SUCCESS)
            self.assertIn(bytes([2, 2]) + struct.pack("<H", value), responses[0].options)

    async def test_zero_flush_timeout_gets_counterproposal_then_opens(self):
        from bumble import l2cap
        connection, manager, attempts, closed = await self.setup_fake(peer_mode=0, flush_timeout=0)
        with contextlib.redirect_stdout(io.StringIO()):
            channel = await extractor.open_aap_channel(connection, manager, 672, "auto")
        self.assertEqual(channel.state, channel.State.OPEN)
        self.assertEqual(len(attempts), 1)
        responses = manager.test_configuration_responses
        self.assertEqual(responses[0].result,
                         l2cap.L2CAP_Configure_Response.Result.FAILURE_UNACCEPTABLE_PARAMETERS)
        self.assertEqual(responses[0].options, bytes.fromhex("0202ffff"))
        self.assertEqual(responses[-1].result, l2cap.L2CAP_Configure_Response.Result.SUCCESS)

    def test_l2cap_diagnostics_whitelist_and_metadata_redaction(self):
        from bumble import l2cap
        good = l2cap.L2capError(0, "Abort on configuration - mode mismatch")
        self.assertEqual(extractor.safe_protocol_error(good),
                         "L2CAP 0x0000 Abort on configuration - mode mismatch")
        secret = "DO_NOT_LOG_KEY_CONTENT"
        bad = l2cap.L2capError(0, secret, secret)
        self.assertNotIn(secret, extractor.safe_protocol_error(bad))
        frame = l2cap.L2CAP_Configure_Request(identifier=1, destination_cid=64, flags=0,
            options=bytes([0x70, len(secret)]) + secret.encode())
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            extractor.L2capMetadataTrace().record(frame, "RX")
        self.assertNotIn(secret, output.getvalue())
        self.assertIn("option_type=0x70", output.getvalue())


if __name__ == "__main__":
    unittest.main()
