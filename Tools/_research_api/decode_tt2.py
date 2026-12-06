import re

SRC = r"J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\TTaroModUtils\Codec.py"
T = open(SRC, "rb").read().decode("utf-8")
hexs = re.search(r"_T = \"([0-9a-f]+)\"", T).group(1)
raw = [int(hexs[i:i + 2], 16) for i in range(0, len(hexs), 2)]
print("len", len(raw))


def ks(n, s, shift, mod):
    x = s % mod
    out = []
    for _ in range(n):
        x = (x * 1103515245 + 12345) % mod
        out.append((x >> shift) & 255)
    return out


best = None
for S in (0xB5297A4D, 0xB5297A4D & 0x7FFFFFFF):
    for shift in (15, 16, 17):
        for mod in (2 ** 32, 2 ** 31):
            for order in ("xor_sub", "sub_xor", "xor_add"):
                for start in (0, 1):
                    k = ks(len(raw), S, shift, mod)
                    out = []
                    for i, b in enumerate(raw):
                        j = i + start
                        if order == "xor_sub":
                            t = (b ^ k[i]) - j * 0x53
                        elif order == "sub_xor":
                            t = ((b - j * 0x53) & 255) ^ k[i]
                        else:
                            t = (b ^ k[i]) + j * 0x53
                        out.append(t & 255)
                    s_ = "".join(chr(c) for c in out)
                    seps = s_.count("\x1f")
                    printable = sum(1 for c in s_ if 32 <= ord(c) < 127)
                    score = seps * 100 + printable
                    if best is None or score > best[0]:
                        best = (score, S, shift, mod, order, start, seps, printable, s_)
print("best score", best[0], "S=%x shift=%d mod=%d order=%s start=%d seps=%d printable=%d" % best[1:8])
print(repr(best[8]))
