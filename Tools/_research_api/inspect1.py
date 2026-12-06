import sys, zipfile, struct
import marshal27 as m

Z = r"J:\Games\World_of_Warships_CN360\bin\13357822\res\scripts.zip"
name = sys.argv[1]
with zipfile.ZipFile(Z) as z:
    data = z.read(name)

print("total len", len(data))
r = m.Reader(data)
r.p = 8
try:
    co = r.r_object()
    print("parsed OK, consumed", r.p, "of", len(data))
except Exception as e:
    print("FAIL at", r.p, ":", e)
    co = None

if co is not None and isinstance(co, m.Code):
    print("top code name:", co.name, "argcount", co.argcount, "nlocals", co.nlocals)
    print("names:", co.names)
    print("varnames:", co.varnames)
    print("consts types:", [type(c).__name__ for c in co.consts])
    for i, c in enumerate(co.consts):
        if isinstance(c, (bytes, str)):
            print("const[%d] len=%d head=%r" % (i, len(c), c[:60]))
    print("filename:", co.filename)
    print("remaining bytes:", len(data) - r.p)
    if len(data) - r.p > 0:
        print("tail hex:", " ".join("%02x" % b for b in data[r.p:r.p+64]))
