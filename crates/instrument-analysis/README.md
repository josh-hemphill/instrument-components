# instrument-analysis
Optional transport-free calculations. See the public API documentation and the .NET companion InstrumentComponents.Analysis. No instrument or calibration guarantees.


At exactly 1000 ohms both conversions preserve the input bits, including signed
zero. Relative impedance/log1p near that reference preserves tiny levels; wider
ratios use log-domain arithmetic with an extreme-small branch avoiding underflow.
Transcendental log rounding is platform dependent; the explicit 8-ULP guarantee
is for RMS and population deviation, not arbitrary near-canceling log outputs.
One-way independent Decimal references include branch-boundary/extreme impedances.
