"""Minimal QR encoder (byte mode, versions 1-4, ECC M), after Nayuki's reference design."""
import sys

# (total codewords, ecc per block, blocks) for ECC level M
TABLE_M = {1: (26, 10, 1), 2: (44, 16, 1), 3: (70, 26, 1), 4: (100, 18, 2)}
ECL_BITS_M = 0  # format bits: L=1, M=0, Q=3, H=2


def gf_mul(x, y):
    z = 0
    for i in range(7, -1, -1):
        z = (z << 1) ^ ((z >> 7) * 0x11D)
        z ^= ((y >> i) & 1) * x
    return z & 0xFF


def rs_divisor(degree):
    result = [0] * (degree - 1) + [1]
    root = 1
    for _ in range(degree):
        for j in range(len(result)):
            result[j] = gf_mul(result[j], root)
            if j + 1 < len(result):
                result[j] ^= result[j + 1]
        root = gf_mul(root, 0x02)
    return result


def rs_remainder(data, divisor):
    result = [0] * len(divisor)
    for b in data:
        factor = b ^ result.pop(0)
        result.append(0)
        for i, coef in enumerate(divisor):
            result[i] ^= gf_mul(coef, factor)
    return result


def data_codewords(text, version):
    total, ecc, blocks = TABLE_M[version]
    cap = total - ecc * blocks
    data = text.encode("utf-8")
    bits = []
    def put(val, n):
        for i in range(n - 1, -1, -1):
            bits.append((val >> i) & 1)
    put(0b0100, 4)
    put(len(data), 8)
    for b in data:
        put(b, 8)
    capbits = cap * 8
    assert len(bits) <= capbits, "too long"
    put(0, min(4, capbits - len(bits)))
    put(0, (8 - len(bits) % 8) % 8)
    pad = 0xEC
    while len(bits) < capbits:
        put(pad, 8)
        pad ^= 0xEC ^ 0x11
    return [int("".join(map(str, bits[i:i + 8])), 2) for i in range(0, len(bits), 8)]


def all_codewords(data, version):
    total, ecc, nblocks = TABLE_M[version]
    short_len = total // nblocks
    num_short = nblocks - total % nblocks
    div = rs_divisor(ecc)
    blocks, k = [], 0
    for i in range(nblocks):
        dlen = short_len - ecc + (0 if i < num_short else 1)
        d = data[k:k + dlen]
        k += dlen
        blocks.append((d, rs_remainder(d, div)))
    out = []
    maxd = max(len(b[0]) for b in blocks)
    for i in range(maxd):
        for d, _ in blocks:
            if i < len(d):
                out.append(d[i])
    for i in range(ecc):
        for _, e in blocks:
            out.append(e[i])
    return out


ALIGN = {1: [], 2: [6, 18], 3: [6, 22], 4: [6, 26]}


def build(text):
    for version in (1, 2, 3, 4):
        total, ecc, nb = TABLE_M[version]
        if len(text.encode()) + 2 <= total - ecc * nb:
            break
    size = version * 4 + 17
    mod = [[False] * size for _ in range(size)]
    fn = [[False] * size for _ in range(size)]

    def setf(x, y, v):
        mod[y][x] = v
        fn[y][x] = True

    for i in range(size):
        setf(6, i, i % 2 == 0)
        setf(i, 6, i % 2 == 0)
    for cx, cy in ((3, 3), (size - 4, 3), (3, size - 4)):
        for dy in range(-4, 5):
            for dx in range(-4, 5):
                x, y = cx + dx, cy + dy
                if 0 <= x < size and 0 <= y < size:
                    d = max(abs(dx), abs(dy))
                    setf(x, y, d not in (2, 4))
    al = ALIGN[version]
    for i, a in enumerate(al):
        for j, b in enumerate(al):
            if (i == 0 and j == 0) or (i == 0 and j == len(al) - 1) or (i == len(al) - 1 and j == 0):
                continue
            for dy in range(-2, 3):
                for dx in range(-2, 3):
                    setf(a + dx, b + dy, max(abs(dx), abs(dy)) != 1)

    def format_bits(mask):
        data = ECL_BITS_M << 3 | mask
        rem = data
        for _ in range(10):
            rem = (rem << 1) ^ ((rem >> 9) * 0x537)
        return (data << 10 | rem) ^ 0x5412

    def draw_format(mask):
        bits = format_bits(mask)
        g = lambda i: (bits >> i) & 1 == 1
        for i in range(0, 6):
            setf(8, i, g(i))
        setf(8, 7, g(6))
        setf(8, 8, g(7))
        setf(7, 8, g(8))
        for i in range(9, 15):
            setf(14 - i, 8, g(i))
        for i in range(0, 8):
            setf(size - 1 - i, 8, g(i))
        for i in range(8, 15):
            setf(8, size - 15 + i, g(i))
        setf(8, size - 8, True)

    draw_format(0)  # reserve
    cw = all_codewords(data_codewords(text, version), version)
    i = 0
    right = size - 1
    while right >= 1:
        if right == 6:
            right = 5
        for vert in range(size):
            for j in range(2):
                x = right - j
                upward = ((right + 1) & 2) == 0
                y = size - 1 - vert if upward else vert
                if not fn[y][x] and i < len(cw) * 8:
                    mod[y][x] = (cw[i >> 3] >> (7 - (i & 7))) & 1 == 1
                    i += 1
        right -= 2
    assert i == len(cw) * 8

    MASKS = [
        lambda x, y: (x + y) % 2 == 0, lambda x, y: y % 2 == 0, lambda x, y: x % 3 == 0,
        lambda x, y: (x + y) % 3 == 0, lambda x, y: (x // 3 + y // 2) % 2 == 0,
        lambda x, y: x * y % 2 + x * y % 3 == 0, lambda x, y: (x * y % 2 + x * y % 3) % 2 == 0,
        lambda x, y: ((x + y) % 2 + x * y % 3) % 2 == 0,
    ]

    def apply_mask(m):
        for y in range(size):
            for x in range(size):
                if not fn[y][x] and MASKS[m](x, y):
                    mod[y][x] = not mod[y][x]

    def penalty():
        p = 0
        for grid in (mod, [list(r) for r in zip(*mod)]):
            for row in grid:
                run = 1
                for k in range(1, size + 1):
                    if k < size and row[k] == row[k - 1]:
                        run += 1
                    else:
                        if run >= 5:
                            p += run - 2
                        run = 1
                s = "".join("1" if v else "0" for v in row)
                for pat in ("10111010000", "00001011101"):
                    p += 40 * sum(1 for k in range(len(s) - 10) if s[k:k + 11] == pat)
        for y in range(size - 1):
            for x in range(size - 1):
                c = mod[y][x]
                if c == mod[y][x + 1] == mod[y + 1][x] == mod[y + 1][x + 1]:
                    p += 3
        dark = sum(v for r in mod for v in r)
        k = abs(dark * 20 - size * size * 10) // (size * size)
        p += k * 10
        return p

    best, bestp = 0, None
    for m in range(8):
        apply_mask(m)
        draw_format(m)
        pp = penalty()
        if bestp is None or pp < bestp:
            best, bestp = m, pp
        apply_mask(m)
    apply_mask(best)
    draw_format(best)
    return mod, version, best


def svg(mod, px_per_module=10, quiet=4):
    n = len(mod)
    full = (n + 2 * quiet)
    rects = []
    for y in range(n):
        for x in range(n):
            if mod[y][x]:
                rects.append(f'M{x + quiet},{y + quiet}h1v1h-1z')
    return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {full} {full}" shape-rendering="crispEdges">'
            f'<rect width="{full}" height="{full}" fill="#fff"/><path d="{"".join(rects)}" fill="#000"/></svg>')


if __name__ == "__main__":
    # self-test against the textbook example (HELLO WORLD is alphanumeric there, so test RS only)
    d = [32, 91, 11, 120, 209, 114, 220, 77, 67, 64, 236, 17, 236, 17, 236, 17]
    assert rs_remainder(d, rs_divisor(10)) == [196, 35, 39, 119, 235, 215, 231, 226, 93, 23], "RS"
    # format string table: M, mask 0 = 101010000010010
    mod, v, m = build("x")
    print("self-test ok")
