# InstrumentComponents.Analysis
Optional transport-free calculations over bounded typed instrument observations.
Reference this package explicitly; Runtime and device packages do not bring it in.

Statistics use equal weighting and population standard deviation. Mean is rounded
from an exact binary sum, preserving representable cancellation residuals. RMS and
deviation use exact binary sums of squares and scaled rational square roots; they remain floating approximations, not
a calibration or precision certificate. Overload/missing policy and units are
explicit, and no-valid-samples is an error.

Counter deltas require an externally known exact zero/one wrap count and no reset.
Log conversions require explicit positive impedance. Point subtraction requires
a caller-declared common timebase and matching axes. Envelopes/nominal sweep bins
are not ordinary point samples. No helper establishes physical synchronization.


Statistics are arithmetic in the declared numeric coordinates. For example,
statistics on dBm levels do not average linear power, and Celsius coordinate RMS
is not absolute-temperature RMS. Select the appropriate physical domain first.
Direct null arguments use normal ArgumentNullException; malformed waveform
collection snapshots use AnalysisException(InvalidInput) with the original cause.

Log conversion retains the original binary level (including signed zero) at
exactly 1000 ohms. Near that reference it evaluates the relative impedance before
adding/subtracting the level, avoiding loss of very small levels. Wider ratios
use log-domain formulas, with a separate extreme-small-impedance branch to avoid
ratio underflow. Log results have ordinary platform transcendental rounding;
the explicit 8-ULP guarantee applies to RMS and population deviation, not arbitrary
near-canceling logarithmic conversions. Shared one-way Decimal reference vectors
cover the branch boundaries and extreme impedances.
