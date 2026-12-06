import re

SRC = r"J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\TTaroModUtils\Codec.py"
T = open(SRC, "rb").read().decode("utf-8")
hexs = re.search(r"_T = \"([0-9a-f]+)\"", T).group(1)
S = 0xB5297A4D
P = 0x53


def ks(n, s):
    x = s & 0xFFFFFFFF
    out = []
    for _ in range(n):
        x = (x * 1103515245 + 12345) & 0xFFFFFFFF
        out.append((x >> 16) & 255)
    return out


raw = [int(hexs[i:i + 2], 16) for i in range(0, len(hexs), 2)]
k = ks(len(raw), S)

variants = {
    "xor_then_sub": [(b ^ k[i] - i * P) & 255 for i, b in enumerate(raw)],
    "sub_then_xor": [((b - i * P) & 255) ^ k[i] for i, b in enumerate(raw)],
    "xor_then_add": [(b ^ k[i] + i * P) & 255 for i, b in enumerate(raw)],
    "xor_only": [b ^ k[i] for i, b in enumerate(raw)],
    "sub_only": [(b - i * P) & 255 for i, b in enumerate(raw)],
}
for n, v in variants.items():
    s = "".join(chr(c) for c in v)
    printable = sum(1 for c in s if 32 <= ord(c) < 127)
    print("%-14s printable=%3d  %r" % (n, printable, s[:160]))
