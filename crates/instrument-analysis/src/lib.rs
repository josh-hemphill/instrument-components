//! Optional, transport-free calculations. No helper establishes calibration or
//! physical synchronization. Inputs and retained observations are bounded.
use instrument_api::catalog::{
    CalibratedWaveform, Quantity, SpectrumAmplitudeUnit, Unit, WaveformRepresentation,
};
use instrument_api::MeasurementStatus;
use num_bigint::{BigInt, BigUint, Sign};
use num_traits::{One, ToPrimitive, Zero};

pub const MAXIMUM_SAMPLES: usize = 1_000_000;
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AnalysisErrorCode {
    InvalidInput,
    NoValidSamples,
    UnknownContinuity,
    Unrepresentable,
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AnalysisError {
    pub code: AnalysisErrorCode,
    pub message: &'static str,
}
impl std::fmt::Display for AnalysisError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.message)
    }
}
impl std::error::Error for AnalysisError {}
pub type Result<T> = std::result::Result<T, AnalysisError>;
fn invalid(message: &'static str) -> AnalysisError {
    AnalysisError {
        code: AnalysisErrorCode::InvalidInput,
        message,
    }
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MissingPolicy {
    Reject,
    Skip,
}
/// Externally established EXACT wrap count, never inferred from two values.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum KnownWrapCount {
    Zero,
    One,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AlignmentAssumption {
    DeclaredCommonTimebase,
}
#[derive(Debug, Clone, PartialEq)]
pub struct StatisticsSummary {
    pub unit: Unit,
    pub valid_count: usize,
    pub skipped_count: usize,
    pub mean: f64,
    pub rms: f64,
    pub population_standard_deviation: f64,
}
#[derive(Debug, Clone, PartialEq)]
pub struct LogAmplitude {
    pub value: f64,
    pub unit: SpectrumAmplitudeUnit,
}

/// Equal weights and population deviation. Invalid policy never silently changes units.
pub fn summarize(
    observations: impl IntoIterator<Item = Quantity>,
    expected_unit: Unit,
    missing: MissingPolicy,
) -> Result<StatisticsSummary> {
    if matches!(
        expected_unit,
        Unit::Unknown
            | Unit::ConfiguredDmm
            | Unit::ConfiguredPower
            | Unit::SpectrumLogAmplitude
            | Unit::Temperature
    ) {
        return Err(invalid("explicit physical unit required"));
    }
    let mut accepted = Vec::new();
    let mut skipped = 0;
    for (index, observation) in observations.into_iter().enumerate() {
        if index >= MAXIMUM_SAMPLES {
            return Err(invalid("observation limit exceeded"));
        }
        if observation.unit != expected_unit {
            return Err(invalid("observation unit mismatch"));
        }
        if observation.status != MeasurementStatus::Valid || !observation.value.is_finite() {
            if missing == MissingPolicy::Reject {
                return Err(invalid("invalid or overload observation"));
            }
            skipped += 1;
        } else {
            accepted.push(observation.value);
        }
    }
    if accepted.is_empty() {
        return Err(AnalysisError {
            code: AnalysisErrorCode::NoValidSamples,
            message: "no valid observations",
        });
    }
    let (sum, squares) = exact_moments(&accepted);
    let count = BigUint::from(accepted.len());
    let mean = exact_mean(&sum, &count)?;
    let rms = root_squared_units(&squares, &count)?;
    let sum_squared = sum.magnitude() * sum.magnitude();
    let variance_numerator = &count * &squares - sum_squared;
    let deviation = root_squared_units(&variance_numerator, &(&count * &count))?;

    Ok(StatisticsSummary {
        unit: expected_unit,
        valid_count: accepted.len(),
        skipped_count: skipped,
        mean,
        rms: finite(rms)?,
        population_standard_deviation: finite(deviation)?,
    })
}
pub fn summarize_point_waveform(waveform: &CalibratedWaveform) -> Result<StatisticsSummary> {
    point(waveform)?;
    summarize(
        waveform.volts.iter().map(|v| Quantity {
            value: *v,
            unit: Unit::Volt,
            status: MeasurementStatus::Valid,
        }),
        Unit::Volt,
        MissingPolicy::Reject,
    )
}
/// Width 1..64; zero or one wraps and no reset are explicit caller assertions.
/// An increasing pair with exactly one known wrap includes a full modulus.
pub fn counter_delta(
    previous: u64,
    current: u64,
    bit_width: u8,
    wraps: KnownWrapCount,
) -> Result<u64> {
    if !(1..=64).contains(&bit_width) {
        return Err(invalid("counter width must be 1..64"));
    }
    let modulus = 1_i128 << bit_width;
    if i128::from(previous) >= modulus || i128::from(current) >= modulus {
        return Err(invalid("counter exceeds width"));
    }
    let delta = i128::from(current) - i128::from(previous)
        + if wraps == KnownWrapCount::One {
            modulus
        } else {
            0
        };
    if delta < 0 {
        return Err(AnalysisError {
            code: AnalysisErrorCode::UnknownContinuity,
            message: "reset or wrap count unknown",
        });
    }
    u64::try_from(delta).map_err(|_| AnalysisError {
        code: AnalysisErrorCode::Unrepresentable,
        message: "delta exceeds u64",
    })
}
pub fn dbm_to_dbv(dbm: f64, impedance_ohms: f64) -> Result<LogAmplitude> {
    log_input(dbm, impedance_ohms)?;
    Ok(LogAmplitude {
        value: finite(if impedance_ohms == 1000.0 {
            dbm
        } else {
            dbm + impedance_offset(impedance_ohms)
        })?,
        unit: SpectrumAmplitudeUnit::Dbv,
    })
}
pub fn dbv_to_dbm(dbv: f64, impedance_ohms: f64) -> Result<LogAmplitude> {
    log_input(dbv, impedance_ohms)?;
    Ok(LogAmplitude {
        value: finite(if impedance_ohms == 1000.0 {
            dbv
        } else {
            dbv - impedance_offset(impedance_ohms)
        })?,
        unit: SpectrumAmplitudeUnit::Dbm,
    })
}
/// Numeric axis equality plus an explicit caller common-timebase assumption;
/// neither implies measured synchronization.
pub fn subtract_aligned_points(
    left: &CalibratedWaveform,
    right: &CalibratedWaveform,
    _assumption: AlignmentAssumption,
) -> Result<CalibratedWaveform> {
    point(left)?;
    point(right)?;
    if left.time_s != right.time_s {
        return Err(invalid("point axes must match exactly"));
    }
    let volts = left
        .volts
        .iter()
        .zip(&right.volts)
        .map(|(a, b)| finite(a - b))
        .collect::<Result<Vec<_>>>()?;
    Ok(CalibratedWaveform {
        time_s: left.time_s.clone(),
        volts,
        representation: WaveformRepresentation::Samples,
        envelope_bin_duration_s: None,
    })
}
fn point(waveform: &CalibratedWaveform) -> Result<()> {
    if waveform.representation != WaveformRepresentation::Samples || !waveform.is_valid() {
        return Err(invalid("valid bounded point samples required"));
    }
    Ok(())
}
fn impedance_offset(impedance: f64) -> f64 {
    if impedance == 1000.0 {
        return 0.0;
    }
    if (500.0..=2000.0).contains(&impedance) {
        return (10.0 / std::f64::consts::LN_10) * ((impedance - 1000.0) / 1000.0).ln_1p();
    }
    if impedance >= 1e-300 {
        10.0 * (impedance / 1000.0).log10()
    } else {
        10.0 * impedance.log10() - 30.0
    }
}
fn log_input(value: f64, impedance: f64) -> Result<()> {
    if !value.is_finite() || !impedance.is_finite() || impedance <= 0.0 {
        return Err(invalid(
            "finite level and positive explicit impedance required",
        ));
    }
    Ok(())
}
fn finite(value: f64) -> Result<f64> {
    if !value.is_finite() {
        return Err(AnalysisError {
            code: AnalysisErrorCode::Unrepresentable,
            message: "not representable as finite binary64",
        });
    }
    Ok(value)
}
fn exact_moments(values: &[f64]) -> (BigInt, BigUint) {
    let mut sum = BigInt::zero();
    let mut squares = BigUint::zero();
    for value in values {
        let bits = value.to_bits();
        let exponent = ((bits >> 52) & 0x7ff) as usize;
        let mut mantissa = bits & 0x000f_ffff_ffff_ffff;
        if exponent != 0 {
            mantissa |= 1_u64 << 52;
        }
        let term = BigInt::from(mantissa) << exponent.saturating_sub(1);
        squares += term.magnitude() * term.magnitude();
        if bits >> 63 == 0 {
            sum += term;
        } else {
            sum -= term;
        }
    }
    (sum, squares)
}
fn exact_mean(sum: &BigInt, divisor: &BigUint) -> Result<f64> {
    if sum.is_zero() {
        return Ok(0.0);
    }
    let sign = if sum.sign() == Sign::Minus {
        1_u64 << 63
    } else {
        0
    };
    let numerator = sum.magnitude();
    if numerator < &(divisor << 52) {
        let q = round_even(numerator, divisor);
        return Ok(if q.is_zero() {
            0.0
        } else {
            f64::from_bits(sign | q.to_u64().expect("bounded subnormal significand"))
        });
    }
    let mut power = (numerator.bits() - divisor.bits()) as usize;
    if numerator < &(divisor << power) {
        power -= 1;
    }
    let mut shift = power - 52;
    let mut q = round_even(numerator, &(divisor << shift));
    if q == BigUint::one() << 53_usize {
        q >>= 1;
        shift += 1;
    }
    let fraction = (q - (BigUint::one() << 52_usize))
        .to_u64()
        .expect("bounded normal significand");
    finite(f64::from_bits(
        sign | (((shift + 1) as u64) << 52) | fraction,
    ))
}
fn round_even(numerator: &BigUint, denominator: &BigUint) -> BigUint {
    let quotient = numerator / denominator;
    let twice_remainder = (numerator % denominator) << 1;
    if twice_remainder > *denominator
        || (twice_remainder == *denominator && (&quotient & BigUint::one()) == BigUint::one())
    {
        quotient + BigUint::one()
    } else {
        quotient
    }
}
// Nonnegative exact rational in squared units of 2^-1074.
fn root_squared_units(numerator: &BigUint, denominator: &BigUint) -> Result<f64> {
    if numerator.is_zero() {
        return Ok(0.0);
    }
    let mut power = numerator.bits() as i32 - denominator.bits() as i32;
    let below = if power >= 0 {
        numerator < &(denominator << power as usize)
    } else {
        &(numerator << (-power) as usize) < denominator
    };
    if below {
        power -= 1;
    }
    let even_power = power - (power & 1);
    let shift = 62 - even_power;
    let mantissa = if shift >= 0 {
        round_even(&(numerator << shift as usize), denominator)
    } else {
        round_even(numerator, &(denominator << (-shift) as usize))
    };
    let normalized =
        mantissa.to_f64().expect("bounded square-root mantissa") / 4611686018427387904.0;
    let root = normalized.sqrt();
    let exponent = even_power / 2 - 1074;
    let result = if exponent >= -1022 {
        root * 2.0_f64.powi(exponent)
    } else {
        (root * f64::MIN_POSITIVE) * 2.0_f64.powi(exponent + 1022)
    };
    // Exact population RMS/deviation of finite values cannot exceed max(abs(x)).
    if result == f64::INFINITY {
        Ok(f64::MAX)
    } else {
        finite(result)
    }
}
