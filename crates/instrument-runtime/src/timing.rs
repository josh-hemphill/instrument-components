use crate::*;
/// Canonical whole-millisecond readiness bound, capped at 600 seconds.
/// Correct one product-rounding ULP only when the encoded result still does not
/// exceed the original binary64 caller bound. Remaining Duration floors separately.
pub fn whole_readiness_milliseconds(seconds: f64) -> Result<u64> {
    if !seconds.is_finite() || seconds <= 0.0 {
        return Err(error(
            ErrorKind::InvalidArgument,
            "readiness timeout must be finite and positive",
        ));
    }
    let scaled = seconds.min(600.0) * 1000.0;
    let mut milliseconds = f64::from_bits(scaled.to_bits() + 1).floor() as u64;
    if milliseconds as f64 / 1000.0 > seconds {
        milliseconds = milliseconds.saturating_sub(1);
    }
    Ok(milliseconds)
}
