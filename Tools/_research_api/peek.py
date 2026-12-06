import sys, zipfile

Z = r"J:\Games\World_of_Warships_CN360\bin\13357822\res\scripts.zip"

def head(name, n=96):
    with zipfile.ZipFile(Z) as z:
        d = z.read(name)
    print("==", name, "len", len(d))
    print("hex:", " ".join("%02x" % b for b in d[:n]))
    print("asc:", "".join(chr(b) if 32 <= b < 127 else "." for b in d[:n]))
    print()

for nm in sys.argv[1:]:
    head(nm)
