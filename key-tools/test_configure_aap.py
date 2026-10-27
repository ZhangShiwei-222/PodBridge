import asyncio
import unittest
from configure_aap import exchange, microphone_packet, tap_packet, parse_control, parse_controls, LEGACY_NOTIFICATIONS, READ_CAPABILITIES, OWN_SOURCE, RELEASE_SOURCE
from extract_proximity_keys import HANDSHAKE, HANDSHAKE_ACK, ExtractionError


class CodecTests(unittest.TestCase):
    def test_legacy_two_slots_are_not_assigned_sides(self):
        self.assertEqual(tap_packet("next", "play-pause").hex(), "0400040009000c03020000")
        with self.assertRaises(ExtractionError): tap_packet("invalid", "off")
    def test_coalesced_control_frames_without_payload_scanning(self):
        mic = microphone_packet("left")
        unknown = bytes.fromhex("0400040009001800000000")
        self.assertEqual(parse_controls(unknown + mic), [(1, (2, 0, 0, 0))])
        for invalid in (mic[:-1], b"secret" + mic, bytes.fromhex("040004003100") + mic, mic + b"extra"):
            self.assertEqual(parse_controls(invalid), [])
    def test_microphone_wire_values(self):
        self.assertEqual(microphone_packet("auto").hex(), "0400040009000100000000")
        self.assertEqual(microphone_packet("right").hex(), "0400040009000101000000")
        self.assertEqual(microphone_packet("left").hex(), "0400040009000102000000")
        with self.assertRaises(ExtractionError): microphone_packet("other")

    def test_strict_public_reports(self):
        self.assertEqual(parse_control(microphone_packet("left")), (1, (2, 0, 0, 0)))
        for packet in (b"", b"\x04" * 11, microphone_packet("left")[:-1], bytes.fromhex("0400040009000102010000"), bytes.fromhex("0400040031000102000000")):
            self.assertIsNone(parse_control(packet))


class ExchangeTests(unittest.IsolatedAsyncioTestCase):
    async def test_tap_echo_confirms_raw_slots_only(self):
        queue = asyncio.Queue(); sent = []
        class Channel:
            def send_pdu(self, packet):
                sent.append(packet)
                if packet == HANDSHAKE: queue.put_nowait(HANDSHAKE_ACK)
                if packet == tap_packet("next", "play-pause"): queue.put_nowait(packet)
        result = await exchange(Channel(), queue, None, .001, confirmation_seconds=.01,
                                initialization_delay=0, tap_modes=("next", "play-pause"), claim_ownership=True)
        self.assertTrue(result["confirmed"])
        self.assertTrue(result["doubleTapSlotsConfirmed"])
        self.assertFalse(result["doubleTapSideMappingVerified"])
        self.assertIn(OWN_SOURCE, sent)
        self.assertEqual(sent[-1], RELEASE_SOURCE)

    async def test_combined_write_requires_latest_matching_report_for_every_setting(self):
        queue = asyncio.Queue()
        class Channel:
            def send_pdu(self, packet):
                if packet == HANDSHAKE: queue.put_nowait(HANDSHAKE_ACK)
                elif packet == microphone_packet("auto"):
                    queue.put_nowait(packet)
                    queue.put_nowait(microphone_packet("right"))
                elif packet == tap_packet("next", "play-pause"): queue.put_nowait(packet)
        result = await exchange(Channel(), queue, "auto", .001, confirmation_seconds=.01,
                                initialization_delay=0, tap_modes=("next", "play-pause"))
        self.assertFalse(result["confirmed"])
        self.assertFalse(result["microphoneConfirmed"])
        self.assertTrue(result["doubleTapSlotsConfirmed"])

    async def test_read_only_has_no_configuration_writes(self):
        queue = asyncio.Queue(); sent = []
        class Channel:
            def send_pdu(self, packet):
                sent.append(packet)
                queue.put_nowait(HANDSHAKE_ACK if packet == HANDSHAKE else microphone_packet("auto"))
        result = await exchange(Channel(), queue, None, .01, initialization_delay=0)
        self.assertFalse(result["writeSent"])
        self.assertFalse(result["confirmed"])
        self.assertEqual(len(sent), 5)
        self.assertEqual(sent[1:3], [LEGACY_NOTIFICATIONS, READ_CAPABILITIES])
        self.assertEqual(result["after"]["microphone"], [0, 0, 0, 0])

    async def test_matching_post_write_report_confirms(self):
        queue = asyncio.Queue(); progress = {}
        class Channel:
            def send_pdu(self, packet):
                if packet == HANDSHAKE: queue.put_nowait(HANDSHAKE_ACK)
                elif packet == microphone_packet("left"): queue.put_nowait(packet)
        result = await exchange(Channel(), queue, "left", .001, progress=progress, confirmation_seconds=.01, initialization_delay=0)
        self.assertTrue(result["confirmed"])
        self.assertTrue(progress["writeAttempted"])
        self.assertTrue(progress["writeSent"])
        self.assertFalse(result["persistenceAfterWindowsReconnectVerified"])

    async def test_pre_write_matching_report_is_not_confirmation(self):
        queue = asyncio.Queue()
        class Channel:
            def send_pdu(self, packet):
                if packet == HANDSHAKE: queue.put_nowait(HANDSHAKE_ACK)
                elif packet != microphone_packet("left"): queue.put_nowait(microphone_packet("left"))
        result = await exchange(Channel(), queue, "left", .001, confirmation_seconds=.01, initialization_delay=0)
        self.assertFalse(result["confirmed"])

    async def test_context_loss_refuses_configuration(self):
        queue = asyncio.Queue(); sent = []
        class Channel:
            def send_pdu(self, packet):
                sent.append(packet)
                if packet == HANDSHAKE: queue.put_nowait(HANDSHAKE_ACK)
        calls = 0
        def allowed():
            nonlocal calls
            calls += 1
            return calls < 3
        with self.assertRaises(ExtractionError):
            await exchange(Channel(), queue, "left", .001, still_allowed=allowed, confirmation_seconds=.01, initialization_delay=0)
        self.assertNotIn(microphone_packet("left"), sent)


if __name__ == "__main__": unittest.main()
