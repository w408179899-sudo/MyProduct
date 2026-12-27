"""Fault checks for the offline verifier; no IDA, game process or device needed."""
import struct
import unittest

import verify_static


class ComparisonTests(unittest.TestCase):
    def compare(self, before, after):
        return verify_static.compare(0x180000000, before, bytearray(0x1000) + after,
                                     [(0x1000, len(before))])

    @staticmethod
    def call(target):
        return b'\xe8' + struct.pack('<i', target - 0x1005) + b'\xc3'

    def test_external_call_operand_change(self):
        result = self.compare(self.call(0x3000), self.call(0x4000))
        self.assertEqual(result[2], [])
        self.assertEqual(result[0]['changed_external_call_operands'], 1)

    def test_preserved_call_prefix(self):
        result = self.compare(b'\x48' + self.call(0x3000), b'\x48' + self.call(0x4000))
        self.assertEqual(result[2], [])
        self.assertEqual(result[0]['changed_external_call_operands'], 1)

    def test_member_shift(self):
        self.assertTrue(self.compare(b'\x48\x8b\x81\x20\x01\x00\x00\xc3',
                                     b'\x48\x8b\x81\x28\x01\x00\x00\xc3')[2])

    def test_global_address_shift(self):
        self.assertTrue(self.compare(b'\x48\x8b\x05\x20\x01\x00\x00\xc3',
                                     b'\x48\x8b\x05\x28\x01\x00\x00\xc3')[2])

    def test_dialog_id_change(self):
        self.assertTrue(self.compare(b'\xb8\x1b\x00\x00\x00\xc3',
                                     b'\xb8\x1c\x00\x00\x00\xc3')[2])

    def test_undecoded_tail_change(self):
        self.assertTrue(self.compare(b'\xc3\x0f', b'\xc3\x0e')[2])

    def test_internal_call_change(self):
        self.assertTrue(self.compare(self.call(0x3000), self.call(0x1000))[2])


if __name__ == '__main__':
    unittest.main()
