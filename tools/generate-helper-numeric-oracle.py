"""Independent rational/Decimal reference vectors, never importing helper implementation."""
import decimal
import fractions
import json
import math
import pathlib
import random
import struct

ROOT = pathlib.Path(__file__).resolve().parents[1]
def bits(value):
    return struct.pack(">d", value).hex()
def from_bits(value):
    return struct.unpack(">d", bytes.fromhex(value))[0]
def root_fraction(value):
    if not value:
        return 0.0
    with decimal.localcontext() as context:
        context.prec = 1200
        return float((decimal.Decimal(value.numerator) / decimal.Decimal(value.denominator)).sqrt())
def statistics(name, values):
    exact = [fractions.Fraction(value) for value in values]
    count = len(exact)
    mean = sum(exact) / count
    squares = sum(value * value for value in exact)
    variance = squares / count - mean * mean
    return {"id": name, "inputs": [bits(value) for value in values],
            "mean": bits(0.0 if float(mean) == 0 else float(mean)), "rms": bits(root_fraction(squares / count)),
            "deviation": bits(root_fraction(variance))}
maximum = float.fromhex("0x1.fffffffffffffp+1023")
tiny = float.fromhex("0x0.0000000000001p-1022")
cases = [
    ("zeros", [0.0, -0.0]), ("basic", [1.0, 2.0, 3.0, 4.0]),
    ("single-max", [maximum]), ("two-max", [maximum, maximum]),
    ("opposite-max", [maximum, -maximum]),
    ("adjacent-max", [maximum, math.nextafter(maximum, 0.0)]),
    ("large-offset-adjacent", [1e300, math.nextafter(1e300, math.inf)]),
    ("tiny-half-tie", [tiny, 0.0]), ("tiny-three-half-tie", [tiny, tiny, tiny, 0.0]),
    ("tiny-two", [tiny, tiny]), ("tiny-opposite", [tiny, -tiny]),
    ("negative-half-tie", [-tiny, 0.0]),
    ("representable-cancellation", [maximum, -maximum, 1e-320]),
    ("cancellation-one", [maximum, -maximum, 1.0]),
    ("near-small-normal", [float.fromhex("0x1p-1022"), tiny]),
    ("all-negative", [-3.0, -1.0, -2.0]),
]
randomizer = random.Random(1254)
for index in range(80):
    values = []
    for _ in range(randomizer.randint(1, 32)):
        value = from_bits(f"{randomizer.getrandbits(64):016x}")
        if math.isfinite(value):
            values.append(value)
    if values:
        cases.append((f"random-{index:02d}", values))
counters = [
    (5, 6, 8, 0, 1), (5, 6, 8, 1, 257), (5, 5, 8, 1, 256),
    (255, 0, 8, 1, 1), (255, 0, 8, 0, "UnknownContinuity"),
    (2**64-1, 0, 64, 1, 1), (5, 6, 64, 1, "Unrepresentable"),
    (0, 2**64-1, 64, 0, 2**64-1),
    (0, 256, 8, 0, "InvalidInput"), (0, 0, 0, 0, "InvalidInput"),
]
logs = []
for impedance in [1000.0, math.nextafter(1000.0, math.inf), math.nextafter(1000.0, 0.0), 50.0, 75.0, math.nextafter(500.0, 0.0), 500.0, 1500.0, 1506.78, 1559.25, 1571.7305142596495, 2000.0, math.nextafter(2000.0, math.inf), 1e6, tiny, maximum]:
    for level in [0.0, -0.0, 1e-20, -1e-20, 1e-15, -1e-15, -17.25]:
        with decimal.localcontext() as context:
            context.prec = 1200
            offset = 10 * decimal.Decimal.from_float(impedance).log10() - 30
            for direction in ["DbmToDbv", "DbvToDbm"]:
                exact = decimal.Decimal.from_float(level) + (offset if direction == "DbmToDbv" else -offset)
                expected = level if impedance == 1000.0 else float(exact)
                tolerance = 8 * max(math.ulp(level), math.ulp(float(offset)), math.ulp(expected))
                logs.append({"direction": direction, "level": bits(level), "impedance": bits(impedance),
                             "expected": bits(expected), "absoluteTolerance": bits(tolerance)})
output = {
    "schemaVersion": 1, "oracle": "Python Fraction + 1200-digit Decimal square root/log10",
    "statistics": [statistics(name, values) for name, values in cases],
    "counter": [{"previous": str(a), "current": str(b), "width": width, "wraps": wraps,
                 **({"error": expected} if isinstance(expected, str) else {"expected": str(expected)})}
                for a, b, width, wraps, expected in counters],
    "logarithms": logs,
}
serialized = json.dumps(output, indent=2) + "\n"
targets = [ROOT / "spec/helper-numeric-cases.json", ROOT / "crates/instrument-analysis/tests/data/helper-numeric-cases.json"]
if "--check" in __import__("sys").argv:
    for target in targets:
        if not target.is_file() or target.read_text() != serialized:
            raise SystemExit(f"Numeric oracle drift: {target}")
else:
    for target in targets:
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(serialized)
print(f"Verified {len(output['statistics'])} statistics, {len(counters)} counter and {len(logs)} one-way logarithm references")
