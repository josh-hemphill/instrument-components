//! Resolve framing from the open session. An alias is not evidence of the transport.
use crate::error::map_visa_error;
use instrument_core::error::Error;
use visa_rs::enums::attribute::{
    AttrIntfType, AttrRsrcClass, AttrSendEndEn, AttrTermcharEn, HasAttribute, SpecAttr,
};
use visa_rs::{session::IntoRawSs, vs, Instrument};

pub(crate) fn configure(instr: &Instrument) -> visa_rs::Result<()> {
    if AttrIntfType::get_from(instr)?.into_inner() == vs::VI_INTF_GPIB as u16
        && AttrRsrcClass::get_from(instr)?.into_inner().to_bytes() == b"INSTR"
    {
        instr.set_attr(AttrTermcharEn::VI_FALSE)?;
        instr.set_attr(AttrSendEndEn::VI_TRUE)?;
        // A successful visa-rs setter can include VI_WARN_NSUP_ATTR_STATE.
        // Only admit transfers when both effective settings match.
        if AttrTermcharEn::get_from(instr)?.into_inner() != 0
            || AttrSendEndEn::get_from(instr)?.into_inner() != 1
        {
            return Err(
                visa_rs::Error::try_from(vs::VI_ERROR_NSUP_ATTR_STATE as vs::ViStatus)
                    .expect("standard VISA unsupported attribute state"),
            );
        }
    }
    Ok(())
}

#[derive(Debug, thiserror::Error)]
#[error("VISA session setup failed ({setup}) and closing it returned status {close}")]
struct SetupAndClose {
    #[source]
    setup: visa_rs::Error,
    close: vs::ViStatus,
}

// Keep both causes. The ordinary visa-rs Drop implementation ignores close errors.
pub(crate) fn close_failed_setup(instr: Instrument, setup: visa_rs::Error) -> Error {
    // SAFETY: consume the sole session owner. Never retry an uncertain close.
    let close = unsafe { vs::viClose(instr.into_raw_ss()) };
    if close < 0 {
        Error::backend(SetupAndClose { setup, close })
    } else {
        map_visa_error(setup)
    }
}
