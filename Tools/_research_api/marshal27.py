"""Minimal Python 2.7 marshal reader (for WoWS .pyc that CPython 3 cannot load).

Exposes load(fileobj) -> object tree where code objects become Code namedtuples.
Read-only static analysis helper.
"""
import struct
import sys

class Code(object):
    __slots__ = ("argcount", "nlocals", "stacksize", "flags", "code", "consts",
                 "names", "varnames", "freevars", "cellvars", "filename", "name",
                 "firstlineno", "lnotab")
    def __repr__(self):
        return "<Code %s:%s>" % (self.filename, self.name)


class Reader(object):
    def __init__(self, data):
        self.d = data
        self.p = 0
        self.refs = []
        # Python 2.7 marshal 的 interned 字符串表：TYPE_INTERNED('t')/TYPE_STRINGREF('R')
        # 都靠这张表。旧版本漏了初始化，导致 "bad marshal type 'R'" 假报——
        # 实际是 AttributeError 被上层吞掉后误判成"加密/损坏"。
        self.interned = []

    def read(self, n):
        b = self.d[self.p:self.p + n]
        if len(b) != n:
            raise EOFError("short read")
        self.p += n
        return b

    def i32(self):
        return struct.unpack("<i", self.read(4))[0]

    def u8(self):
        return struct.unpack("<B", self.read(1))[0]

    def r_object(self):
        code = self.read(1).decode("latin-1")
        if code == "0":
            return None
        if code == "N":
            return None
        if code == "F":
            return False
        if code == "T":
            return True
        if code == "S":
            return StopIteration
        if code == ".":
            return Ellipsis
        if code == "i":
            return self.i32()
        if code == "I":
            return struct.unpack("<q", self.read(8))[0]
        if code == "f":
            n = self.u8()
            return float(self.read(n))
        if code == "g":
            return struct.unpack("<d", self.read(8))[0]
        if code == "x":
            n = self.u8(); self.read(n)
            n = self.u8(); self.read(n)
            return 0j
        if code == "l":
            n = self.i32()
            sign = 1
            if n < 0:
                sign = -1
                n = -n
            val = 0
            for i in range(n):
                d = struct.unpack("<H", self.read(2))[0]
                val |= d << (15 * i)
            return sign * val
        if code == "s" or code == "t":
            n = self.i32()
            return self.read(n)
        if code == "Z" or code == "z":
            n = self.u8()
            b = self.read(n)
            self.interned.append(b)
            return b
        if code == "R":
            idx = self.i32()
            return self.interned[idx] if idx < len(self.interned) else b""
        if code == "u":
            n = self.i32()
            return self.read(n).decode("utf-8", "replace")
        if code == "(":
            n = self.i32()
            return tuple(self.r_object() for _ in range(n))
        if code == "[":
            n = self.i32()
            return [self.r_object() for _ in range(n)]
        if code == "{":
            d = {}
            while True:
                k = self.r_object()
                if k is None and self.d[self.p - 1:self.p] == b"0":
                    break
                v = self.r_object()
                try:
                    d[k] = v
                except TypeError:
                    pass
            return d
        if code == "<":
            n = self.i32()
            return set(self.r_object() for _ in range(n))
        if code == ">":
            n = self.i32()
            return frozenset(self.r_object() for _ in range(n))
        if code == "r":
            idx = self.i32()
            return self.refs[idx] if idx < len(self.refs) else None
        if code == "c":
            co = Code()
            self.refs.append(co)
            co.argcount = self.i32()
            co.nlocals = self.i32()
            co.stacksize = self.i32()
            co.flags = self.i32()
            co.code = self.r_object()
            co.consts = self.r_object()
            co.names = self.r_object()
            co.varnames = self.r_object()
            co.freevars = self.r_object()
            co.cellvars = self.r_object()
            co.filename = self.r_object()
            co.name = self.r_object()
            co.firstlineno = self.i32()
            co.lnotab = self.r_object()
            return co
        raise ValueError("bad marshal type %r at %d" % (code, self.p - 1))


def load_file(path):
    """Load a .pyc: 8-byte header (magic+mtime) for py2."""
    data = open(path, "rb").read()
    magic = data[:4]
    if magic[:2] != b"\x03\xf3":
        raise ValueError("unexpected magic %r" % (magic,))
    r = Reader(data)
    r.p = 8
    return r.r_object()


def walk(co, depth=0, sink=None):
    sink.append((depth, co))
    for c in co.consts:
        if isinstance(c, Code):
            walk(c, depth + 1, sink)
    return sink
