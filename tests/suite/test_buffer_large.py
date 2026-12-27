# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the Apache 2.0 License.
# See the LICENSE file in the project root for more information.

"""
Tests the buffer protocol with buffers larger than 2 GB.

The tests need time and memory, so they run only if environment variable IPY_LARGE_BUFFER_TESTS is set:

    IPY_LARGE_BUFFER_TESTS=1 ipy tests/suite/test_buffer_large.py
"""

import array
import binascii
import hashlib
import mmap
import operator
import os
import struct
import sys
import tempfile
import unittest

from iptest import run_test, is_cli, is_64, is_netcoreapp

LIMIT = 2**31                  # the first offset that does not fit in a 32-bit signed integer
SIZE = LIMIT + 2**20
MARK_LOW, MARK_HIGH = 0x100, LIMIT + 0x1000
MARK = b"IronPython-large"     # 16 bytes

ERRORS = (OverflowError, BufferError, MemoryError)

def make_map():
    # not an anonymous map, because Mono does not support those on macOS
    with tempfile.TemporaryFile() as f:
        f.truncate(SIZE) # sparse on most file systems
        return mmap.mmap(f.fileno(), SIZE)

@unittest.skipUnless(os.environ.get("IPY_LARGE_BUFFER_TESTS") and is_64, "large buffer tests not requested")
class LargeBufferTest(unittest.TestCase):

    @classmethod
    def setUpClass(cls):
        cls.map = make_map()
        cls.map[MARK_LOW:MARK_LOW + 16] = MARK
        cls.map[MARK_HIGH:MARK_HIGH + 16] = MARK

    @classmethod
    def tearDownClass(cls):
        cls.map.close()

    def assertInt(self, value, expected):
        self.assertIs(type(value), int)
        self.assertEqual(value, expected)

    # struct

    def test_struct_unpack_from(self):
        self.assertEqual(struct.unpack_from("16s", self.map, MARK_LOW), (MARK,))
        self.assertEqual(struct.unpack_from("16s", self.map, MARK_HIGH), (MARK,))
        self.assertEqual(struct.unpack_from("16s", self.map, MARK_HIGH - SIZE), (MARK,))
        self.assertEqual(struct.unpack_from("<I", self.map, SIZE - 4), (0,))
        self.assertRaises(struct.error, struct.unpack_from, "<I", self.map, SIZE - 3)
        self.assertRaises(struct.error, struct.unpack_from, "<I", self.map, -SIZE - 1)

    def test_struct_pack_into(self):
        offset = LIMIT + 0x2000
        struct.pack_into("<I", self.map, offset, 0xDEADBEEF)
        self.assertEqual(self.map[offset:offset + 4], b"\xEF\xBE\xAD\xDE")
        struct.pack_into("<I", self.map, offset, 0)
        self.assertRaises(struct.error, struct.pack_into, "<I", self.map, SIZE - 3, 0)

    def test_struct_iter_unpack(self):
        it = struct.iter_unpack("16s1048560x", self.map)
        self.assertEqual(operator.length_hint(it), SIZE >> 20)
        count = 0
        for item in it:
            count += 1
        self.assertEqual(count, SIZE >> 20)

    # memoryview

    def test_memoryview_attributes(self):
        with memoryview(self.map) as mv:
            self.assertInt(len(mv), SIZE)
            self.assertInt(mv.nbytes, SIZE)
            self.assertInt(mv.shape[0], SIZE)
            self.assertInt(mv.strides[0], 1)
            self.assertInt(mv.itemsize, 1)
            self.assertTrue(mv.c_contiguous)

    def test_memoryview_index(self):
        with memoryview(self.map) as mv:
            self.assertEqual(mv[MARK_HIGH], MARK[0])
            self.assertEqual(mv[MARK_HIGH - SIZE], MARK[0])
            self.assertEqual(mv[SIZE - 1], 0)
            self.assertRaises(IndexError, lambda: mv[SIZE])
            self.assertRaises(IndexError, lambda: mv[-SIZE - 1])
            mv[SIZE - 1] = 7
            self.assertEqual(self.map[SIZE - 1], 7)
            mv[SIZE - 1] = 0

    def test_memoryview_slice(self):
        with memoryview(self.map) as mv:
            self.assertEqual(mv[MARK_HIGH:MARK_HIGH + 16].tobytes(), MARK)
            self.assertEqual(mv[MARK_HIGH:][:16].tobytes(), MARK)
            self.assertEqual(bytes(mv[MARK_HIGH - SIZE:MARK_HIGH - SIZE + 16]), MARK)
            self.assertInt(len(mv[1:]), SIZE - 1)
            mv[MARK_HIGH + 32:MARK_HIGH + 36] = b"abcd"
            self.assertEqual(self.map[MARK_HIGH + 32:MARK_HIGH + 36], b"abcd")
            mv[MARK_HIGH + 32:MARK_HIGH + 36] = bytes(4)

    def test_memoryview_slice_strided(self):
        with memoryview(self.map) as mv:
            self.assertEqual(mv[MARK_HIGH:MARK_HIGH + 16:3].tobytes(), MARK[::3])
            self.assertEqual(mv[MARK_HIGH + 15:MARK_HIGH - 1:-1].tobytes(), MARK[::-1])
            self.assertEqual(mv[::-1][SIZE - 1 - MARK_LOW], MARK[0])
            sparse = mv[MARK_LOW::MARK_HIGH - MARK_LOW]
            self.assertInt(sparse.strides[0], MARK_HIGH - MARK_LOW)
            self.assertEqual(sparse.tobytes(), MARK[:1] * 2)

    def test_memoryview_cast(self):
        with memoryview(self.map) as mv:
            ints = mv.cast("I")
            self.assertInt(len(ints), SIZE // 4)
            self.assertInt(ints.nbytes, SIZE)
            self.assertEqual(ints[MARK_HIGH // 4], int.from_bytes(MARK[:4], sys.byteorder))
            table = mv.cast("B", [2, SIZE // 2])
            self.assertEqual(table.shape, (2, SIZE // 2))
            self.assertEqual(table[1, MARK_HIGH - SIZE // 2], MARK[0])

    def test_memoryview_equality(self):
        with memoryview(self.map) as mv:
            self.assertTrue(mv == mv[:])
            self.assertFalse(mv[:-1] == mv[1:])

    # streaming consumers; the expected values come from CPython

    def test_crc32(self):
        self.assertEqual(binascii.crc32(self.map), 0xce4807e9)

    def test_md5(self):
        self.assertEqual(hashlib.md5(self.map).hexdigest(), "0f2517003a54b2f0acf45277ff2fb76b")

    def test_file_write(self):
        with open(os.devnull, "wb", buffering=0) as f:
            written = f.write(self.map)
            self.assertTrue(2**30 <= written <= SIZE, written) # raw streams may write less than requested

    # consumers that cannot handle large buffers

    @unittest.skipUnless(is_cli, "CPython has no such limitation")
    def test_unsupported(self):
        from_bytes = lambda data: int.from_bytes(data, "little")
        for consumer in (bytes, bytearray, from_bytes, binascii.hexlify):
            with self.subTest(consumer=consumer):
                self.assertRaises(ERRORS, consumer, self.map)

    @unittest.skipUnless(hasattr(mmap.mmap, "resize"), "requires mmap.resize")
    def test_export_is_released(self):
        # neither successful nor failed use of a large buffer may leave the object locked
        m = make_map()
        for consumer in (bytes, lambda m: struct.unpack_from("I", m, SIZE - 4)):
            try:
                consumer(m)
            except ERRORS:
                pass
        m.resize(mmap.PAGESIZE) # throws BufferError if a buffer is still exported
        self.assertEqual(len(m), mmap.PAGESIZE)
        m.close()

    # managed memory

    @unittest.skipUnless(is_netcoreapp, "requires ref fields")
    def test_array(self):
        block = array.array("d", [0.0]) * 2**27 # operator * is limited to sys.maxsize bytes
        a = array.array("d", block)
        a.extend(block)
        a.extend([0.0] * 15 + [42.0])
        del block
        self.assertEqual(struct.unpack_from("d", a, len(a) * 8 - 8), (42.0,))
        with memoryview(a) as mv:
            self.assertInt(len(mv), 2**28 + 16)
            self.assertInt(mv.nbytes, 2**31 + 128)
            self.assertEqual(mv[-1], 42.0)
            self.assertEqual(mv[-2:].tolist(), [0.0, 42.0])

run_test(__name__)
