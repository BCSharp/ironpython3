# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the Apache 2.0 License.
# See the LICENSE file in the project root for more information.

"""
Tests consumers and exporters of the buffer protocol, regardless of the size of the buffers.
"""

import array
import ctypes
import mmap
import struct
import tempfile
import unittest

from iptest import run_test

class Inner(ctypes.Structure):
    _fields_ = [("x", ctypes.c_int)]

class Outer(ctypes.Structure):
    _fields_ = [("first", Inner), ("second", Inner)]

class BufferProtocolTest(unittest.TestCase):

    def assertNotExported(self, obj):
        obj.append(1) # throws BufferError if there is a buffer that has not been released

    def test_failed_consumer_releases_buffer(self):
        for exporter in (bytearray(5), array.array("b", bytes(5))):
            with self.subTest(exporter=type(exporter)):
                self.assertRaises(struct.error, struct.iter_unpack, "h", exporter)
                self.assertNotExported(exporter)

    def test_comparison_releases_buffer(self):
        b = bytearray(b"abc")
        self.assertTrue(memoryview(b"abc") == b)
        self.assertNotExported(b)

    def test_memory_is_locked_until_all_views_are_released(self):
        for first_released in range(3):
            b = bytearray(range(10))
            views = [memoryview(b)]
            views.append(views[0][2:8])
            views.append(views[1][::2])
            views.pop(first_released).release()
            for view in views:
                self.assertRaises(BufferError, b.append, 1)
                view.release()
            self.assertNotExported(b)

    def test_mmap_is_released(self):
        # not an anonymous map, because Mono does not support those on macOS
        with tempfile.TemporaryFile() as f:
            f.truncate(mmap.PAGESIZE)
            m = mmap.mmap(f.fileno(), mmap.PAGESIZE)
        with m:
            view = memoryview(m)
            view[1:3] = b"ab"
            if hasattr(m, "resize"):
                self.assertRaises(BufferError, m.resize, 2 * mmap.PAGESIZE)
            view.release()
            self.assertEqual(m[:4], b"\0ab\0")
            if hasattr(m, "resize"):
                m.resize(2 * mmap.PAGESIZE)
                self.assertEqual(len(m), 2 * mmap.PAGESIZE)
        self.assertRaises(ValueError, memoryview, m)

    def test_released_memoryview(self):
        view = memoryview(b"abc")
        view.release()
        self.assertRaises(ValueError, memoryview, view)
        self.assertRaises(ValueError, bytes, view)

    def test_multiple_indices(self):
        view = memoryview(bytearray(range(24))).cast("B", [2, 3, 4])
        self.assertEqual(view[1, 2, 3], 23)
        self.assertEqual(view[-1, 0, -1], 15)
        view[1, 2, 3] = 42
        self.assertEqual(view[(1, 2, 3)], 42)
        self.assertRaises(IndexError, lambda: view[2, 0, 0])
        self.assertRaises(TypeError, lambda: view[0, 0, 0, 0])

    def test_assign_to_reversed_slice(self):
        b = bytearray(6)
        view = memoryview(b)
        view[::-1] = b"abcdef"
        self.assertEqual(b, b"fedcba")
        view[::-1][1:3] = b"xy"
        self.assertEqual(b, b"fedyxa")

    def test_ctypes_nested_structure(self):
        outer = Outer((1,), (2,))
        self.assertEqual(bytes(outer.first), bytes(ctypes.c_int(1)))
        self.assertEqual(bytes(memoryview(outer.second)), bytes(ctypes.c_int(2)))

    def test_ctypes_resize_while_exported(self):
        data = (ctypes.c_byte * 4)(1, 2, 3, 4)
        view = memoryview(data)
        ctypes.resize(data, 1 << 20)
        self.assertEqual(bytes(view), bytes([1, 2, 3, 4]))

run_test(__name__)
