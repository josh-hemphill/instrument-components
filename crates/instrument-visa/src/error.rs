use instrument_core::Error;

/// Converts a visa-rs error into the core backend error type.
pub fn map_visa_error(err: visa_rs::Error) -> Error {
    Error::backend(err)
}

/// VISA's timeout status is stable across vendor diagnostic text.
pub(crate) fn is_timeout(err: visa_rs::Error) -> bool {
    visa_rs::vs::ViStatus::from(err) == visa_rs::vs::VI_ERROR_TMO as visa_rs::vs::ViStatus
}

pub(crate) fn map_clear_error(err: visa_rs::Error) -> Error {
    if is_timeout(err) {
        Error::Timeout
    } else {
        map_visa_error(err)
    }
}
